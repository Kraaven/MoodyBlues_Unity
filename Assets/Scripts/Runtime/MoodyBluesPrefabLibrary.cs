using System.Collections.Generic;
using UnityEngine;

namespace MoodyBlues
{
    /// <summary>
    /// The prefabs a scene can spawn while recording (Spec.md Section 6.6). One asset per scene,
    /// referenced by that scene's MoodyBluesRuntimeManager.
    ///
    /// Two lists feed it: <see cref="Collected"/> is filled by tooling and is read-only to
    /// designers; <see cref="AlwaysInclude"/> is for prefabs that nothing references directly
    /// (loaded by name or from a bundle). <see cref="Prefabs"/> is their union.
    ///
    /// The library is part of the scene's identity: every prefab in it gets ObjectIDs (as
    /// templates under RuntimeManager/PrefabInstanceLibrary), so adding or removing one renumbers
    /// the objects after it, like any other scene edit.
    /// </summary>
    public sealed class MoodyBluesPrefabLibrary : ScriptableObject
    {
        [SerializeField]
        [Tooltip("Prefabs found by the collector. Managed by MoodyBlues; edit 'Always Include' instead.")]
        private List<GameObject> collected = new();

        [SerializeField]
        [Tooltip("Prefabs to keep in the library even if nothing references them directly.")]
        private List<GameObject> alwaysInclude = new();

        private List<GameObject> _combined;

        /// <summary>What the collector found. Read-only.</summary>
        public IReadOnlyList<GameObject> Collected => collected;

        /// <summary>The prefabs added by hand.</summary>
        public IReadOnlyList<GameObject> AlwaysInclude => alwaysInclude;

        /// <summary>
        /// Collected, then always-included, without nulls or repeats. The order is the serialized
        /// order, so it is the same in the Editor and in a Player: template ObjectIDs depend on it.
        /// </summary>
        public IReadOnlyList<GameObject> Prefabs
        {
            get
            {
                if (_combined != null) return _combined;

                _combined = new List<GameObject>(collected.Count + alwaysInclude.Count);
                var seen = new HashSet<GameObject>();
                AddDistinct(collected, seen);
                AddDistinct(alwaysInclude, seen);
                return _combined;
            }
        }

        private void AddDistinct(List<GameObject> source, HashSet<GameObject> seen)
        {
            foreach (GameObject prefab in source)
            {
                if (prefab != null && seen.Add(prefab)) _combined.Add(prefab);
            }
        }

        private void OnEnable() => _combined = null;

        // Also runs after an Inspector edit, so the cached view never goes stale.
        private void OnValidate() => _combined = null;

#if UNITY_EDITOR
        /// <summary>Replaces the collected list. For the collector; not a designer-facing edit.</summary>
        internal void SetCollected(IEnumerable<GameObject> prefabs)
        {
            collected = new List<GameObject>(prefabs);
            _combined = null;
        }

        internal void SetAlwaysInclude(IEnumerable<GameObject> prefabs)
        {
            alwaysInclude = new List<GameObject>(prefabs);
            _combined = null;
        }
#endif
    }
}
