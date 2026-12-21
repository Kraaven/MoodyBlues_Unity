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
            DeferredReparents.Clear();
            Chain.Clear();
            _nextOrder = 0;
        }

        // ---- Spawning -------------------------------------------------------------------------

        private struct QueuedSpawn
        {
            public int Order;

            /// <summary>The prefab or live spawn that was cloned; null for an object made from nothing.</summary>
            public GameObject Original;
            public GameObject Clone;
            public Transform Root;

            /// <summary>"new GameObject" or "GameObject.CreatePrimitive" for an object made from nothing, else null.</summary>
            public string CreatedWith;

            /// <summary>Already registered (a spawn can be pulled forward when something is parented under it).</summary>
            public bool Done;
        }

        // A clone's Awake may spawn again, so spawns nest. Each Begin takes an order number; the
        // finished spawns are held until the outermost one ends and then registered by order, so an
        // outer clone gets its ObjectIDs before the clones its own Awake made.
        private static readonly Stack<int> OpenSpawns = new();
        private static readonly List<QueuedSpawn> QueuedSpawns = new();
        private static readonly HashSet<Transform> QueuedRoots = new();

        // Reparents reported while a spawn was open. The new parent may be a spawn that has not
        // ended yet (so it has no ObjectID), so they are judged once every spawn is registered.
        private static readonly List<Transform> DeferredReparents = new();

        // Scratch for TrackParent: the untracked ancestors of a parent, bottom first.
        private static readonly List<Transform> Chain = new();
        private static int _nextOrder;

        /// <summary>Before the real Instantiate (or constructor). Nests.</summary>
        internal static void BeginSpawn() => OpenSpawns.Push(_nextOrder++);

        /// <summary>After the real Instantiate; <paramref name="clone"/> is null if it threw or returned null.</summary>
        internal static void EndSpawn(GameObject original, GameObject clone)
        {
            int order = OpenSpawns.Count > 0 ? OpenSpawns.Pop() : _nextOrder++;
            Queue(order, original, clone, null);
        }

        /// <summary>
        /// After <c>new GameObject</c> or <c>GameObject.CreatePrimitive</c> (closing a
        /// <see cref="BeginSpawn"/>): the object is recorded as a spawn of the built-in empty
        /// template. <paramref name="created"/> is null if the constructor threw.
        /// </summary>
        internal static void EndCreate(GameObject created, string how)
        {
            int order = OpenSpawns.Count > 0 ? OpenSpawns.Pop() : _nextOrder++;
            Queue(order, null, created, how);
        }

        /// <summary>A finished asynchronous spawn: no Begin/End pair.</summary>
        internal static void Spawned(GameObject original, GameObject clone) => Queue(_nextOrder++, original, clone, null);

        private static void Queue(int order, GameObject original, GameObject clone, string createdWith)
        {
            if (clone != null && Session != null)
            {
                Transform root = clone.transform;
                QueuedSpawns.Add(new QueuedSpawn { Order = order, Original = original, Clone = clone, Root = root, CreatedWith = createdWith });
                QueuedRoots.Add(root);
            }

            if (OpenSpawns.Count == 0) FlushSpawns();
        }

        private static void FlushSpawns()
        {
            try
            {
                if (QueuedSpawns.Count > 0)
                {
                    QueuedSpawns.Sort((a, b) => a.Order.CompareTo(b.Order));
                    for (int i = 0; i < QueuedSpawns.Count; i++)
                    {
                        QueuedSpawn spawn = QueuedSpawns[i];
                        if (spawn.Done) continue;
                        spawn.Done = true;
                        QueuedSpawns[i] = spawn;
                        Process(spawn);
                    }
                }
            }
            finally
            {
                QueuedSpawns.Clear();
                QueuedRoots.Clear();
            }

            if (DeferredReparents.Count == 0) return;

            Transform[] reparented = DeferredReparents.ToArray();
            DeferredReparents.Clear();
            foreach (Transform t in reparented)
            {
                if (t != null) ReparentNow(t);
            }
        }

        private static void Process(QueuedSpawn spawn)
        {
            try
            {
                if (spawn.CreatedWith != null) RegisterCreated(spawn.Clone, spawn.CreatedWith);
                else RegisterSpawn(spawn.Original, spawn.Clone);
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBlues: recording a spawn failed - {ex}");
            }
            finally
            {
                QueuedRoots.Remove(spawn.Root);
            }
        }

        // A spawn that is still waiting is registered right now: something was put under it, and
        // its parent has to have an ObjectID first.
        private static void RegisterQueuedNow(Transform root)
        {
            for (int i = 0; i < QueuedSpawns.Count; i++)
            {
                QueuedSpawn spawn = QueuedSpawns[i];
                if (spawn.Done || spawn.Root != root) continue;
                spawn.Done = true;
                QueuedSpawns[i] = spawn;
                Process(spawn);
                return;
            }
        }

        // Subtrees that are not part of a clone's own structure: clones queued from its Awake, and
        // registered spawns parented under it later. The receiver builds those from their own
        // templates, so counting them would make a clone look different from its template.
        private static bool IsOtherSpawn(Transform t) =>
            QueuedRoots.Contains(t) || (Session != null && Session.IsSpawnRoot(t));

        /// <summary>
        /// Resolves <paramref name="parent"/> to an ObjectID, registering it (and every untracked
        /// ancestor above it, topmost first) as spawns of the empty template with their real pose,
        /// parent and active state when it has none. That makes "a tracked object under an
        /// untracked parent" impossible: parents of objects the hooks never saw (code in an
        /// unhooked assembly, an unrecorded prefab clone, a clone whose structure changed) are
        /// invented here. A parent that is a queued spawn is registered properly first.
        ///
        /// Returns false, with <paramref name="parentId"/> 0, only when it cannot be done: no empty
        /// template (the scene has no library host), an ancestor the walk skips (EditorOnly, the
        /// scene-identity holder), or the ID space is exhausted. The caller then falls back to
        /// sending the object at the scene root in world space. A null parent is the scene root and
        /// succeeds with 0. With <paramref name="emit"/> the invented parents are also announced to a
        /// recording in progress; the snapshot passes false because it writes every spawn itself.
        /// </summary>
        internal static bool TrackParent(MoodyBluesSessionManager session, Transform parent, bool emit, out ushort parentId)
        {
            parentId = 0;
            if (parent == null) return true;
            if (session.TryGetIdForTransform(parent, out parentId)) return true;
            if (session.EmptyTemplate == null) return false;

            if (QueuedRoots.Count > 0)
            {
                for (Transform a = parent; a != null; a = a.parent)
                {
                    if (!QueuedRoots.Contains(a)) continue;
                    RegisterQueuedNow(a);
                    break;
                }

                if (session.TryGetIdForTransform(parent, out parentId)) return true;
            }

            Chain.Clear();
            ushort anchor = 0;
            for (Transform a = parent; a != null; a = a.parent)
            {
                if (session.TryGetIdForTransform(a, out anchor)) break;
                if (SceneWalk.IsSkipped(a))
                {
                    Chain.Clear();
                    return false;
                }
                Chain.Add(a);
            }

            ushort above = anchor;
            for (int i = Chain.Count - 1; i >= 0; i--)
            {
                Transform a = Chain[i];
                ushort id = SpawnEmpty(session, a, above, emit);
                if (id == 0)
                {
                    Chain.Clear();
                    return false;
                }

                Audit(AuditCategory.Parent, AuditSeverity.Info, "parent:inferred",
                    $"'{a.name}' was not created through the hooks, so it was registered as an empty object (ObjectID {id}) when something tracked was put under it. " +
                    "Its own components and renderers are not recorded.",
                    a.gameObject, id);
                above = id;
            }

            Chain.Clear();
            parentId = above;
            return true;
        }

        /// <summary>
        /// Registers <paramref name="t"/> as a spawn of the empty template under
        /// <paramref name="parentId"/> and, if a recording is running and <paramref name="emit"/>,
        /// announces it with its real pose. Under no tracked parent (0) while it has a real parent
        /// (the fallback of <see cref="TrackParent"/>) the pose is sent in world space. Returns the
        /// new ObjectID, or 0 if the IDs are exhausted.
        /// </summary>
        private static ushort SpawnEmpty(MoodyBluesSessionManager session, Transform t, ushort parentId, bool emit)
        {
            ushort id = session.RegisterEmptySpawn(t);
            if (id == 0) return 0;

            MoodyBluesStreamer streamer = session.Streamer;
            if (streamer == null || !emit) return id;

            ushort templateId = session.EmptyTemplate.RootId;
            bool world = parentId == 0 && t.parent != null;
            TransformEncodeResult encoded = world
                ? streamer.EnqueueInstantiateObject(id, templateId, 0, t.position, t.rotation, t.lossyScale)
                : streamer.EnqueueInstantiateObject(id, templateId, parentId, t.localPosition, t.localRotation, t.localScale);
            session.OnSpawnEncoded(id, encoded, world);

            if (!t.gameObject.activeSelf)
            {
                streamer.EnqueueHideObject(id, stampTime: false);
                session.NoteVisibility(id);
            }

            return id;
        }

        // new GameObject / CreatePrimitive: one spawn of the empty template.
        private static void RegisterCreated(GameObject created, string how)
        {
            MoodyBluesSessionManager session = Session;
            if (session == null || created == null) return;

            if (session.EmptyTemplate == null)
            {
                CreatedUnsupported(created, how);
                return;
            }

            Transform t = created.transform;
            bool parented = TrackParent(session, t.parent, true, out ushort parentId);
            if (SpawnEmpty(session, t, parentId, true) == 0) return;

            Hook(AuditHook.Spawned, created);
            if (!parented) AuditUntrackedParent(created, 0);

            if (how == PrimitiveCreation)
            {
                Audit(AuditCategory.Created, AuditSeverity.Info, "created:primitive",
                    $"'{created.name}' was made with GameObject.CreatePrimitive. It is recorded and moves in the replay, but only as an empty object: its mesh is not part of the scene export, so it is invisible there.",
                    created);
            }
        }

        internal const string NewGameObjectCreation = "new GameObject";
        internal const string PrimitiveCreation = "GameObject.CreatePrimitive";

        private static void AuditUntrackedParent(GameObject go, ushort id)
        {
            Audit(AuditCategory.Parent, AuditSeverity.Warning, "parent:untracked",
                $"'{go.name}' sits under an object the recorder cannot track (EditorOnly, or the ObjectID space is exhausted), so the replay places it at the scene root in world space and it will not follow that parent.",
                go, id);
        }

        // A clone of an object that is itself an empty spawn: the clone and every descendant become
        // empty spawns, each with its real parent, since the empty template has no children to map.
        private static void RegisterEmptyClone(MoodyBluesSessionManager session, GameObject clone)
        {
            var nodes = new List<Transform>();
            CollectTransforms(clone.transform, nodes);
            if (nodes.Count == 0) return;

            bool parented = TrackParent(session, nodes[0].parent, true, out ushort parentId);
            ushort rootId = SpawnEmpty(session, nodes[0], parentId, true);
            if (rootId == 0) return;

            Hook(AuditHook.Spawned, clone);
            if (!parented) AuditUntrackedParent(clone, rootId);

            for (int i = 1; i < nodes.Count; i++)
            {
                session.TryGetIdForTransform(nodes[i].parent, out ushort above);
                if (SpawnEmpty(session, nodes[i], above, true) == 0) return;
            }
        }

        private static void RegisterSpawn(GameObject original, GameObject clone)
        {
            MoodyBluesSessionManager session = Session;
            if (session == null || original == null || clone == null) return;

            PrefabTemplate template = null;
            if (!session.TryGetTemplate(original, out template))
            {
                // A copy of a live spawn is fine while that spawn still has its template's shape.
                // An empty spawn has no shape to keep: its copy is always an empty spawn too.
                if (!(session.TryGetSpawnTemplate(original.transform, out template) && (template.IsEmpty || MatchesTemplate(original.transform, template))))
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

            if (template.IsEmpty)
            {
                RegisterEmptyClone(session, clone);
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

            // The parent first, so an invented parent's spawn precedes the clone's on the wire.
            bool parented = TrackParent(session, clone.transform.parent, true, out ushort parentId);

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
            if (!parented) AuditUntrackedParent(clone, rootId);

            // Not recording: the spawn proceeds locally and is described by the next recording's
            // start-of-recording snapshot instead, which is why it is remembered above.
            MoodyBluesStreamer streamer = session.Streamer;
            if (streamer == null) return;

            Transform t = clone.transform;

            // Under a parent that could not be tracked (see TrackParent) the spawn is at the scene
            // root on the receiver, so its pose has to be the world pose.
            bool world = parentId == 0 && t.parent != null;
            TransformEncodeResult encoded = world
                ? streamer.EnqueueInstantiateObject(rootId, template.RootId, 0, t.position, t.rotation, t.lossyScale)
                : streamer.EnqueueInstantiateObject(rootId, template.RootId, parentId, t.localPosition, t.localRotation, t.localScale);
            session.OnSpawnEncoded(rootId, encoded, world);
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
        /// While a spawn is open the new parent may be a clone that has no ObjectID yet, so the
        /// reparent is judged once the spawns are registered.
        /// </summary>
        internal static void ParentChanged(Transform t)
        {
            MoodyBluesSessionManager session = Session;
            if (session == null || t == null) return;
            Hook(AuditHook.ParentChanged, t);
            if (!session.TryGetIdForTransform(t, out _)) return;

            if (OpenSpawns.Count > 0)
            {
                if (!DeferredReparents.Contains(t)) DeferredReparents.Add(t);
                return;
            }

            ReparentNow(t);
        }

        private static void ReparentNow(Transform t)
        {
            MoodyBluesSessionManager session = Session;
            if (session == null || !session.TryGetIdForTransform(t, out ushort id)) return;

            try
            {
                if (!TrackParent(session, t.parent, true, out ushort parentId)) AuditUntrackedParent(t.gameObject, id);
                session.EmitReparent(id, parentId); // nothing when not recording; the next snapshot carries the new parent
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBlues: recording a reparent failed - {ex}");
            }
        }

        // ---- Unsupported ----------------------------------------------------------------------

        /// <summary>An object created in a way the recorder cannot describe (InstantiateGameObjects, or any creation in a scene with no empty template).</summary>
        internal static void CreatedUnsupported(GameObject go, string how)
        {
            if (Session == null) return;
            Audit(AuditCategory.Created, AuditSeverity.Warning, $"created:{how}",
                $"'{(go != null ? go.name : "?")}' was created with {how}, which this scene cannot record, so it is not recorded. (Objects made from nothing need a MoodyBluesRuntimeManager in the scene, which holds the empty template they are spawned from; InstantiateGameObjects is never recorded.)",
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
