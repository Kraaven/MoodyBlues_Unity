using System.Collections.Generic;
using UnityEngine;

namespace MoodyBlues
{
    /// <summary>
    /// Holds the scene's prefab library (the prefabs the scene may spawn while recording) and
    /// offers Inspector-friendly methods for showing, hiding, deleting and spawning objects from
    /// UnityEvents. Ordinary code does not need it: plain Instantiate, Destroy, SetActive and
    /// SetParent are recorded automatically. See Spec.md Sections 5 and 6.2.
    ///
    /// The prefab library is never instantiated at runtime. At the start of the scene
    /// MoodyBluesSessionManager reserves ObjectIDs for the prefabs' templates and reads their
    /// structure straight from the prefab assets, as if they sat under
    /// RuntimeManager/PrefabInstanceLibrary (see SceneWalk). The Editor's scene export builds
    /// those templates for real, because the GLB needs them.
    /// </summary>
    [DefaultExecutionOrder(-1000)]
    public class MoodyBluesRuntimeManager : MonoBehaviour
    {
        public static MoodyBluesRuntimeManager Instance { get; private set; }

        public const string LibraryRootName = SceneWalk.LibraryRootName;

        [SerializeField]
        [Tooltip("The prefabs this scene can spawn while recording. One library asset per scene.")]
        private MoodyBluesPrefabLibrary library;

        // Name -> prefab. Exists so callers can spawn by name instead of by list position.
        private readonly Dictionary<string, GameObject> _prefabByName = new();

        /// <summary>The scene's prefab library; may be null.</summary>
        public MoodyBluesPrefabLibrary Library => library;

        /// <summary>The library's prefabs (empty if there is no library), in template order.</summary>
        public IReadOnlyList<GameObject> Prefabs =>
            library != null ? library.Prefabs : System.Array.Empty<GameObject>();

        private void Awake()
        {
            Instance = this;

            foreach (GameObject prefab in Prefabs)
            {
                if (!_prefabByName.TryAdd(prefab.name, prefab))
                {
                    Debug.LogWarning(
                        $"MoodyBluesRuntimeManager: two library prefabs are both named '{prefab.name}', so " +
                        "SpawnByName can only reach the first. Rename one.");
                }
            }
        }

        /// <summary>
        /// Creates the inactive <c>PrefabInstanceLibrary</c> under <paramref name="owner"/>: the
        /// built-in empty template first (<see cref="SceneWalk.EmptyTemplateName"/>), then one real
        /// template per prefab. Only the Editor's scene export calls this (the GLB needs real
        /// objects); the running game walks the prefab assets instead, and the two forms have
        /// identical IDs, paths and poses (see SceneWalk).
        /// </summary>
        public static GameObject BuildTemplateLibrary(Transform owner, IReadOnlyList<GameObject> prefabs)
        {
            var libraryRoot = new GameObject(LibraryRootName);
            libraryRoot.transform.SetParent(owner, worldPositionStays: false);
            libraryRoot.SetActive(false);

            var empty = new GameObject(SceneWalk.EmptyTemplateName);
            empty.transform.SetParent(libraryRoot.transform, worldPositionStays: false);

            foreach (GameObject prefab in prefabs)
            {
                if (prefab == null) continue;
                GameObject template = Instantiate(prefab, libraryRoot.transform);
                template.name = prefab.name;
            }

            return libraryRoot;
        }

        // ---- UnityEvent-friendly API ----------------------------------------------------------
        // One-argument instance methods, so an Inspector event can call them. Each does the real
        // Unity call and reports it, exactly as the automatic hooks do.

        /// <summary>Activates the object.</summary>
        public void Show(GameObject go) => SetActive(go, true);

        /// <summary>Deactivates the object.</summary>
        public void Hide(GameObject go) => SetActive(go, false);

        /// <summary>Destroys the object and everything under it.</summary>
        public void Delete(GameObject go)
        {
            if (go == null) return;
            ObjectEvents.Destroying(go);
            Destroy(go);
        }

        /// <summary>Spawns a library prefab where the prefab itself sits.</summary>
        public void Spawn(GameObject prefab)
        {
            if (prefab == null) return;
            SpawnRecorded(prefab, prefab.transform.position, prefab.transform.rotation, null);
        }

        /// <summary>
        /// Spawns a library prefab by name and returns the instance, or null if no library prefab has
        /// that name. Preferred over a list index: positions shift whenever the library changes.
        /// </summary>
        public GameObject SpawnByName(string prefabName, Vector3 position, Quaternion rotation, Transform parent = null)
        {
            if (!_prefabByName.TryGetValue(prefabName, out GameObject prefab))
            {
                Debug.LogError($"MoodyBluesRuntimeManager.SpawnByName: no library prefab is named '{prefabName}'.");
                return null;
            }

            return SpawnRecorded(prefab, position, rotation, parent);
        }

        private static void SetActive(GameObject go, bool active)
        {
            if (go == null) return;

            bool was = go.activeSelf;
            go.SetActive(active);
            if (go.activeSelf != was) ObjectEvents.ActiveChanged(go);
        }

        // The real call, wrapped.
        private static GameObject SpawnRecorded(GameObject prefab, Vector3 position, Quaternion rotation, Transform parent)
        {
            GameObject clone = null;
            ObjectEvents.BeginSpawn();
            try
            {
                clone = Object.Instantiate(prefab, position, rotation, parent);
            }
            finally
            {
                ObjectEvents.EndSpawn(prefab, clone);
            }

            return clone;
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
        }
    }
}
