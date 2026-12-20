using System.Collections.Generic;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests
{
    /// <summary>
    /// The prefab library is walked in two forms that must be indistinguishable: real templates
    /// under RuntimeManager/PrefabInstanceLibrary (the editor export) and virtual ones read from the
    /// prefab assets (the running game).
    /// </summary>
    [TestFixture]
    public sealed class SceneWalkLibraryTests
    {
        private Scene _scene;
        private readonly List<Object> _cleanup = new();

        [SetUp]
        public void SetUp() => _scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        [TearDown]
        public void TearDown()
        {
            foreach (Object o in _cleanup) if (o != null) Object.DestroyImmediate(o);
            _cleanup.Clear();
        }

        private GameObject Make(string name, Transform parent = null)
        {
            var go = new GameObject(name);
            if (parent != null) go.transform.SetParent(parent, false);
            else SceneManager.MoveGameObjectToScene(go, _scene);
            return go;
        }

        // A source "prefab" with the awkward bits: odd root pose, inactive root, an EditorOnly child
        // between two others, an inactive grandchild.
        private GameObject MakeSource(string name)
        {
            GameObject src = Make(name);
            src.transform.localPosition = new Vector3(1.5f, -2f, 3f);
            src.transform.localRotation = Quaternion.Euler(10f, 20f, 30f);
            src.transform.localScale = new Vector3(2f, 3f, 4f);
            src.SetActive(false);
            Make("A", src.transform);
            GameObject only = Make("EditorBits", src.transform);
            only.tag = "EditorOnly";
            Make("Inside", only.transform);
            GameObject b = Make("B", src.transform);
            Make("Deep", b.transform).SetActive(false);
            return src;
        }

        private static void AssertSameNodes(List<SceneWalk.Node> a, List<SceneWalk.Node> b)
        {
            Assert.AreEqual(a.Count, b.Count);
            for (int i = 0; i < a.Count; i++)
            {
                string at = $"node {i} ({a[i].Name})";
                Assert.AreEqual(a[i].Name, b[i].Name, at);
                Assert.AreEqual(a[i].Parent, b[i].Parent, at);
                Assert.AreEqual(a[i].SiblingIndex, b[i].SiblingIndex, at);
                Assert.AreEqual(a[i].ChildCount, b[i].ChildCount, at);
                Assert.AreEqual(a[i].Position, b[i].Position, at);
                Assert.AreEqual(a[i].Rotation, b[i].Rotation, at);
                Assert.AreEqual(a[i].Scale, b[i].Scale, at);
                Assert.AreEqual(a[i].ActiveSelf, b[i].ActiveSelf, at);
            }
        }

        private void AssertVirtualEqualsReal(params GameObject[] prefabs)
        {
            GameObject host = Make("RuntimeManagerHost");
            Make("EarlierChild", host.transform);
            GameObject editorOnlyChild = Make("EditorOnlyChild", host.transform);
            editorOnlyChild.tag = "EditorOnly";
            Make("LastChild", host.transform);
            Make("NextRoot");

            var virtualNodes = new List<SceneWalk.Node>();
            SceneWalk.Collect(_scene, virtualNodes, host.transform, prefabs);

            GameObject library = MoodyBluesRuntimeManager.BuildTemplateLibrary(host.transform, prefabs);
            var realNodes = new List<SceneWalk.Node>();
            SceneWalk.Collect(_scene, realNodes);

            AssertSameNodes(realNodes, virtualNodes);
            Assert.AreEqual(
                SceneHasher.ComputeStructuralHash(_scene.name, realNodes),
                SceneHasher.ComputeStructuralHash(_scene.name, virtualNodes));

            // The ID of every virtual node is its index: the same as the real object's.
            for (int i = 0; i < virtualNodes.Count; i++)
            {
                Assert.AreEqual(virtualNodes[i].Transform == null, virtualNodes[i].IsVirtual);
            }
            Object.DestroyImmediate(library);
        }

        [Test]
        public void VirtualLibrary_EqualsRealLibrary_ForASyntheticPrefab()
        {
            AssertVirtualEqualsReal(MakeSource("Alpha"), MakeSource("Beta"));
        }

        [Test]
        public void VirtualLibrary_EqualsRealLibrary_ForAnAssetPrefab()
        {
            var ball = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Samples/Prefabs/Ball.prefab");
            Assert.IsNotNull(ball);
            AssertVirtualEqualsReal(ball, MakeSource("Alpha"));
        }

        [Test]
        public void VirtualLibrary_EmptyLibrary_StillHasTheLibraryRoot()
        {
            AssertVirtualEqualsReal();
        }

        [Test]
        public void SiblingIndices_CountWalkedSiblingsOnly()
        {
            GameObject root = Make("Root");
            Make("Skipped", root.transform).tag = "EditorOnly";
            Make("Kept", root.transform);

            var nodes = new List<SceneWalk.Node>();
            SceneWalk.Collect(_scene, nodes);

            Assert.AreEqual(2, nodes.Count, "the EditorOnly object is not walked");
            Assert.AreEqual(0, nodes[1].SiblingIndex, "a Player strips EditorOnly objects, so they must not shift sibling indices");
            Assert.AreEqual(1, nodes[0].ChildCount);
        }

        [Test]
        public void PrefabLibrary_CombinesWithoutNullsOrRepeats_InStableOrder()
        {
            GameObject a = Make("A"), b = Make("B"), c = Make("C");
            var library = ScriptableObject.CreateInstance<MoodyBluesPrefabLibrary>();
            _cleanup.Add(library);

            library.SetCollected(new[] { b, null, a, b });
            library.SetAlwaysInclude(new[] { a, c, null });

            CollectionAssert.AreEqual(new[] { b, a, c }, library.Prefabs);
            CollectionAssert.AreEqual(new[] { b, null, a, b }, library.Collected);
        }

        [Test]
        public void SceneLibraryAssets_LoadAndListTheirPrefabs()
        {
            var sample = AssetDatabase.LoadAssetAtPath<MoodyBluesPrefabLibrary>("Assets/MoodyBlues/PrefabLibraries/SampleScene.asset");
            var playground = AssetDatabase.LoadAssetAtPath<MoodyBluesPrefabLibrary>("Assets/MoodyBlues/PrefabLibraries/PlaygroundScene.asset");
            Assert.IsNotNull(sample);
            Assert.IsNotNull(playground);
            Assert.AreEqual(1, sample.Prefabs.Count);
            Assert.AreEqual("Ball", sample.Prefabs[0].name);
            Assert.AreEqual(0, playground.Prefabs.Count);
        }
    }
}
