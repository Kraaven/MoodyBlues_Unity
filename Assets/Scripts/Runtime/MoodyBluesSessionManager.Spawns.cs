using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;

namespace MoodyBlues
{
    /// <summary>
    /// The prefab templates of the scene and the bookkeeping of runtime spawns (Spec.md Sections
    /// 6.2 and 6.6). Templates are virtual: the scene walk reserves their ObjectIDs and reads their
    /// structure from the prefab assets, so the running game never instantiates them. ObjectEvents
    /// registers spawns through this.
    /// </summary>
    public partial class MoodyBluesSessionManager
    {
        // Library prefab asset -> its template.
        private readonly Dictionary<GameObject, PrefabTemplate> _templatesByPrefab = new();

        // Spawned root ObjectID -> the template it was cloned from. The start-of-recording snapshot
        // needs it to re-describe spawns that happened while nothing was recording.
        private readonly Dictionary<ushort, PrefabTemplate> _spawnTemplates = new();

        // Spawned root ObjectID -> number of registered descendants (root + 1 ...). Only for spawns
        // whose whole subtree was registered.
        private readonly Dictionary<ushort, int> _spawnDescendants = new();
        private readonly HashSet<ushort> _spawnParts = new();

        private void BuildTemplates(List<SceneWalk.Node> walk, IReadOnlyList<GameObject> prefabs)
        {
            _templatesByPrefab.Clear();
            if (prefabs == null) return;

            int i = 0;
            while (i < walk.Count)
            {
                int template = walk[i].Template;
                if (template < 0)
                {
                    i++;
                    continue;
                }

                // A template's nodes are contiguous, root first.
                int start = i;
                while (i < walk.Count && walk[i].Template == template) i++;

                var nodes = new SceneWalk.Node[i - start];
                for (int n = 0; n < nodes.Length; n++)
                {
                    nodes[n] = walk[start + n];
                    nodes[n].Parent = n == 0 ? -1 : nodes[n].Parent - start;
                }

                GameObject prefab = prefabs[template];
                _templatesByPrefab[prefab] = new PrefabTemplate(prefab, (ushort)(start + 1), nodes);
            }
        }

        /// <summary>The template of a library prefab asset.</summary>
        internal bool TryGetTemplate(GameObject prefab, out PrefabTemplate template)
        {
            template = null;
            return prefab != null && _templatesByPrefab.TryGetValue(prefab, out template);
        }

        /// <summary>The template a live spawn root was cloned from. False for anything else.</summary>
        internal bool TryGetSpawnTemplate(Transform root, out PrefabTemplate template)
        {
            template = null;
            return root != null &&
                   _idByTransform.TryGetValue(root, out ushort id) &&
                   _spawnTemplates.TryGetValue(id, out template);
        }

        /// <summary>True if <paramref name="t"/> is the root of a registered spawn.</summary>
        internal bool IsSpawnRoot(Transform t) =>
            _idByTransform.TryGetValue(t, out ushort id) && _spawnTemplates.ContainsKey(id);

        /// <summary>Remembers a registered spawn. <paramref name="registered"/> counts the root and its registered descendants.</summary>
        internal void RecordSpawn(ushort rootId, PrefabTemplate template, int registered)
        {
            _spawnTemplates[rootId] = template;
            if (registered <= 1) return;

            _spawnDescendants[rootId] = registered - 1;
            for (int i = 1; i < registered; i++) _spawnParts.Add((ushort)(rootId + i));
        }

        private void ForgetSpawn(ushort id)
        {
            _spawnTemplates.Remove(id);
            _spawnDescendants.Remove(id);
            _spawnParts.Remove(id);
        }

        private void ClearSpawnRegistry()
        {
            _templatesByPrefab.Clear();
            _spawnTemplates.Clear();
            _spawnDescendants.Clear();
            _spawnParts.Clear();
        }

        /// <summary>The template ObjectID a spawned object was cloned from. False for scene objects.</summary>
        internal bool TryGetSpawnTemplateId(ushort spawnedObjectId, out ushort templateObjectId)
        {
            if (_spawnTemplates.TryGetValue(spawnedObjectId, out PrefabTemplate template))
            {
                templateObjectId = template.RootId;
                return true;
            }

            templateObjectId = 0;
            return false;
        }

        /// <summary>A spawned root's template subtree (root first; child k has ObjectID root + k).</summary>
        internal bool TryGetSpawnSubtree(ushort rootId, out SceneWalk.Node[] nodes)
        {
            nodes = null;
            if (!_spawnDescendants.TryGetValue(rootId, out int descendants)) return false;
            if (!_spawnTemplates.TryGetValue(rootId, out PrefabTemplate template)) return false;
            nodes = template.Nodes;
            return nodes.Length == descendants + 1;
        }

        /// <summary>True for the children of spawned objects; they are introduced by their root's InstantiateObject.</summary>
        internal bool IsSpawnPart(ushort id) => _spawnParts.Contains(id);

        /// <summary>
        /// Right after a spawn's InstantiateObject (sharing its TimeStamp): the receiver assumes each
        /// clone child starts exactly like its template node. For any child that does not (a script
        /// moved or toggled it while the clone was created), sends its real pose and visibility.
        /// Used by the live spawn and by the start-of-recording snapshot.
        /// </summary>
        internal void DescribeSpawnParts(MoodyBluesStreamer streamer, ushort rootId)
        {
            if (!TryGetSpawnSubtree(rootId, out SceneWalk.Node[] nodes)) return;

            for (int i = 1; i < nodes.Length; i++)
            {
                var id = (ushort)(rootId + i);
                SceneWalk.Node node = nodes[i];
                SendSpawnPoseIfDifferent(streamer, id, node.Position, node.Rotation, node.Scale);

                if (TryGetTransform(id, out Transform t) && t.gameObject.activeSelf != node.ActiveSelf)
                {
                    if (t.gameObject.activeSelf) streamer.EnqueueShowObject(id, stampTime: false);
                    else streamer.EnqueueHideObject(id, stampTime: false);
                    _sessionVisibility.Add(id);
                }
            }
        }

        // ---- Audit ----------------------------------------------------------------------------

        [Conditional("UNITY_EDITOR")]
        private static void Audit(AuditCategory category, AuditSeverity severity, string key, string message,
            UnityEngine.Object target = null, ushort objectId = 0)
        {
#if UNITY_EDITOR
            MoodyBluesAudit.Report(category, severity, key, message, target, objectId);
#endif
        }

#if UNITY_EDITOR
        // IDs whose destruction was announced (Destroy(go, delay)): the sweep finding them dead is expected.
        private readonly HashSet<ushort> _expectedDeaths = new();
#endif

        /// <summary>Notes that a delayed Destroy was requested for the tracked objects under <paramref name="go"/>.</summary>
        [Conditional("UNITY_EDITOR")]
        internal void ExpectDestroy(GameObject go)
        {
#if UNITY_EDITOR
            foreach (Transform t in go.GetComponentsInChildren<Transform>(true))
            {
                if (_idByTransform.TryGetValue(t, out ushort id)) _expectedDeaths.Add(id);
            }
#endif
        }

        [Conditional("UNITY_EDITOR")]
        private void AuditDestroyedWithoutHook(ushort id, Transform t)
        {
#if UNITY_EDITOR
            if (_expectedDeaths.Remove(id))
            {
                Audit(AuditCategory.Destroyed, AuditSeverity.Info, "destroyed:scheduled",
                    "A delayed Destroy ran; DeleteObject was emitted.", objectId: id);
                return;
            }

            Audit(AuditCategory.Destroyed, AuditSeverity.Warning, "destroyed:unhooked",
                "A tracked object was destroyed without the recorder being told (an unhooked Destroy). DeleteObject was emitted when it was noticed, which can be a frame late.",
                t, id);
#endif
        }

#if UNITY_EDITOR
        // ---- Read access for the editor's runtime profiler -------------------------------------

        /// <summary>Allocation-free enumeration of every tracked (ObjectID, Transform), including objects registered this frame.</summary>
        internal Dictionary<ushort, Transform>.Enumerator EnumerateTracked() => _transformById.GetEnumerator();

        internal int TrackedCount => _transformById.Count;

        /// <summary>ObjectIDs handed out so far (virtual template IDs included); never reused.</summary>
        internal int IdsUsed => _nextObjectId - 1;

        /// <summary>Capture ticks run so far, whether or not anything was recording.</summary>
        internal int CaptureTickCount { get; private set; }

        /// <summary>The <see cref="CaptureTickCount"/> of the last tick that really sampled the transforms (only while a streamer is attached).</summary>
        internal int LastSampledTick { get; private set; }

        internal double LastCaptureTickMs { get; private set; }

        /// <summary>True for an object whose delayed Destroy was announced; its death is expected.</summary>
        internal bool IsExpectedDeath(ushort id) => _expectedDeaths.Contains(id);

        /// <summary>
        /// The pose the receiver currently holds for an object (its delta baseline), in local space.
        /// False if the object is not tracked.
        /// </summary>
        internal bool TryGetLastSent(ushort id, out TrackedState state)
        {
            if (_indexById.TryGetValue(id, out int index))
            {
                state = _states[index];
                return true;
            }

            for (int i = 0; i < _pendingRegistrations.Count; i++)
            {
                if (_pendingRegistrations[i].ObjectId != id) continue;
                state = _pendingRegistrations[i].Seed;
                return true;
            }

            state = default;
            return false;
        }
#endif
    }
}
