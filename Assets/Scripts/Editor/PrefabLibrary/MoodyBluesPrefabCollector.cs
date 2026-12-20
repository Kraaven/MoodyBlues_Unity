using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MoodyBlues.EditorTools
{
    /// <summary>
    /// Finds the prefabs a scene can SPAWN (Spec.md Section 6.6): prefab assets that some component
    /// in the scene refers to through a serialized field (GameObject or Component typed, in arrays,
    /// nested serializable classes, [SerializeReference] objects and UnityEvent arguments). It
    /// follows those references into the found prefabs' own components and into referenced
    /// ScriptableObjects, so a spawner that picks from a ScriptableObject list is found too.
    ///
    /// What counts:
    /// - a reference to a prefab (or to any Component or child inside one) yields that prefab's
    ///   ROOT: instantiating a child is not a library prefab;
    /// - a referenced model asset's root (.fbx and the like) is spawnable, so it is included.
    ///
    /// What does not:
    /// - a prefab only placed in the scene and never referenced: Unity's own bookkeeping
    ///   (m_CorrespondingSourceObject, m_PrefabInstance, m_PrefabAsset) is not followed;
    /// - prefab assets in an Editor folder, or whose root is tagged EditorOnly (a Player lacks
    ///   them), and anything referenced only from an EditorOnly object in the scene;
    /// - the prefab library assets themselves (the list would feed itself and never shrink) and
    ///   MoodyBlues' own config assets.
    ///
    /// The result is ordered by asset GUID (ordinal), so the same project always gives the same
    /// list, which matters because the list order sets the templates' ObjectIDs.
    /// </summary>
    public static class MoodyBluesPrefabCollector
    {
        // Unity's prefab-instance bookkeeping; every placed prefab instance carries these.
        private static readonly HashSet<string> Bookkeeping = new()
        {
            "m_CorrespondingSourceObject",
            "m_PrefabInstance",
            "m_PrefabAsset",
        };

        /// <summary>Prefab roots the open scene can spawn, ordered by GUID. Reads the scene, never changes it.</summary>
        public static List<GameObject> Collect(Scene scene) => Collect(scene, null);

        /// <summary>As above, leaving out <paramref name="exclude"/> (the library's Always Include list).</summary>
        public static List<GameObject> Collect(Scene scene, IEnumerable<GameObject> exclude)
        {
            var run = new Run();
            foreach (GameObject root in scene.GetRootGameObjects()) run.VisitSceneObject(root.transform);
            run.Drain();

            if (exclude != null)
            {
                foreach (GameObject skip in exclude)
                {
                    if (skip != null) run.Found.Remove(AssetGuid(skip));
                }
            }

            var guids = new List<string>(run.Found.Keys);
            guids.Sort(StringComparer.Ordinal);

            var result = new List<GameObject>(guids.Count);
            foreach (string guid in guids) result.Add(run.Found[guid]);
            return result;
        }

        public static string AssetGuid(GameObject go)
        {
            GameObject root = go.transform.root.gameObject;
            return AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(root));
        }

        private static bool IsExcludedAssetObject(Object o)
        {
            return o is MoodyBluesPrefabLibrary or MoodyBluesClientConfig or MoodyBluesProjectSettings;
        }

        private sealed class Run
        {
            public readonly Dictionary<string, GameObject> Found = new();

            private readonly HashSet<Object> _seen = new();
            private readonly Stack<Object> _pending = new();

            public void VisitSceneObject(Transform t)
            {
                if (t.CompareTag(SceneWalk.EditorOnlyTag)) return;

                foreach (Component component in t.GetComponents<Component>())
                {
                    if (component != null && component is not Transform) _pending.Push(component);
                }

                for (int i = 0; i < t.childCount; i++) VisitSceneObject(t.GetChild(i));
            }

            public void Drain()
            {
                while (_pending.Count > 0) Scan(_pending.Pop());
            }

            private void Scan(Object target)
            {
                using var serialized = new SerializedObject(target);
                SerializedProperty it = serialized.GetIterator();

                bool enter = true;
                while (it.Next(enter))
                {
                    enter = true;

                    if (Bookkeeping.Contains(it.name))
                    {
                        enter = false;
                        continue;
                    }

                    switch (it.propertyType)
                    {
                        case SerializedPropertyType.ObjectReference:
                            Follow(it.objectReferenceValue);
                            enter = false;
                            break;

                        case SerializedPropertyType.Generic:
                            // Big numeric arrays (curves, baked data) cannot hold references: skip them.
                            if (it.isArray && it.arraySize > 0 && !CanHoldReferences(it.GetArrayElementAtIndex(0))) enter = false;
                            break;

                        case SerializedPropertyType.ManagedReference:
                            break;

                        default:
                            enter = false; // a leaf (number, vector, string, ...)
                            break;
                    }
                }
            }

            private static bool CanHoldReferences(SerializedProperty element)
            {
                return element.propertyType is SerializedPropertyType.Generic
                    or SerializedPropertyType.ObjectReference
                    or SerializedPropertyType.ManagedReference;
            }

            private void Follow(Object reference)
            {
                if (reference == null || !EditorUtility.IsPersistent(reference)) return;

                switch (reference)
                {
                    case GameObject go:
                        AddPrefab(go);
                        break;
                    case Component component:
                        AddPrefab(component.gameObject);
                        break;
                    case ScriptableObject asset:
                        if (!IsExcludedAssetObject(asset) && _seen.Add(asset)) _pending.Push(asset);
                        break;
                }
            }

            private void AddPrefab(GameObject referenced)
            {
                GameObject root = referenced.transform.root.gameObject;
                if (!_seen.Add(root)) return;

                string path = AssetDatabase.GetAssetPath(root);
                if (string.IsNullOrEmpty(path)) return;
                if (!PrefabUtility.IsPartOfAnyPrefab(root) && !PrefabUtility.IsPartOfModelPrefab(root)) return;
                if (IsInEditorFolder(path) || root.CompareTag(SceneWalk.EditorOnlyTag)) return;

                string guid = AssetDatabase.AssetPathToGUID(path);
                if (string.IsNullOrEmpty(guid)) return;

                Found[guid] = root;

                // What a spawned prefab refers to can be spawned too.
                foreach (Component component in root.GetComponentsInChildren<Component>(includeInactive: true))
                {
                    if (component != null && component is not Transform) _pending.Push(component);
                }
            }

            private static bool IsInEditorFolder(string path)
            {
                return path.IndexOf("/Editor/", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }
    }
}
