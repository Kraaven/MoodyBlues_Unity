using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using UnityEngine;
using Object = UnityEngine.Object;

[assembly: InternalsVisibleTo("MoodyBlues.Tests.ObjectHooks")]
[assembly: InternalsVisibleTo("MoodyBlues.Tests.ObjectHooks.EditMode")]

namespace MoodyBlues
{
    /// <summary>
    /// Stand-ins for the Unity calls that create, destroy, activate or re-parent objects. At build
    /// time the MoodyBlues IL post-processor rewrites every such call in user code into a call to
    /// the matching method here, so the recorder sees objects come and go without the game doing
    /// anything. The methods are public so code the post-processor skips (editor tools, tests) can
    /// call them directly.
    ///
    /// Every method runs the real Unity call exactly once and keeps its result, its exceptions and
    /// its edit-mode behaviour. It then reports to <c>ObjectEvents</c>, which does nothing outside
    /// play mode or without a live recorder. Exceptions come from Unity itself: when the target
    /// is null or destroyed the real call is made straight away so Unity throws what it always did.
    ///
    /// Main thread only, like the Unity calls they wrap. Not reachable from Burst code (the
    /// post-processor leaves Burst-compiled methods alone).
    /// </summary>
    public static partial class MoodyBluesObjects
    {
#if UNITY_EDITOR
        // Test seam: receives "<overload>" for every hook entered and "@Event" for every ObjectEvents
        // call, so tests can prove exactly-once and the event rules. Editor only, absent from players.
        internal static Action<string, Object, Object> Observer;
#endif

        [Conditional("UNITY_EDITOR")]
        private static void Hit(string overload)
        {
#if UNITY_EDITOR
            Observer?.Invoke(overload, null, null);
#endif
        }

        [Conditional("UNITY_EDITOR")]
        private static void Note(string eventName, Object first = null, Object second = null)
        {
#if UNITY_EDITOR
            Observer?.Invoke(eventName, first, second);
#endif
        }

        /// <summary>
        /// Called by the post-processor in front of a rewritten delegate creation, to fail the way the
        /// CLR does for the original: a delegate to an instance method over a null receiver throws
        /// a bare ArgumentException (NullReferenceException for a virtual method). The rewritten delegate
        /// targets a static hook, which the CLR would accept over null and only fail on invoke.
        /// Not a hook: nothing replaces a Unity member with it.
        /// </summary>
        public static void RequireDelegateTarget(object receiver, bool virtualMethod)
        {
            if (receiver != null) return;
            if (virtualMethod) throw new NullReferenceException();
            throw new ArgumentException();
        }

        /// <summary>The scene GameObject behind a GameObject or Component, else null (assets such as Materials).</summary>
        private static GameObject ResolveGameObject(Object o)
        {
            if (o is GameObject go) return go ? go : null;
            if (o is Component c) return c ? c.gameObject : null;
            return null;
        }

        /// <summary>The target of a destroy event: only a live scene GameObject, never a component or an asset.</summary>
        private static GameObject DestroyTarget(Object o)
        {
            return o is GameObject go && go && go.scene.IsValid() ? go : null;
        }

        private static void BeginSpawn()
        {
            Note("@BeginSpawn");
            ObjectEvents.BeginSpawn();
        }

        private static void EndSpawn(GameObject original, Object clone)
        {
            GameObject cloneGameObject = ResolveGameObject(clone);
            Note("@EndSpawn", original, cloneGameObject);
            ObjectEvents.EndSpawn(original, cloneGameObject);
        }

        private static void EndCreate(GameObject created, string how)
        {
            Note("@EndCreate", created);
            ObjectEvents.EndCreate(created, how);
        }

        private static void Destroying(GameObject go)
        {
            Note("@Destroying", go);
            ObjectEvents.Destroying(go);
        }

        private static void DestroyScheduled(GameObject go)
        {
            Note("@DestroyScheduled", go);
            ObjectEvents.DestroyScheduled(go);
        }

        private static void ReportActive(GameObject go, bool before)
        {
            // The callbacks of SetActive can destroy or re-toggle the object, so judge the state it ended in.
            if (!go || go.activeSelf == before) return;
            Note("@ActiveChanged", go);
            ObjectEvents.ActiveChanged(go);
        }

        private static void ReportParent(Transform t, Transform before)
        {
            if (!t || t.parent == before) return;
            Note("@ParentChanged", t);
            ObjectEvents.ParentChanged(t);
        }

        private static T Created<T>(T o, string how) where T : Object
        {
            GameObject go = ResolveGameObject(o);
            if (go != null)
            {
                Note("@CreatedUnsupported", go);
                ObjectEvents.CreatedUnsupported(go, how);
            }

            return o;
        }

        private struct ActiveSnapshot
        {
            public GameObject Go;
            public bool Was;
        }

        private static void Snapshot(List<ActiveSnapshot> list, Object o)
        {
            if (o is GameObject go && go) list.Add(new ActiveSnapshot { Go = go, Was = go.activeSelf });
        }

        private static void ReportActive(List<ActiveSnapshot> list)
        {
            for (int i = 0; i < list.Count; i++) ReportActive(list[i].Go, list[i].Was);
        }

        /// <summary>
        /// Registers the clones of an async instantiate once the operation completes. A cancelled
        /// operation yields no result, so nothing is reported for it.
        /// </summary>
        private static AsyncInstantiateOperation<T> TrackAsync<T>(AsyncInstantiateOperation<T> operation, T original) where T : Object
        {
            GameObject source = ResolveGameObject(original);
            if (source == null || operation == null) return operation;

            operation.completed += _ => ReportAsync(operation, source);
            return operation;
        }

        private static void ReportAsync<T>(AsyncInstantiateOperation<T> operation, GameObject source) where T : Object
        {
            T[] result = operation.Result;
            if (result == null) return;

            for (int i = 0; i < result.Length; i++)
            {
                GameObject clone = ResolveGameObject(result[i]);
                if (clone == null) continue;
                Note("@Spawned", source, clone);
                ObjectEvents.Spawned(source, clone);
            }
        }

        /// <summary>
        /// Reusable scratch lists so the synchronous hooks allocate nothing. Rent/Return nest, since
        /// a callback fired by the wrapped Unity call may hit another hook.
        /// </summary>
        private static class ListPool<T>
        {
            private static readonly Stack<List<T>> Free = new Stack<List<T>>();

            public static List<T> Rent() => Free.Count > 0 ? Free.Pop() : new List<T>();

            public static void Return(List<T> list)
            {
                list.Clear();
                Free.Push(list);
            }
        }
    }
}
