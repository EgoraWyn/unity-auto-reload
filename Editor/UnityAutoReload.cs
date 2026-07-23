using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityAutoReload.Editor
{
    [InitializeOnLoad]
    public static class UnityAutoReload
    {
        private enum RefreshScope
        {
            ScriptsOnly = 0,
            AllAssets = 1,
            CustomExtensions = 2
        }

        private const string MenuRoot = "Tools/Unity Auto Reload/";
        private const string PreferencePrefix = "UnityAutoReload.";
        private const string EnabledPreferenceKey = PreferencePrefix + "Enabled";
        private const string ScopePreferenceKey = PreferencePrefix + "Scope";
        private const string CustomExtensionsPreferenceKey = PreferencePrefix + "CustomExtensions";
        private const string RespectUnityAutoRefreshPreferenceKey = PreferencePrefix + "RespectUnityAutoRefresh";
        private const string RefreshInPlayModePreferenceKey = PreferencePrefix + "RefreshInPlayMode";
        private const string ForceUpdatePreferenceKey = PreferencePrefix + "ForceUpdate";
        private const string UseFileWatcherPreferenceKey = PreferencePrefix + "UseFileWatcher";
        private const string UsePollingFallbackPreferenceKey = PreferencePrefix + "UsePollingFallback";
        private const string ScanIntervalPreferenceKey = PreferencePrefix + "ScanIntervalSeconds";
        private const string SettleDelayPreferenceKey = PreferencePrefix + "SettleDelaySeconds";
        private const string LastTimestampSessionKey = PreferencePrefix + "LastKnownTimestamp";
        private const string DefaultCustomExtensions = ".cs;.asmdef;.asmref;.rsp;.csv;.json;.txt";
        private const double DefaultScanIntervalSeconds = 1.0d;
        private const double DefaultSettleDelaySeconds = 0.75d;
        private const double WatcherRestartDelaySeconds = 2.0d;
        private const int MaxWatcherRestartAttempts = 3;

        // inotify drops events once the kernel buffer fills. The 8 KB default overflows easily on a
        // whole-Assets recursive watch during branch switches or bulk imports.
        private const int WatcherBufferSize = 64 * 1024;
        private const int EnabledMenuPriority = 0;
        private const int ScopeMenuPriority = 20;
        private const int RespectUnityAutoRefreshMenuPriority = 40;
        private const int RefreshInPlayModeMenuPriority = 41;
        private const int ForceUpdateMenuPriority = 42;
        private const int UseFileWatcherMenuPriority = 43;
        private const int UsePollingFallbackMenuPriority = 44;
        private const int SettingsMenuPriority = 70;
        private const int RefreshNowMenuPriority = 71;

        private static readonly string[] ScriptExtensions =
        {
            ".cs",
            ".asmdef",
            ".asmref",
            ".rsp"
        };

        private static double _nextScanTime;
        private static double _pendingRefreshTime = -1.0d;
        private static double _watcherRestartTime = -1.0d;
        private static long _lastKnownTimestamp;
        private static FileSystemWatcher _fileSystemWatcher;
        private static volatile bool _fileSystemChangeDetected;
        private static volatile bool _watcherFailed;
        private static bool _catchUpScanPending;
        private static int _watcherRestartAttempts;
        private static bool _pollingForcedByWatcherLoss;

        // Watcher callbacks arrive on a background thread, where Unity APIs (EditorPrefs included)
        // are illegal. These snapshots let the callback filter paths without touching the editor.
        private static volatile int _watchedScope;
        private static volatile string[] _watchedExtensions;

        static UnityAutoReload()
        {
            CacheWatchConfiguration();

            // A domain reload leaves a blind window: the watcher is disposed before it and the fresh
            // static state cannot see what changed meanwhile. Carry the baseline across and rescan
            // once, otherwise saves made during a compile are silently swallowed by both paths.
            string persistedTimestamp = SessionState.GetString(LastTimestampSessionKey, string.Empty);
            if (long.TryParse(persistedTimestamp, out long restoredTimestamp))
            {
                _lastKnownTimestamp = restoredTimestamp;
                _catchUpScanPending = true;
            }
            else
            {
                _lastKnownTimestamp = GetLatestTimestamp();
            }

            SetupFileWatcher();
            EditorApplication.update += OnEditorUpdate;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            EditorApplication.quitting += DisposeFileWatcher;
        }

        private static void OnBeforeAssemblyReload()
        {
            SessionState.SetString(LastTimestampSessionKey, _lastKnownTimestamp.ToString());
            DisposeFileWatcher();
        }

        [MenuItem(MenuRoot + "Enabled", false, EnabledMenuPriority)]
        private static void ToggleEnabled()
        {
            EditorPrefs.SetBool(EnabledPreferenceKey, !IsEnabled);
            ResetMonitoring();
        }

        [MenuItem(MenuRoot + "Scope/Scripts Only", false, ScopeMenuPriority)]
        private static void SetScriptsOnlyScope()
        {
            SetScope(RefreshScope.ScriptsOnly);
        }

        [MenuItem(MenuRoot + "Scope/All Assets", false, ScopeMenuPriority + 1)]
        private static void SetAllAssetsScope()
        {
            SetScope(RefreshScope.AllAssets);
        }

        [MenuItem(MenuRoot + "Scope/Custom Extensions", false, ScopeMenuPriority + 2)]
        private static void SetCustomExtensionsScope()
        {
            SetScope(RefreshScope.CustomExtensions);
        }

        [MenuItem(MenuRoot + "Respect Unity Auto Refresh", false, RespectUnityAutoRefreshMenuPriority)]
        private static void ToggleRespectUnityAutoRefresh()
        {
            ToggleBool(RespectUnityAutoRefreshPreferenceKey, true);
            ResetMonitoring();
        }

        [MenuItem(MenuRoot + "Refresh In Play Mode", false, RefreshInPlayModeMenuPriority)]
        private static void ToggleRefreshInPlayMode()
        {
            ToggleBool(RefreshInPlayModePreferenceKey, false);
        }

        [MenuItem(MenuRoot + "Use Force Update", false, ForceUpdateMenuPriority)]
        private static void ToggleForceUpdate()
        {
            ToggleBool(ForceUpdatePreferenceKey, false);
        }

        [MenuItem(MenuRoot + "Use File Watcher", false, UseFileWatcherMenuPriority)]
        private static void ToggleUseFileWatcher()
        {
            ToggleBool(UseFileWatcherPreferenceKey, true);
            ResetMonitoring();
        }

        [MenuItem(MenuRoot + "Use Polling Fallback", false, UsePollingFallbackMenuPriority)]
        private static void ToggleUsePollingFallback()
        {
            ToggleBool(UsePollingFallbackPreferenceKey, DefaultUsePollingFallback);
            ResetMonitoring();
        }

        [MenuItem(MenuRoot + "Settings", false, SettingsMenuPriority)]
        private static void OpenSettings()
        {
            UnityAutoReloadSettingsWindow.Open();
        }

        [MenuItem(MenuRoot + "Refresh Now", false, RefreshNowMenuPriority)]
        private static void RefreshNow()
        {
            RefreshAssetDatabase();
            ResetMonitoring();
        }

        [MenuItem(MenuRoot + "Enabled", true, EnabledMenuPriority)]
        private static bool ValidateToggleEnabled()
        {
            Menu.SetChecked(MenuRoot + "Enabled", IsEnabled);
            return true;
        }

        [MenuItem(MenuRoot + "Scope/Scripts Only", true, ScopeMenuPriority)]
        private static bool ValidateScriptsOnlyScope()
        {
            Menu.SetChecked(MenuRoot + "Scope/Scripts Only", CurrentScope == RefreshScope.ScriptsOnly);
            return true;
        }

        [MenuItem(MenuRoot + "Scope/All Assets", true, ScopeMenuPriority + 1)]
        private static bool ValidateAllAssetsScope()
        {
            Menu.SetChecked(MenuRoot + "Scope/All Assets", CurrentScope == RefreshScope.AllAssets);
            return true;
        }

        [MenuItem(MenuRoot + "Scope/Custom Extensions", true, ScopeMenuPriority + 2)]
        private static bool ValidateCustomExtensionsScope()
        {
            Menu.SetChecked(MenuRoot + "Scope/Custom Extensions", CurrentScope == RefreshScope.CustomExtensions);
            return true;
        }

        [MenuItem(MenuRoot + "Respect Unity Auto Refresh", true, RespectUnityAutoRefreshMenuPriority)]
        private static bool ValidateRespectUnityAutoRefresh()
        {
            Menu.SetChecked(MenuRoot + "Respect Unity Auto Refresh", RespectUnityAutoRefresh);
            return true;
        }

        [MenuItem(MenuRoot + "Refresh In Play Mode", true, RefreshInPlayModeMenuPriority)]
        private static bool ValidateRefreshInPlayMode()
        {
            Menu.SetChecked(MenuRoot + "Refresh In Play Mode", RefreshInPlayMode);
            return true;
        }

        [MenuItem(MenuRoot + "Use Force Update", true, ForceUpdateMenuPriority)]
        private static bool ValidateForceUpdate()
        {
            Menu.SetChecked(MenuRoot + "Use Force Update", ForceUpdate);
            return true;
        }

        [MenuItem(MenuRoot + "Use File Watcher", true, UseFileWatcherMenuPriority)]
        private static bool ValidateUseFileWatcher()
        {
            Menu.SetChecked(MenuRoot + "Use File Watcher", UseFileWatcher);
            return true;
        }

        [MenuItem(MenuRoot + "Use Polling Fallback", true, UsePollingFallbackMenuPriority)]
        private static bool ValidateUsePollingFallback()
        {
            Menu.SetChecked(MenuRoot + "Use Polling Fallback", UsePollingFallback);
            return true;
        }

        internal static bool IsEnabled
        {
            get
            {
                bool defaultEnabled = Application.platform == RuntimePlatform.LinuxEditor;
                return EditorPrefs.GetBool(EnabledPreferenceKey, defaultEnabled);
            }
            set
            {
                if (EditorPrefs.GetBool(EnabledPreferenceKey, Application.platform == RuntimePlatform.LinuxEditor) == value)
                {
                    return;
                }

                EditorPrefs.SetBool(EnabledPreferenceKey, value);
                ResetMonitoring();
            }
        }

        internal static int ScopeValue
        {
            get => EditorPrefs.GetInt(ScopePreferenceKey, (int)RefreshScope.ScriptsOnly);
            set
            {
                if (EditorPrefs.GetInt(ScopePreferenceKey, (int)RefreshScope.ScriptsOnly) == value)
                {
                    return;
                }

                EditorPrefs.SetInt(ScopePreferenceKey, value);
                ResetMonitoring();
            }
        }

        internal static string CustomExtensions
        {
            get => EditorPrefs.GetString(CustomExtensionsPreferenceKey, DefaultCustomExtensions);
            set
            {
                if (EditorPrefs.GetString(CustomExtensionsPreferenceKey, DefaultCustomExtensions) == value)
                {
                    return;
                }

                EditorPrefs.SetString(CustomExtensionsPreferenceKey, value);
                ResetMonitoring();
            }
        }

        internal static bool RespectUnityAutoRefresh
        {
            get => EditorPrefs.GetBool(RespectUnityAutoRefreshPreferenceKey, true);
            set
            {
                if (EditorPrefs.GetBool(RespectUnityAutoRefreshPreferenceKey, true) == value)
                {
                    return;
                }

                EditorPrefs.SetBool(RespectUnityAutoRefreshPreferenceKey, value);
                ResetMonitoring();
            }
        }

        internal static bool RefreshInPlayMode
        {
            get => EditorPrefs.GetBool(RefreshInPlayModePreferenceKey, false);
            set => EditorPrefs.SetBool(RefreshInPlayModePreferenceKey, value);
        }

        internal static bool ForceUpdate
        {
            get => EditorPrefs.GetBool(ForceUpdatePreferenceKey, false);
            set => EditorPrefs.SetBool(ForceUpdatePreferenceKey, value);
        }

        internal static bool UseFileWatcher
        {
            get => EditorPrefs.GetBool(UseFileWatcherPreferenceKey, true);
            set
            {
                if (EditorPrefs.GetBool(UseFileWatcherPreferenceKey, true) == value)
                {
                    return;
                }

                EditorPrefs.SetBool(UseFileWatcherPreferenceKey, value);
                ResetMonitoring();
            }
        }

        // File events are exactly what is unreliable on the Linux editor, so the backup path is on by
        // default there. Other platforms keep it off; their watcher is dependable enough.
        private static bool DefaultUsePollingFallback => Application.platform == RuntimePlatform.LinuxEditor;

        internal static bool UsePollingFallback
        {
            get => EditorPrefs.GetBool(UsePollingFallbackPreferenceKey, DefaultUsePollingFallback);
            set
            {
                if (EditorPrefs.GetBool(UsePollingFallbackPreferenceKey, DefaultUsePollingFallback) == value)
                {
                    return;
                }

                EditorPrefs.SetBool(UsePollingFallbackPreferenceKey, value);
                ResetMonitoring();
            }
        }

        internal static float ScanIntervalSeconds
        {
            get => EditorPrefs.GetFloat(ScanIntervalPreferenceKey, (float)DefaultScanIntervalSeconds);
            set => EditorPrefs.SetFloat(ScanIntervalPreferenceKey, Mathf.Max(0.1f, value));
        }

        internal static float SettleDelaySeconds
        {
            get => EditorPrefs.GetFloat(SettleDelayPreferenceKey, (float)DefaultSettleDelaySeconds);
            set => EditorPrefs.SetFloat(SettleDelayPreferenceKey, Mathf.Max(0.05f, value));
        }

        private static RefreshScope CurrentScope
        {
            get
            {
                int value = Mathf.Clamp(ScopeValue, 0, 2);
                return (RefreshScope)value;
            }
        }

        private static bool UnityAutoRefreshEnabled => EditorPrefs.GetBool("kAutoRefresh", true);

        internal static void ResetMonitoring()
        {
            CacheWatchConfiguration();
            DisposeFileWatcher();
            SetupFileWatcher();
            _lastKnownTimestamp = GetLatestTimestamp();
            _pendingRefreshTime = -1.0d;
            _watcherRestartTime = -1.0d;
            _fileSystemChangeDetected = false;
            _watcherFailed = false;
            _catchUpScanPending = false;
            _watcherRestartAttempts = 0;
            _pollingForcedByWatcherLoss = false;
            _nextScanTime = 0.0d;
        }

        // Must run on the main thread. Everything the watcher callback needs is copied here.
        private static void CacheWatchConfiguration()
        {
            RefreshScope scope = CurrentScope;
            _watchedScope = (int)scope;
            _watchedExtensions = scope == RefreshScope.CustomExtensions
                ? GetCustomExtensionSet().ToArray()
                : ScriptExtensions;
        }

        private static void SetScope(RefreshScope scope)
        {
            EditorPrefs.SetInt(ScopePreferenceKey, (int)scope);
            ResetMonitoring();
        }

        private static void ToggleBool(string key, bool defaultValue)
        {
            EditorPrefs.SetBool(key, !EditorPrefs.GetBool(key, defaultValue));
        }

        private static void OnEditorUpdate()
        {
            if (!IsEnabled || ShouldSkipRefresh())
            {
                return;
            }

            double now = EditorApplication.timeSinceStartup;

            if (_fileSystemChangeDetected)
            {
                _fileSystemChangeDetected = false;
                MarkDirty();
            }

            // A dead watcher raises nothing and never recovers on its own, so rebuild it and rescan
            // to recover whatever it missed while it was down.
            if (_watcherFailed)
            {
                _watcherFailed = false;
                _catchUpScanPending = true;
                DisposeFileWatcher();

                if (_watcherRestartAttempts < MaxWatcherRestartAttempts)
                {
                    _watcherRestartAttempts++;
                    _watcherRestartTime = now + WatcherRestartDelaySeconds;
                }
                else if (!_pollingForcedByWatcherLoss)
                {
                    // Out of retries: stay on polling rather than retrying (and logging) forever.
                    _pollingForcedByWatcherLoss = true;
                    _watcherRestartTime = -1.0d;
                    Debug.LogWarning(
                        "Editor auto refresh: file watcher kept failing, falling back to polling. "
                        + "This is usually the inotify watch limit (fs.inotify.max_user_watches).");
                }
            }

            if (_watcherRestartTime > 0.0d && now >= _watcherRestartTime)
            {
                _watcherRestartTime = -1.0d;
                SetupFileWatcher();
            }

            // The catch-up scan runs even with polling off; it is the only way to see edits made
            // during the domain reload or a watcher outage.
            bool pollingActive = UsePollingFallback || _pollingForcedByWatcherLoss;
            bool shouldScan = _catchUpScanPending || (pollingActive && now >= _nextScanTime);

            if (now >= _nextScanTime)
            {
                _nextScanTime = now + ScanIntervalSeconds;
            }

            if (shouldScan)
            {
                _catchUpScanPending = false;
                long latestTimestamp = GetLatestTimestamp();

                if (latestTimestamp > _lastKnownTimestamp)
                {
                    _lastKnownTimestamp = latestTimestamp;
                    MarkDirty();
                }
            }

            if (_pendingRefreshTime > 0.0d && now >= _pendingRefreshTime)
            {
                _pendingRefreshTime = -1.0d;

                // Baseline before refreshing: a script refresh can reload the domain inside this
                // call and never return, which would otherwise leave the baseline stale.
                _lastKnownTimestamp = GetLatestTimestamp();
                RefreshAssetDatabase();
            }
        }

        private static bool ShouldSkipRefresh()
        {
            if (RespectUnityAutoRefresh && !UnityAutoRefreshEnabled)
            {
                return true;
            }

            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                return true;
            }

            return !RefreshInPlayMode && EditorApplication.isPlayingOrWillChangePlaymode;
        }

        private static long GetLatestTimestamp()
        {
            if (!Directory.Exists("Assets"))
            {
                return 0L;
            }

            long latestTimestamp = 0L;
            UpdateLatestTimestamp(ref latestTimestamp);
            return latestTimestamp;
        }

        private static void UpdateLatestTimestamp(ref long latestTimestamp)
        {
            try
            {
                foreach (string path in Directory.EnumerateFiles("Assets", "*", SearchOption.AllDirectories))
                {
                    if (!ShouldWatchPath(path))
                    {
                        continue;
                    }

                    long timestamp = File.GetLastWriteTimeUtc(path).Ticks;
                    if (timestamp > latestTimestamp)
                    {
                        latestTimestamp = timestamp;
                    }
                }
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Editor auto refresh skipped scan: {exception.Message}");
            }
        }

        private static void SetupFileWatcher()
        {
            if (!UseFileWatcher || !Directory.Exists("Assets"))
            {
                return;
            }

            try
            {
                _fileSystemWatcher = new FileSystemWatcher(Path.GetFullPath("Assets"))
                {
                    IncludeSubdirectories = true,
                    InternalBufferSize = WatcherBufferSize,
                    NotifyFilter = NotifyFilters.LastWrite
                        | NotifyFilters.FileName
                        | NotifyFilters.DirectoryName
                        | NotifyFilters.CreationTime
                };

                _fileSystemWatcher.Changed += OnFileSystemEvent;
                _fileSystemWatcher.Created += OnFileSystemEvent;
                _fileSystemWatcher.Deleted += OnFileSystemEvent;
                _fileSystemWatcher.Renamed += OnRenamedFileSystemEvent;
                _fileSystemWatcher.Error += OnFileSystemError;
                _fileSystemWatcher.EnableRaisingEvents = true;
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Editor auto refresh could not start file watcher: {exception.Message}");
                _watcherFailed = true;
            }
        }

        private static void OnFileSystemError(object sender, ErrorEventArgs args)
        {
            _watcherFailed = true;
        }

        private static void OnRenamedFileSystemEvent(object sender, RenamedEventArgs args)
        {
            // An exception escaping a watcher callback tears down its dispatch thread for good, so
            // nothing may propagate out of here.
            try
            {
                if (ShouldWatchPath(args.FullPath) || ShouldWatchPath(args.OldFullPath))
                {
                    _fileSystemChangeDetected = true;
                }
            }
            catch (Exception)
            {
                _fileSystemChangeDetected = true;
            }
        }

        private static void OnFileSystemEvent(object sender, FileSystemEventArgs args)
        {
            try
            {
                if (ShouldWatchPath(args.FullPath))
                {
                    _fileSystemChangeDetected = true;
                }
            }
            catch (Exception)
            {
                _fileSystemChangeDetected = true;
            }
        }

        private static void MarkDirty()
        {
            _pendingRefreshTime = EditorApplication.timeSinceStartup + SettleDelaySeconds;
        }

        private static bool ShouldWatchPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            string fileName = Path.GetFileName(path);
            if (string.IsNullOrEmpty(fileName)
                || fileName.StartsWith(".", StringComparison.Ordinal)
                || fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith("~", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (Directory.Exists(path))
            {
                return false;
            }

            // Reads only the cached snapshot: this runs on the watcher's background thread too,
            // where touching EditorPrefs throws and kills event dispatch for the rest of the session.
            if (_watchedScope == (int)RefreshScope.AllAssets)
            {
                return true;
            }

            string[] extensions = _watchedExtensions;
            if (extensions == null)
            {
                return true;
            }

            string extension = Path.GetExtension(path);

            return extensions.Any(candidate => string.Equals(candidate, extension, StringComparison.OrdinalIgnoreCase));
        }

        private static IEnumerable<string> GetCustomExtensionSet()
        {
            return CustomExtensions
                .Split(new[] { ';', ',', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(extension => extension.StartsWith(".", StringComparison.Ordinal) ? extension : "." + extension)
                .Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static void RefreshAssetDatabase()
        {
            ImportAssetOptions options = ForceUpdate ? ImportAssetOptions.ForceUpdate : ImportAssetOptions.Default;
            AssetDatabase.Refresh(options);
        }

        private static void DisposeFileWatcher()
        {
            if (_fileSystemWatcher == null)
            {
                return;
            }

            try
            {
                _fileSystemWatcher.EnableRaisingEvents = false;
            }
            catch (Exception)
            {
                // A watcher that already failed can throw here; the dispose below still cleans up.
            }

            _fileSystemWatcher.Changed -= OnFileSystemEvent;
            _fileSystemWatcher.Created -= OnFileSystemEvent;
            _fileSystemWatcher.Deleted -= OnFileSystemEvent;
            _fileSystemWatcher.Renamed -= OnRenamedFileSystemEvent;
            _fileSystemWatcher.Error -= OnFileSystemError;
            _fileSystemWatcher.Dispose();
            _fileSystemWatcher = null;
        }
    }

    public sealed class UnityAutoReloadSettingsWindow : EditorWindow
    {
        private string _customExtensions;

        public static void Open()
        {
            var window = GetWindow<UnityAutoReloadSettingsWindow>("Unity Auto Reload");
            window.minSize = new Vector2(440.0f, 520.0f);
            window.Show();
        }

        private void OnEnable()
        {
            _customExtensions = UnityAutoReload.CustomExtensions;
        }

        private void OnGUI()
        {
            bool enabled = UnityAutoReload.IsEnabled;
            int scopeValue = UnityAutoReload.ScopeValue;
            bool respectUnityAutoRefresh = UnityAutoReload.RespectUnityAutoRefresh;
            bool refreshInPlayMode = UnityAutoReload.RefreshInPlayMode;
            bool forceUpdate = UnityAutoReload.ForceUpdate;
            bool useFileWatcher = UnityAutoReload.UseFileWatcher;
            bool usePollingFallback = UnityAutoReload.UsePollingFallback;
            float scanIntervalSeconds = UnityAutoReload.ScanIntervalSeconds;
            float settleDelaySeconds = UnityAutoReload.SettleDelaySeconds;

            EditorGUI.BeginChangeCheck();

            EditorGUILayout.HelpBox(
                "Refreshes Unity when external file changes are missed. Settings are stored in EditorPrefs, so they are local to this user and machine.",
                MessageType.Info);

            enabled = EditorGUILayout.Toggle(
                new GUIContent(
                    "Enabled",
                    "Turns the workaround on or off. Defaults on for Linux Editor and off on other platforms."),
                enabled);
            scopeValue = EditorGUILayout.Popup(
                new GUIContent(
                    "Refresh Scope",
                    "Scripts Only watches compile-related files. All Assets watches everything under Assets. Custom Extensions watches the extension list below."),
                scopeValue,
                new[] { "Scripts Only", "All Assets", "Custom Extensions" });

            _customExtensions = EditorGUILayout.TextField(
                new GUIContent(
                    "Custom Extensions",
                    "Semicolon, comma, space, or newline separated extensions. Used only when Refresh Scope is Custom Extensions."),
                _customExtensions);
            respectUnityAutoRefresh = EditorGUILayout.Toggle(
                new GUIContent(
                    "Respect Unity Auto Refresh",
                    "If Unity's own Auto Refresh preference is disabled, this workaround also stays inactive."),
                respectUnityAutoRefresh);
            refreshInPlayMode = EditorGUILayout.Toggle(
                new GUIContent(
                    "Refresh In Play Mode",
                    "Allows refresh while playing. Usually keep off because script refresh can interrupt play mode workflows."),
                refreshInPlayMode);
            forceUpdate = EditorGUILayout.Toggle(
                new GUIContent(
                    "Use Force Update",
                    "Uses ImportAssetOptions.ForceUpdate. Stronger, but can be slower. Usually keep off unless normal refresh misses changes."),
                forceUpdate);
            useFileWatcher = EditorGUILayout.Toggle(
                new GUIContent(
                    "Use File Watcher",
                    "Uses OS file events for quick detection. Low overhead, but can be unreliable on some Linux setups or mounted drives."),
                useFileWatcher);
            usePollingFallback = EditorGUILayout.Toggle(
                new GUIContent(
                    "Use Polling Fallback",
                    "Scans watched files on an interval as a backup when file events fail. More reliable, with small cost based on project size and scope."),
                usePollingFallback);
            scanIntervalSeconds = EditorGUILayout.FloatField(
                new GUIContent(
                    "Polling Interval",
                    "Seconds between polling scans. The editor update runs every frame, but file scanning only happens after this interval."),
                scanIntervalSeconds);
            settleDelaySeconds = EditorGUILayout.FloatField(
                new GUIContent(
                    "Settle Delay",
                    "Seconds to wait after a detected change before refreshing, so multi-file saves/imports can finish first."),
                settleDelaySeconds);

            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                "Polling latency is up to Polling Interval + Settle Delay before Unity starts refreshing. Lower values feel better for CSV/table editing; higher values are quieter for large projects.",
                MessageType.None);

            if (EditorGUI.EndChangeCheck())
            {
                UnityAutoReload.IsEnabled = enabled;
                UnityAutoReload.ScopeValue = scopeValue;
                UnityAutoReload.CustomExtensions = _customExtensions;
                UnityAutoReload.RespectUnityAutoRefresh = respectUnityAutoRefresh;
                UnityAutoReload.RefreshInPlayMode = refreshInPlayMode;
                UnityAutoReload.ForceUpdate = forceUpdate;
                UnityAutoReload.UseFileWatcher = useFileWatcher;
                UnityAutoReload.UsePollingFallback = usePollingFallback;
                UnityAutoReload.ScanIntervalSeconds = scanIntervalSeconds;
                UnityAutoReload.SettleDelaySeconds = settleDelaySeconds;
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Presets", EditorStyles.boldLabel);

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Script Work"))
                {
                    UnityAutoReload.ScopeValue = 0;
                    UnityAutoReload.UseFileWatcher = true;
                    UnityAutoReload.UsePollingFallback = true;
                    UnityAutoReload.ScanIntervalSeconds = 1.0f;
                    UnityAutoReload.SettleDelaySeconds = 0.75f;
                    UnityAutoReload.ForceUpdate = false;
                    _customExtensions = UnityAutoReload.CustomExtensions;
                }

                if (GUILayout.Button("CSV/Data Editing"))
                {
                    UnityAutoReload.ScopeValue = 2;
                    UnityAutoReload.CustomExtensions = ".cs;.asmdef;.asmref;.rsp;.csv;.json;.txt";
                    UnityAutoReload.UseFileWatcher = true;
                    UnityAutoReload.UsePollingFallback = true;
                    UnityAutoReload.ScanIntervalSeconds = 0.25f;
                    UnityAutoReload.SettleDelaySeconds = 0.15f;
                    UnityAutoReload.ForceUpdate = false;
                    _customExtensions = UnityAutoReload.CustomExtensions;
                }
            }

            EditorGUILayout.Space();

            if (GUILayout.Button("Refresh Now"))
            {
                AssetDatabase.Refresh(UnityAutoReload.ForceUpdate
                    ? ImportAssetOptions.ForceUpdate
                    : ImportAssetOptions.Default);
                UnityAutoReload.ResetMonitoring();
            }
        }
    }
}
