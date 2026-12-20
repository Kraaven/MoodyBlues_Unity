using System;
using System.Text;
using UnityEngine;

namespace MoodyBlues
{
    // The three enums exist in players too: the runtime's [Conditional("UNITY_EDITOR")] audit helpers name
    // them in their signatures, which are compiled even where every call is dropped.

    internal enum AuditCategory
    {
        /// <summary>An object was created in a way the recorder cannot describe.</summary>
        Created,
        Destroyed,
        Active,
        Parent,

        /// <summary>The recorder's own bookkeeping: clamps, promotions, ID exhaustion, resyncs, structure mismatches.</summary>
        Tracking,
    }

    internal enum AuditSeverity
    {
        Info,
        Warning,
        Error,
    }

    /// <summary>A hooked operation, as ObjectEvents saw it. Lets the runtime profiler tell hooked changes from ones that bypassed the hooks.</summary>
    internal enum AuditHook
    {
        /// <summary>A spawn was registered (target: the clone's root GameObject).</summary>
        Spawned,

        /// <summary>Destroy/DestroyImmediate of a GameObject, before it happens.</summary>
        Destroying,

        /// <summary>Destroy(go, delay) with a delay above zero.</summary>
        DestroyScheduled,

        /// <summary>After activeSelf really changed (target: the GameObject).</summary>
        ActiveChanged,

        /// <summary>After the parent really changed (target: the Transform).</summary>
        ParentChanged,
    }

#if UNITY_EDITOR
    internal readonly struct AuditEntry
    {
        public readonly AuditCategory Category;
        public readonly AuditSeverity Severity;

        /// <summary>Groups repeats of one problem (for example "created:new GameObject").</summary>
        public readonly string Key;

        /// <summary>Hierarchy path of <see cref="Target"/> when it was reported; empty if none.</summary>
        public readonly string ObjectPath;

        public readonly UnityEngine.Object Target;

        /// <summary>The ObjectID involved, or 0.</summary>
        public readonly ushort ObjectId;

        public readonly string Message;

        /// <summary>Time.realtimeSinceStartupAsDouble.</summary>
        public readonly double Time;

        public readonly int Frame;

        public AuditEntry(AuditCategory category, AuditSeverity severity, string key, string objectPath,
            UnityEngine.Object target, ushort objectId, string message, double time, int frame)
        {
            Category = category;
            Severity = severity;
            Key = key;
            ObjectPath = objectPath;
            Target = target;
            ObjectId = objectId;
            Message = message;
            Time = time;
            Frame = frame;
        }
    }

    /// <summary>
    /// Editor-only audit trail: the recorder reports what it could not record faithfully, and the
    /// editor tooling (the runtime profiler) subscribes. Compiled out of players entirely, so
    /// runtime call sites wrap their calls in a [Conditional("UNITY_EDITOR")] helper or #if.
    /// Main thread only.
    /// </summary>
    internal static class MoodyBluesAudit
    {
        /// <summary>Reports are dropped (and their paths never built) while false.</summary>
        public static bool Enabled;

        public static event Action<AuditEntry> Reported;

        /// <summary>Raised by ObjectEvents for every hooked operation, tracked or not, while <see cref="Enabled"/>.</summary>
        public static event Action<AuditHook, UnityEngine.Object> Hooked;

        /// <summary>
        /// Raised by a session manager right after its scene walk succeeded (Awake, before any other
        /// script's Awake): the moment the recorder's view of the scene is complete. The scene is not
        /// isLoaded yet, so subscribers must not enumerate its roots from the handler.
        /// </summary>
        public static event Action<MoodyBluesSessionManager> SessionReady;

        public static void NotifySessionReady(MoodyBluesSessionManager session)
        {
            if (!Enabled) return;
            Action<MoodyBluesSessionManager> handler = SessionReady;
            if (handler == null) return;

            try
            {
                handler(session);
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBluesAudit: a session subscriber threw - {ex}");
            }
        }

        /// <summary>Cheap no-op unless <see cref="Enabled"/> and something subscribes. Never throws into the caller.</summary>
        public static void NotifyHook(AuditHook hook, UnityEngine.Object target)
        {
            if (!Enabled) return;
            Action<AuditHook, UnityEngine.Object> handler = Hooked;
            if (handler == null) return;

            try
            {
                handler(hook, target);
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBluesAudit: a hook subscriber threw - {ex}");
            }
        }

        /// <summary>
        /// Reports one finding. A cheap no-op unless <see cref="Enabled"/> and something subscribes.
        /// Never throws into the caller, whatever a subscriber does.
        /// </summary>
        public static void Report(
            AuditCategory category,
            AuditSeverity severity,
            string key,
            string message,
            UnityEngine.Object target = null,
            ushort objectId = 0)
        {
            if (!Enabled) return;
            Action<AuditEntry> handler = Reported;
            if (handler == null) return;

            try
            {
                handler(new AuditEntry(
                    category, severity, key, PathOf(target), target, objectId, message,
                    Time.realtimeSinceStartupAsDouble, Time.frameCount));
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBluesAudit: a subscriber threw - {ex}");
            }
        }

        private static string PathOf(UnityEngine.Object target)
        {
            Transform t = target switch
            {
                GameObject go => go.transform,
                Component c => c.transform,
                _ => null,
            };
            if (t == null) return target != null ? target.name : string.Empty;

            var sb = new StringBuilder(t.name);
            for (Transform p = t.parent; p != null; p = p.parent) sb.Insert(0, p.name + "/");
            return sb.ToString();
        }
    }
#endif
}
