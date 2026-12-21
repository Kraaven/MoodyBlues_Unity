using UnityEngine;

namespace MoodyBlues
{
    /// <summary>
    /// A library prefab as the recorder sees it: its template ObjectID and its subtree, read from
    /// the prefab asset at the start of the scene. A clone's children map onto <see cref="Nodes"/>
    /// by position, and a receiver assumes these poses for them (Spec.md Section 6.2).
    /// The built-in empty template (<see cref="IsEmpty"/>) has no prefab: it is one bare node.
    /// </summary>
    internal sealed class PrefabTemplate
    {
        /// <summary>The prefab asset; null for the built-in empty template.</summary>
        public readonly GameObject Prefab;

        /// <summary>The template root's ObjectID; node i has <c>RootId + i</c>.</summary>
        public readonly ushort RootId;

        /// <summary>The subtree in walk order, root first. Parent indices are relative to this array.</summary>
        public readonly SceneWalk.Node[] Nodes;

        public PrefabTemplate(GameObject prefab, ushort rootId, SceneWalk.Node[] nodes)
        {
            Prefab = prefab;
            RootId = rootId;
            Nodes = nodes;
        }

        /// <summary>True for the built-in empty template (<see cref="SceneWalk.EmptyTemplateName"/>).</summary>
        public bool IsEmpty => Prefab == null;

        public string Name => Nodes[0].Name;

        /// <summary>
        /// True if a clone's walk (root first) has this template's shape. The root is renamed on
        /// spawn, so only its child count is compared; the others must also keep their names.
        /// </summary>
        public bool Matches(System.Collections.Generic.List<SceneWalk.Node> clone)
        {
            if (clone.Count != Nodes.Length) return false;
            for (int i = 0; i < Nodes.Length; i++)
            {
                if (clone[i].ChildCount != Nodes[i].ChildCount) return false;
                if (i > 0 && clone[i].Name != Nodes[i].Name) return false;
            }
            return true;
        }
    }
}
