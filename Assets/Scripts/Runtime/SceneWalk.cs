using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MoodyBlues
{
    /// <summary>
    /// The one definition of which transforms get ObjectIDs, and in what order (Spec.md Section 5).
    /// The running game, the build-time export and the Tools menu export all use it, so they assign
    /// identical IDs to identical scenes: ObjectID n is the n-th node this walk produces.
    ///
    /// Every transform is visited, depth first, roots in scene order, except two kinds of subtree
    /// that exist in only one of Editor and Player, and would otherwise shift every later ID:
    /// - the build-time scene-identity holder (Player only);
    /// - objects tagged EditorOnly (stripped from Player builds; UnityGLTF skips them too).
    ///
    /// The walk records what the hash and the load-time state need (name, sibling index among the
    /// WALKED siblings, local pose) at the moment it runs, so it is a snapshot. Sibling indices
    /// skip the objects the walk skips: a Player strips EditorOnly objects, so counting them would
    /// give Editor and Player different paths, and therefore different hashes, for one scene.
    ///
    /// The prefab library is walked in one of two forms that must produce identical nodes: real
    /// template objects under RuntimeManager/PrefabInstanceLibrary (the Editor export builds them,
    /// the GLB needs them), or virtual ones, read straight from the prefab assets
    /// (<see cref="Collect(Scene, List{Node}, Transform, IReadOnlyList{GameObject})"/>), which is
    /// what the running game uses so it never instantiates templates.
    ///
    /// The library always starts with one built-in template, <see cref="EmptyTemplateName"/>: a bare
    /// node with an identity pose. It is not a prefab of the user's library, so it cannot be dropped
    /// by the collector, and it exists whenever the scene has a library host (even with no library
    /// asset). Objects the recorder has no prefab for (<c>new GameObject</c>, parents it had to
    /// invent) are spawned from it. Both forms of the walk add it as the library's first child.
    /// </summary>
    public static class SceneWalk
    {
        public const string EditorOnlyTag = "EditorOnly";
        public const string LibraryRootName = "PrefabInstanceLibrary";

        /// <summary>
        /// Name of the built-in empty template, the first child of the library. Reserved: it is a
        /// name no library prefab should use, though a clash would only look confusing, never break
        /// anything, since templates are told apart by ObjectID.
        /// </summary>
        public const string EmptyTemplateName = "MoodyBlues.Empty";

        /// <summary><see cref="Node.Template"/> of the built-in empty template.</summary>
        public const int EmptyTemplate = -2;

        /// <summary>One object of the walk. Its ObjectID is its index in the list plus one.</summary>
        public struct Node
        {
            /// <summary>The scene transform; null for the nodes of a virtual prefab library.</summary>
            public Transform Transform;

            public string Name;

            /// <summary>Index of the parent node in the list; -1 for a scene root.</summary>
            public int Parent;

            /// <summary>Position among the parent's walked children.</summary>
            public int SiblingIndex;

            /// <summary>Number of walked children.</summary>
            public int ChildCount;

            public Vector3 Position;
            public Quaternion Rotation;
            public Vector3 Scale;
            public bool ActiveSelf;

            /// <summary>
            /// True when the object has a RectTransform or sits anywhere under one that was walked.
            /// UI objects are walked like any other (ID, sibling index), but their layout depends on
            /// the screen size and on when CanvasScaler and layout groups run, so the structural hash
            /// ignores them.
            /// </summary>
            public bool IsUi;

            /// <summary>
            /// For a virtual template node: the prefab's index in the library list, or
            /// <see cref="EmptyTemplate"/> for the built-in empty template. -1 otherwise.
            /// </summary>
            public int Template;

            /// <summary>True for the nodes of a virtual library: they have an ID but no Transform.</summary>
            public bool IsVirtual => Transform == null;
        }

        /// <summary>True for the transforms the walk never visits (or descends into).</summary>
        public static bool IsSkipped(Transform t) => BakedSceneId.IsHolder(t) || t.CompareTag(EditorOnlyTag);

        /// <summary>
        /// The RuntimeManager that hosts the prefab library: the first one, in scene order, that is
        /// active in the hierarchy (the running game builds its library only when it awakens).
        /// Editor export and running game must pick the same one.
        /// </summary>
        public static MoodyBluesRuntimeManager FindLibraryHost(Scene scene)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                MoodyBluesRuntimeManager found = root.GetComponentInChildren<MoodyBluesRuntimeManager>(includeInactive: true);
                if (found != null && found.gameObject.activeInHierarchy) return found;
            }
            return null;
        }

        /// <summary>Appends every node of the scene, in ObjectID order. Real objects only.</summary>
        public static void Collect(Scene scene, List<Node> into) => Collect(scene, into, null, null);

        /// <summary>
        /// Appends every node of the scene, in ObjectID order. If <paramref name="libraryHost"/> is
        /// given, the prefab library is added virtually as the last child of that transform, exactly
        /// where BuildTemplateLibrary would put the real one.
        /// </summary>
        public static void Collect(Scene scene, List<Node> into, Transform libraryHost, IReadOnlyList<GameObject> libraryPrefabs)
        {
            int sibling = 0;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (AddSubtree(root.transform, into, -1, sibling, libraryHost, libraryPrefabs, null, -1, null)) sibling++;
            }
        }

        /// <summary>
        /// Appends <paramref name="root"/> and its descendants, in ObjectID order. Subtrees whose
        /// root <paramref name="skip"/> accepts are left out (never the root itself).
        /// </summary>
        public static void CollectSubtree(Transform root, List<Node> into, Func<Transform, bool> skip = null)
        {
            AddSubtree(root, into, -1, 0, null, null, skip, -1, null);
        }

        private static bool AddSubtree(
            Transform t, List<Node> into, int parent, int sibling,
            Transform libraryHost, IReadOnlyList<GameObject> libraryPrefabs,
            Func<Transform, bool> skip, int template, string rootName)
        {
            if (IsSkipped(t)) return false;

            int index = into.Count;
            into.Add(new Node
            {
                Transform = template >= 0 ? null : t,
                Name = rootName ?? t.name,
                Parent = parent,
                SiblingIndex = sibling,
                Position = t.localPosition,
                Rotation = t.localRotation,
                Scale = t.localScale,
                ActiveSelf = t.gameObject.activeSelf,
                IsUi = t is RectTransform || (parent >= 0 && into[parent].IsUi),
                Template = template,
            });

            int walked = 0;
            for (int i = 0; i < t.childCount; i++)
            {
                Transform child = t.GetChild(i);
                if (skip != null && skip(child)) continue;
                if (AddSubtree(child, into, index, walked, libraryHost, libraryPrefabs, skip, template, null)) walked++;
            }

            if (libraryHost != null && t == libraryHost)
            {
                AddVirtualLibrary(into, index, walked, libraryPrefabs);
                walked++;
            }

            Node node = into[index];
            node.ChildCount = walked;
            into[index] = node;
            return true;
        }

        private static void AddVirtualLibrary(List<Node> into, int host, int sibling, IReadOnlyList<GameObject> prefabs)
        {
            int libraryIndex = into.Count;
            into.Add(new Node
            {
                Transform = null,
                Name = LibraryRootName,
                Parent = host,
                SiblingIndex = sibling,
                Position = Vector3.zero,
                Rotation = Quaternion.identity,
                Scale = Vector3.one,
                ActiveSelf = false, // BuildTemplateLibrary deactivates it
                Template = -1,
            });

            // The built-in empty template, always first; BuildTemplateLibrary builds the same node for real.
            into.Add(new Node
            {
                Transform = null,
                Name = EmptyTemplateName,
                Parent = libraryIndex,
                SiblingIndex = 0,
                Position = Vector3.zero,
                Rotation = Quaternion.identity,
                Scale = Vector3.one,
                ActiveSelf = true,
                Template = EmptyTemplate,
            });

            int walked = 1;
            if (prefabs != null)
            {
                for (int i = 0; i < prefabs.Count; i++)
                {
                    GameObject prefab = prefabs[i];
                    if (prefab == null) continue;
                    if (AddSubtree(prefab.transform, into, libraryIndex, walked, null, null, null, i, prefab.name)) walked++;
                }
            }

            Node library = into[libraryIndex];
            library.ChildCount = walked;
            into[libraryIndex] = library;
        }
    }
}
