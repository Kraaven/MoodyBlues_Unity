using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace MoodyBlues
{
    /// <summary>
    /// Turns what Unity just did (or is about to do) to a GameObject into recorder events. The
    /// public API in MoodyBluesObjects calls these AROUND the real Unity call, so the receiver's
    /// view never drifts from what Unity actually did (Spec.md Sections 6.2 and 10.1).
    ///
    /// Every method is a no-op without a live recorder (outside Play mode, recording switched
    /// off), swallows its own failures rather than throwing into game code, and is main-thread only.
    /// None of them needs a recording to be running: spawns and destroys before the recording
    /// starts are still registered, and reach the receiver in the start-of-recording snapshot.
    /// </summary>
    internal static class ObjectEvents
    {
        private static MoodyBluesSessionManager Session => MoodyBluesSessionManager.Instance;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Reset()
        {
            OpenSpawns.Clear();
            QueuedSpawns.Clear();
            QueuedRoots.Clear();
            _nextOrder = 0;
        }

        // ---- Spawning -------------------------------------------------------------------------

        private struct QueuedSpawn
        {
            public int Order;
            public GameObject Original;
            public GameObject Clone;
        }

        // A clone's Awake may spawn again, so spawns nest. Each Begin takes an order number; the
        // finished spawns are held until the outermost one ends and then registered by order, so an
        // outer clone gets its ObjectIDs before the clones its own Awake made.
        private static readonly Stack<int> OpenSpawns = new();
        private static readonly List<QueuedSpawn> QueuedSpawns = new();
        private static readonly HashSet<Transform> QueuedRoots = new();
        private static int _nextOrder;

        /// <summary>Before the real Instantiate. Nests.</summary>
        internal static void BeginSpawn() => OpenSpawns.Push(_nextOrder++);

        /// <summary>After the real Instantiate; <paramref name="clone"/> is null if it threw or returned null.</summary>
        internal static void EndSpawn(GameObject original, GameObject clone)
        {
            int order = OpenSpawns.Count > 0 ? OpenSpawns.Pop() : _nextOrder++;
            Queue(order, original, clone);
        }

        /// <summary>A finished asynchronous spawn: no Begin/End pair.</summary>
        internal static void Spawned(GameObject original, GameObject clone) => Queue(_nextOrder++, original, clone);

        private static void Queue(int order, GameObject original, GameObject clone)
        {
            if (clone != null && Session != null)
            {
                QueuedSpawns.Add(new QueuedSpawn { Order = order, Original = original, Clone = clone });
                QueuedRoots.Add(clone.transform);
            }

            if (OpenSpawns.Count == 0) FlushSpawns();
        }

        private static void FlushSpawns()
        {
            if (QueuedSpawns.Count == 0) return;

            QueuedSpawns.Sort((a, b) => a.Order.CompareTo(b.Order));
            try
            {
                for (int i = 0; i < QueuedSpawns.Count; i++)
                {
                    QueuedSpawn spawn = QueuedSpawns[i];
                    try
                    {
                        RegisterSpawn(spawn.Original, spawn.Clone);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"MoodyBlues: recording a spawn failed - {ex}");
                    }
                    finally
                    {
                        if (spawn.Clone != null) QueuedRoots.Remove(spawn.Clone.transform);
                    }
                }
            }
            finally
            {
                QueuedSpawns.Clear();
                QueuedRoots.Clear();
            }
        }

        // Subtrees that are not part of a clone's own structure: clones queued from its Awake, and
        // registered spawns parented under it later. The receiver builds those from their own
        // templates, so counting them would make a clone look different from its template.
        private static bool IsOtherSpawn(Transform t) =>
            QueuedRoots.Contains(t) || (Session != null && Session.IsSpawnRoot(t));

        private static void RegisterSpawn(GameObject original, GameObject clone)
        {
            MoodyBluesSessionManager session = Session;
            if (session == null || original == null || clone == null) return;

            PrefabTemplate template = null;
            if (!session.TryGetTemplate(original, out template))
            {
                // A copy of a live spawn is fine while that spawn still has its template's shape.
                if (!(session.TryGetSpawnTemplate(original.transform, out template) && MatchesTemplate(original.transform, template)))
                {
                    template = null;
                }
            }

            if (template == null)
            {
                if (original.scene.IsValid())
                {
                    Audit(AuditCategory.Created, AuditSeverity.Warning, $"created:clone:{original.name}",
                        $"'{original.name}' is a scene object (or a spawn that no longer matches its prefab), not a library prefab, so its clone is not recorded.",
                        clone);
                }
                else
                {
                    Audit(AuditCategory.Created, AuditSeverity.Error, $"created:prefab:{original.name}",
                        $"Prefab '{original.name}' is not in the scene's prefab library, so this spawn is not recorded. Add it to the library's 'Always Include' list, or reference it from a serialized field.",
                        clone);
                }
                return;
            }

            var cloneNodes = new List<Transform>();
            var walk = new List<SceneWalk.Node>();
            SceneWalk.CollectSubtree(clone.transform, walk, IsOtherSpawn);
            CollectTransforms(clone.transform, cloneNodes);

            // The whole clone is tracked: root and every descendant, as one block of consecutive
            // IDs in walk order. A receiver maps that block onto the template's subtree by
            // position, so the clone has to have the template's structure; if a script changed it
            // (in Awake, say) only the root is tracked.
            bool sameStructure = template.Matches(walk);
            if (!sameStructure && cloneNodes.Count > 1)
            {
                string message =
                    $"'{clone.name}' does not have the same hierarchy as its prefab '{template.Name}' (something added or removed " +
                    "children while it was created). Only its root is recorded; its children will not move in the replay.";
                Debug.LogError("MoodyBluesRuntimeManager: " + message);
                Audit(AuditCategory.Tracking, AuditSeverity.Error, $"tracking:structure:{template.Name}", message, clone);
                cloneNodes.RemoveRange(1, cloneNodes.Count - 1);
            }

            // RegisterSubtree seeds each LastSent* from the just-spawned transform, matching what
            // the events below carry -- so the capture tick won't redundantly re-send them.
            ushort rootId = session.RegisterSubtree(cloneNodes);
            if (rootId == 0)
            {
                // ID space exhausted (already reported). The spawn stands -- breaking gameplay because
                // the recorder ran out of identifiers would be a far worse failure than an
                // incomplete recording -- it just isn't tracked.
                return;
            }

            session.RecordSpawn(rootId, template, cloneNodes.Count);
            Hook(AuditHook.Spawned, clone);

            // Not recording: the spawn proceeds locally and is described by the next recording's
            // start-of-recording snapshot instead, which is why it is remembered above.
            MoodyBluesStreamer streamer = session.Streamer;
            if (streamer == null) return;

            Transform t = clone.transform;

            // 0 means "scene root" -- also what is sent when the parent is untracked.
            ushort parentId = 0;
            if (t.parent != null && !session.TryGetIdForTransform(t.parent, out parentId))
            {
                Audit(AuditCategory.Parent, AuditSeverity.Warning, "parent:untracked",
                    $"'{clone.name}' was spawned under an object that is not tracked, so the replay places it at the scene root.",
                    clone, rootId);
            }

            TransformEncodeResult encoded = streamer.EnqueueInstantiateObject(rootId, template.RootId, parentId, t.localPosition, t.localRotation, t.localScale);
            session.OnSpawnEncoded(rootId, encoded);
            if (!clone.activeSelf)
            {
                streamer.EnqueueHideObject(rootId, stampTime: false);
                session.NoteVisibility(rootId);
            }
            session.DescribeSpawnParts(streamer, rootId);
        }

        private static bool MatchesTemplate(Transform root, PrefabTemplate template)
        {
            var walk = new List<SceneWalk.Node>();
            SceneWalk.CollectSubtree(root, walk, IsOtherSpawn);
            return template.Matches(walk);
        }

        // The transforms of a subtree in walk order, minus other spawns (see IsOtherSpawn).
        private static void CollectTransforms(Transform root, List<Transform> into)
        {
            if (SceneWalk.IsSkipped(root)) return;
            into.Add(root);
            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                if (IsOtherSpawn(child)) continue;
                CollectTransforms(child, into);
            }
        }

        // ---- Destroying -----------------------------------------------------------------------

        private static readonly List<ushort> DeleteFrontier = new();
        private static readonly List<ushort> DeleteSubtree = new();

        /// <summary>
        /// Before Destroy(go) / DestroyImmediate(go): emits now and unregisters the whole subtree.
        ///
        /// Destroying a GameObject destroys its whole subtree, so every tracked descendant goes
        /// with it. Only the tracked frontier -- the topmost tracked nodes in the destroyed
        /// subtree -- is put on the wire: a receiver knows the hierarchy, so it cascades the rest
        /// itself (Spec.md Section 10.1). Descendants are still unregistered locally, because
        /// leaving them in the capture set would have the next tick sampling destroyed transforms.
        /// Anything done to the object afterwards (until Unity really destroys it) finds it
        /// unregistered and emits nothing.
        /// </summary>
        internal static void Destroying(GameObject go)
        {
            MoodyBluesSessionManager session = Session;
            if (session == null || go == null) return;
            Hook(AuditHook.Destroying, go);

            try
            {
                DeleteFrontier.Clear();
                DeleteSubtree.Clear();
                CollectTracked(session, go.transform, false);
                if (DeleteSubtree.Count == 0) return;

                MoodyBluesStreamer streamer = session.Streamer;
                if (streamer != null)
                {
                    foreach (ushort id in DeleteFrontier) session.EmitDelete(id);
                }

                foreach (ushort id in DeleteSubtree) session.UnregisterObject(id);
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBlues: recording a destroy failed - {ex}");
            }
        }

        /// <summary>
        /// Destroy(go, t) with t above zero: nothing now. The capture tick's sweep emits the delete
        /// once Unity has destroyed it, and does not count it as an unhooked destroy.
        /// </summary>
        internal static void DestroyScheduled(GameObject go)
        {
            MoodyBluesSessionManager session = Session;
            if (session == null || go == null) return;
            Hook(AuditHook.DestroyScheduled, go);
            session.ExpectDestroy(go);
        }

        // Traversal follows the transform hierarchy rather than what is tracked, because an
        // untracked parent can own tracked children (for example a clone whose structure did not
        // match its template, so only its root is tracked).
        private static void CollectTracked(MoodyBluesSessionManager session, Transform t, bool hasTrackedAncestor)
        {
            bool tracked = session.TryGetIdForTransform(t, out ushort id);
            if (tracked)
            {
                DeleteSubtree.Add(id);
                if (!hasTrackedAncestor) DeleteFrontier.Add(id);
            }

            for (int i = 0; i < t.childCount; i++)
            {
                CollectTracked(session, t.GetChild(i), hasTrackedAncestor || tracked);
            }
        }

        // ---- Active state and parent ----------------------------------------------------------

        /// <summary>After activeSelf really changed.</summary>
        internal static void ActiveChanged(GameObject go)
        {
            MoodyBluesSessionManager session = Session;
            if (session == null || go == null) return;
            Hook(AuditHook.ActiveChanged, go);
            if (!session.TryGetIdForTransform(go.transform, out ushort id)) return;

            MoodyBluesStreamer streamer = session.Streamer;
            if (streamer == null) return; // not recording; the next snapshot carries the new state

            session.NoteVisibility(id);
            if (go.activeSelf)
            {
                streamer.EnqueueShowObject(id);

                // Hidden objects are never polled, so LastSent* is stale by definition here --
                // resync immediately rather than lagging to the next capture tick.
                session.ResyncTransformIfChanged(id);
            }
            else
            {
                streamer.EnqueueHideObject(id);
            }
        }

        /// <summary>
        /// After the parent really changed. The emitted event carries the resulting local
        /// transform, read now: Unity's SetParent recomputes it to keep the world placement.
        /// </summary>
        internal static void ParentChanged(Transform t)
        {
            MoodyBluesSessionManager session = Session;
            if (session == null || t == null) return;
            Hook(AuditHook.ParentChanged, t);
            if (!session.TryGetIdForTransform(t, out ushort id)) return;

            ushort parentId = 0;
            if (t.parent != null && !session.TryGetIdForTransform(t.parent, out parentId))
            {
                Audit(AuditCategory.Parent, AuditSeverity.Warning, "parent:untracked",
                    $"'{t.name}' was reparented under an object that is not tracked, so the replay places it at the scene root.",
                    t, id);
            }

            session.EmitReparent(id, parentId); // nothing when not recording; the next snapshot carries the new parent
        }

        // ---- Unsupported ----------------------------------------------------------------------

        /// <summary>An object created in a way the recorder cannot describe (new GameObject, CreatePrimitive...).</summary>
        internal static void CreatedUnsupported(GameObject go, string how)
        {
            if (Session == null) return;
            Audit(AuditCategory.Created, AuditSeverity.Warning, $"created:{how}",
                $"'{(go != null ? go.name : "?")}' was created with {how}, which the recorder cannot describe, so it is not recorded.",
                go);
        }

        // Tells the editor's runtime profiler which changes came through the hooks.
        [Conditional("UNITY_EDITOR")]
        private static void Hook(AuditHook hook, UnityEngine.Object target)
        {
#if UNITY_EDITOR
            MoodyBluesAudit.NotifyHook(hook, target);
#endif
        }

        [Conditional("UNITY_EDITOR")]
        private static void Audit(AuditCategory category, AuditSeverity severity, string key, string message,
            UnityEngine.Object target = null, ushort objectId = 0)
        {
#if UNITY_EDITOR
            MoodyBluesAudit.Report(category, severity, key, message, target, objectId);
#endif
        }
    }
}
