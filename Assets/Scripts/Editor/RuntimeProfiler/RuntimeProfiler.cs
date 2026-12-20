using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.PackageManager;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;
using Debug = UnityEngine.Debug;

namespace MoodyBlues.EditorTools.RuntimeProfiler
{
    /// <summary>The live figures shown in the window's stats strip.</summary>
    internal struct ProfilerStats
    {
        public bool HasRecorder;
        public bool Recording;
        public string RecordingState;
        public int Tracked;
        public int IdsUsed;
        public double EventsPerSecond;
        public double BytesPerSecond;
        public double CaptureTickMs;
        public PollCosts Cost;
        public int WatchedRoots;
    }

    /// <summary>
    /// The MoodyBlues runtime profiler's engine: an Editor-only auditor of recorded play sessions
    /// (see <see cref="RuntimeAuditor"/>), its on/off switch, and the log it fills. Nothing of it
    /// exists in player builds (the assembly is Editor-only, and the recorder's audit hooks are
    /// compiled out).
    ///
    /// The engine starts before the first scene of a Play session loads (RuntimeInitializeOnLoadMethod,
    /// BeforeSceneLoad), and each session manager binds the auditor from its own Awake, so the
    /// first frame of every scene is audited. EnteredPlayMode is only a safety net. Switching
    /// auditing on mid-play starts it with "now" as the baseline.
    ///
    /// The audit runs once per rendered frame as a player-loop step at the start of PostLateUpdate:
    /// after every LateUpdate, so after the capture tick (MoodyBluesTickDriver, order 1000)
    /// whatever the scripts' execution orders are, and without adding anything to the scene.
    /// </summary>
    [InitializeOnLoad]
    internal static class RuntimeProfiler
    {
        private const string AuditingPref = "MoodyBlues.RuntimeProfiler.Auditing";
        private const string ClearOnPlayPref = "MoodyBlues.RuntimeProfiler.ClearOnPlay";
        private const string PauseOnErrorPref = "MoodyBlues.RuntimeProfiler.PauseOnError";
        private const string LogState = "MoodyBlues.RuntimeProfiler.Log";

        private struct ProfilerUpdate { }

        public static readonly ProfilerLog Log = new();

        private static readonly List<string> UnhookedAssemblyNames = new();
        private static RuntimeAuditor _auditor;
        private static bool _running;
        private static bool _reportedLoopError;
        private static bool _clearedThisPlay;

        /// <summary>What first started the engine in this Play session (BeforeSceneLoad, EnteredPlayMode, a script reload, or a mid-play switch-on). For tests.</summary>
        internal static string FirstStartSource { get; private set; }

        private static MoodyBluesStreamer _rateStreamer;
        private static long _rateEvents;
        private static long _rateBytes;
        private static double _rateTime;
        private static double _eventsPerSecond;
        private static double _bytesPerSecond;

        static RuntimeProfiler()
        {
            Log.LoadJson(SessionState.GetString(LogState, string.Empty));
            AssemblyReloadEvents.beforeAssemblyReload += SaveLog;
            EditorApplication.quitting += SaveLog;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;

            // A script reload during Play mode: pick the audit back up.
            if (EditorApplication.isPlayingOrWillChangePlaymode && EditorApplication.isPlaying && Auditing) Start("ScriptReload");
        }

        // ---- Switches -------------------------------------------------------------------------

        /// <summary>Whether the audit runs while playing. Remembered across Editor sessions.</summary>
        public static bool Auditing
        {
            get => _auditingOverride ?? EditorPrefs.GetBool(AuditingPref, true);
            set
            {
                if (value == Auditing) return;
                EditorPrefs.SetBool(AuditingPref, value);
                Apply();
            }
        }

        // Tests switch the audit without touching the developer's Editor preferences.
        private static bool? _auditingOverride;

        internal static void OverrideAuditingForTests(bool? value)
        {
            _auditingOverride = value;
            Apply();
        }

        private static void Apply()
        {
            if (Auditing && EditorApplication.isPlaying) Start("SwitchedOn");
            else Stop();
        }

        public static bool ClearOnPlay
        {
            get => EditorPrefs.GetBool(ClearOnPlayPref, false);
            set => EditorPrefs.SetBool(ClearOnPlayPref, value);
        }

        public static bool PauseOnError
        {
            get => EditorPrefs.GetBool(PauseOnErrorPref, false);
            set => EditorPrefs.SetBool(PauseOnErrorPref, value);
        }

        public static bool IsRunning => _running;

        /// <summary>User assemblies (Assets and embedded packages) that cannot call the hooked API, as of the last Play start.</summary>
        public static IReadOnlyList<string> UnhookedAssemblies => UnhookedAssemblyNames;

        public static RuntimeAuditor Auditor => _auditor;

        // ---- Lifecycle ------------------------------------------------------------------------

        // With domain reload disabled the statics survive between Play sessions: start clean.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetForPlay()
        {
            _clearedThisPlay = false;
            FirstStartSource = null;
            if (_running || _auditor != null) Stop();
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void BeforeFirstScene()
        {
            ClearOnPlayOnce();
            if (Auditing) Start("BeforeSceneLoad");
        }

        private static void ClearOnPlayOnce()
        {
            if (_clearedThisPlay) return;
            _clearedThisPlay = true;
            if (ClearOnPlay) Log.Clear();
        }

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            switch (change)
            {
                case PlayModeStateChange.EnteredPlayMode:
                    ClearOnPlayOnce();
                    if (Auditing) Start("EnteredPlayMode");
                    break;
                case PlayModeStateChange.ExitingPlayMode:
                    Stop();
                    SaveLog();
                    _clearedThisPlay = false;
                    break;
            }
        }

        private static void Start(string source)
        {
            if (_running)
            {
                MoodyBluesAudit.Enabled = true; // something else (a test fixture) may have cleared it
                return;
            }

            FirstStartSource ??= source;
            _auditor = new RuntimeAuditor(OnFinding);
            MoodyBluesAudit.Enabled = true;
            MoodyBluesAudit.Reported += _auditor.OnAuditEntry;
            MoodyBluesAudit.Hooked += _auditor.OnHook;
            MoodyBluesAudit.SessionReady += OnSessionReady;
            InstallLoop();
            ScanAssemblies();
            _running = true;
            _reportedLoopError = false;
            _rateStreamer = null;
        }

        // A session manager finished its scene walk: audit that scene from its first frame.
        private static void OnSessionReady(MoodyBluesSessionManager session) => _auditor?.BindAtSceneStart(session);

        private static void Stop()
        {
            if (!_running && _auditor == null) return;

            MoodyBluesAudit.Enabled = false;
            if (_auditor != null)
            {
                MoodyBluesAudit.Reported -= _auditor.OnAuditEntry;
                MoodyBluesAudit.Hooked -= _auditor.OnHook;
                MoodyBluesAudit.SessionReady -= OnSessionReady;
                _auditor.Unbind();
            }

            _auditor = null;
            _running = false;
            RemoveLoop();
        }

        private static void SaveLog() => SessionState.SetString(LogState, Log.ToJson());

        private static void OnFinding(Finding finding)
        {
            int before = Log.CountOf(AuditSeverity.Error);
            Log.Add(finding, DateTime.UtcNow.Ticks);

            if (finding.Severity == AuditSeverity.Error && Log.CountOf(AuditSeverity.Error) > before && PauseOnError && EditorApplication.isPlaying)
            {
                EditorApplication.isPaused = true;
            }
        }

        // ---- The per-frame step ---------------------------------------------------------------

        private static void InstallLoop()
        {
            PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
            for (int i = 0; i < loop.subSystemList.Length; i++)
            {
                if (loop.subSystemList[i].type != typeof(PostLateUpdate)) continue;

                PlayerLoopSystem post = loop.subSystemList[i];
                var list = new List<PlayerLoopSystem>(post.subSystemList ?? Array.Empty<PlayerLoopSystem>());
                list.RemoveAll(s => s.type == typeof(ProfilerUpdate));
                list.Insert(0, new PlayerLoopSystem { type = typeof(ProfilerUpdate), updateDelegate = OnLoop });
                post.subSystemList = list.ToArray();
                loop.subSystemList[i] = post;
                PlayerLoop.SetPlayerLoop(loop);
                return;
            }
        }

        private static void RemoveLoop()
        {
            PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
            bool changed = false;
            for (int i = 0; i < loop.subSystemList.Length; i++)
            {
                PlayerLoopSystem sub = loop.subSystemList[i];
                if (sub.subSystemList == null) continue;

                var list = new List<PlayerLoopSystem>(sub.subSystemList);
                if (list.RemoveAll(s => s.type == typeof(ProfilerUpdate)) == 0) continue;

                sub.subSystemList = list.ToArray();
                loop.subSystemList[i] = sub;
                changed = true;
            }

            if (changed) PlayerLoop.SetPlayerLoop(loop);
        }

        private static void OnLoop()
        {
            if (!_running || !Application.isPlaying) return;

            try
            {
                MoodyBluesSessionManager session = MoodyBluesSessionManager.Instance;
                if (session == null)
                {
                    if (_auditor.IsBound) _auditor.Unbind();
                    return;
                }

                if (!_auditor.IsBoundTo(session)) _auditor.Bind(session);
                _auditor.Poll();
                SampleRates(session);
            }
            catch (Exception ex)
            {
                // Never let the profiler break the game's frame; say so once.
                if (_reportedLoopError) return;
                _reportedLoopError = true;
                Debug.LogError($"MoodyBlues runtime profiler: the audit failed and will keep failing quietly - {ex}");
            }
        }

        // ---- Stats ----------------------------------------------------------------------------

        private static void SampleRates(MoodyBluesSessionManager session)
        {
            MoodyBluesStreamer streamer = session.Streamer;
            double now = Time.realtimeSinceStartupAsDouble;

            if (streamer != _rateStreamer)
            {
                _rateStreamer = streamer;
                _rateEvents = streamer?.EnqueuedEvents ?? 0;
                _rateBytes = streamer?.EnqueuedBytes ?? 0;
                _rateTime = now;
                _eventsPerSecond = _bytesPerSecond = 0;
                return;
            }

            if (streamer == null || now - _rateTime < 0.5) return;

            _eventsPerSecond = (streamer.EnqueuedEvents - _rateEvents) / (now - _rateTime);
            _bytesPerSecond = (streamer.EnqueuedBytes - _rateBytes) / (now - _rateTime);
            _rateEvents = streamer.EnqueuedEvents;
            _rateBytes = streamer.EnqueuedBytes;
            _rateTime = now;
        }

        public static ProfilerStats GetStats()
        {
            MoodyBluesSessionManager session = MoodyBluesSessionManager.Instance;
            var stats = new ProfilerStats();
            if (!_running || session == null || _auditor == null || !_auditor.IsBoundTo(session)) return stats;

            stats.HasRecorder = true;
            stats.Recording = session.Streamer != null;
            stats.RecordingState = session.Streamer != null ? session.Streamer.State.ToString() : "Not recording";
            stats.Tracked = session.TrackedCount;
            stats.IdsUsed = session.IdsUsed;
            stats.EventsPerSecond = _eventsPerSecond;
            stats.BytesPerSecond = _bytesPerSecond;
            stats.CaptureTickMs = session.LastCaptureTickMs;
            stats.Cost = _auditor.AverageCosts;
            stats.WatchedRoots = _auditor.WatchedRootCount;
            return stats;
        }

        // ---- Unhooked assemblies --------------------------------------------------------------

        // The hooks only exist for code that can call the hooked API, which means an assembly that
        // references MoodyBlues (or the predefined Assembly-CSharp, which references everything).
        // Editor assemblies are not player code and not listed.
        private static void ScanAssemblies()
        {
            UnhookedAssemblyNames.Clear();
            foreach (UnityEditor.Compilation.Assembly assembly in CompilationPipeline.GetAssemblies(AssembliesType.PlayerWithoutTestAssemblies))
            {
                if (assembly.name == "MoodyBlues" || !IsUserAssembly(assembly)) continue;

                bool hooked = false;
                foreach (UnityEditor.Compilation.Assembly reference in assembly.assemblyReferences)
                {
                    if (reference.name == "MoodyBlues") { hooked = true; break; }
                }

                if (hooked) continue;
                UnhookedAssemblyNames.Add(assembly.name);
                Log.AddOnce(new Finding
                {
                    Category = ProfilerCategory.Setup,
                    Severity = AuditSeverity.Info,
                    Key = $"setup:assembly:{assembly.name}",
                    Title = ProfilerAdvice.TitleFor(ProfilerCategory.Setup, "setup:assembly:"),
                    Message = $"Assembly '{assembly.name}' does not reference MoodyBlues, so its Instantiate, Destroy, SetActive and SetParent calls are not hooked and its changes are not recorded.",
                    ObjectPath = assembly.name,
                }, DateTime.UtcNow.Ticks);
            }

            UnhookedAssemblyNames.Sort(StringComparer.Ordinal);
        }

        // Assets/ and embedded packages only: registry and built-in packages are not ours to hook.
        private static bool IsUserAssembly(UnityEditor.Compilation.Assembly assembly)
        {
            if (assembly.sourceFiles == null || assembly.sourceFiles.Length == 0) return false;

            string first = assembly.sourceFiles[0];
            if (first.StartsWith("Assets/", StringComparison.Ordinal)) return true;
            if (!first.StartsWith("Packages/", StringComparison.Ordinal)) return false;

            UnityEditor.PackageManager.PackageInfo package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(first);
            return package != null && package.source == PackageSource.Embedded;
        }
    }
}
