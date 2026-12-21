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
                Assert.AreEqual(a[i].IsUi, b[i].IsUi, at);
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
        public void EmptyTemplate_IsTheLibrarysFirstChild_InBothForms_WithAndWithoutAPrefab()
        {
            // No prefabs at all: the library, and the empty template in it, still exist.
            AssertVirtualEqualsReal();

            GameObject host = Make("RuntimeManagerHost");
            foreach (GameObject[] prefabs in new[] { new GameObject[0], new[] { MakeSource("Alpha") } })
            {
                var virtualNodes = new List<SceneWalk.Node>();
                SceneWalk.Collect(_scene, virtualNodes, host.transform, prefabs);

                int library = virtualNodes.FindIndex(n => n.Name == SceneWalk.LibraryRootName);
                Assert.GreaterOrEqual(library, 0);
                SceneWalk.Node empty = virtualNodes[library + 1];
                Assert.AreEqual(SceneWalk.EmptyTemplateName, empty.Name);
                Assert.AreEqual(library, empty.Parent);
                Assert.AreEqual(0, empty.SiblingIndex, "first child of the library");
                Assert.AreEqual(0, empty.ChildCount);
                Assert.AreEqual(SceneWalk.EmptyTemplate, empty.Template);
                Assert.IsTrue(empty.IsVirtual);
                Assert.IsTrue(empty.ActiveSelf);
                Assert.AreEqual(Vector3.zero, empty.Position);
                Assert.AreEqual(Quaternion.identity, empty.Rotation);
                Assert.AreEqual(Vector3.one, empty.Scale);
                Assert.AreEqual(1 + prefabs.Length, virtualNodes[library].ChildCount);
                if (prefabs.Length > 0) Assert.AreEqual(1, virtualNodes[library + 2].SiblingIndex, "prefabs follow it");

                GameObject real = MoodyBluesRuntimeManager.BuildTemplateLibrary(host.transform, prefabs);
                Transform realEmpty = real.transform.GetChild(0);
                Assert.AreEqual(SceneWalk.EmptyTemplateName, realEmpty.name);
                Assert.AreEqual(0, realEmpty.childCount);
                Assert.AreEqual(0, realEmpty.GetComponents<Component>().Length - 1, "no components but the Transform");
                Object.DestroyImmediate(real);
            }
        }

        [Test]
        public void VirtualLibrary_EqualsRealLibrary_ForAnAssetPrefab()
        {
            var ball = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Samples/Prefabs/Ball.prefab");
            Assert.IsNotNull(ball);
            AssertVirtualEqualsReal(ball, MakeSource("Alpha"));
        }

        [Test]
        public void VirtualLibrary_EqualsRealLibrary_ForAPrefabWithARectTransform()
        {
            GameObject ui = MakeSource("UiPrefab");
            ui.AddComponent<RectTransform>();
            Make("Under", ui.transform);

            var virtualNodes = new List<SceneWalk.Node>();
            GameObject host = Make("RuntimeManagerHost");
            SceneWalk.Collect(_scene, virtualNodes, host.transform, new[] { ui });
            Assert.IsTrue(virtualNodes.Exists(n => n.IsVirtual && n.Name == "UiPrefab" && n.IsUi), "virtual root with a RectTransform is UI");
            Assert.IsTrue(virtualNodes.Exists(n => n.IsVirtual && n.Name == "Under" && n.IsUi), "virtual child under it is UI");

            AssertVirtualEqualsReal(ui);
        }

        private GameObject MakeUi(string name, Transform parent = null)
        {
            var go = new GameObject(name, typeof(RectTransform));
            if (parent != null) go.transform.SetParent(parent, false);
            else SceneManager.MoveGameObjectToScene(go, _scene);
            return go;
        }

        private string StructuralHash(out List<SceneWalk.Node> nodes)
        {
            nodes = new List<SceneWalk.Node>();
            SceneWalk.Collect(_scene, nodes);
            return SceneHasher.ComputeStructuralHash(_scene.name, nodes);
        }

        [Test]
        public void UiPoses_DoNotChangeTheStructuralHash()
        {
            GameObject canvas = MakeUi("Canvas");
            GameObject button = MakeUi("Button", canvas.transform);
            GameObject plain = Make("PlainUnderUi", button.transform);
            Make("Cube");
            string before = StructuralHash(out _);

            canvas.GetComponent<RectTransform>().sizeDelta = new Vector2(1920f, 1080f);
            canvas.transform.localScale = new Vector3(0.01f, 0.01f, 0.01f);
            canvas.transform.localPosition = new Vector3(5f, 6f, 7f);
            button.transform.localPosition = new Vector3(1f, 2f, 3f);
            plain.transform.localPosition = new Vector3(9f, 9f, 9f);
            plain.transform.localRotation = Quaternion.Euler(0f, 45f, 0f);

            Assert.AreEqual(before, StructuralHash(out _));
        }

        [Test]
        public void NormalObjectPose_StillChangesTheStructuralHash()
        {
            MakeUi("Canvas");
            GameObject cube = Make("Cube");
            string before = StructuralHash(out _);

            cube.transform.localPosition = new Vector3(0f, 1f, 0f);

            Assert.AreNotEqual(before, StructuralHash(out _));
        }

        [Test]
        public void UiObjects_AreStillWalked_WithIdsAndSiblingIndices_AndFlagged()
        {
            GameObject canvas = MakeUi("Canvas");
            GameObject child = MakeUi("Child", canvas.transform);
            Make("PlainUnderUi", child.transform);
            Make("Cube");

            StructuralHash(out List<SceneWalk.Node> nodes);

            Assert.AreEqual(4, nodes.Count);
            Assert.IsTrue(nodes[0].IsUi && nodes[1].IsUi && nodes[2].IsUi, "RectTransform objects and everything under them");
            Assert.IsFalse(nodes[3].IsUi);
            Assert.AreEqual(1, nodes[0].ChildCount);
            Assert.AreEqual(1, nodes[3].SiblingIndex, "UI roots count for sibling indices");
        }

        [Test]
        public void UiAddedBeforeAnObject_ShiftsItsId_AndChangesTheStructuralHash()
        {
            Make("Cube");
            string before = StructuralHash(out _);

            GameObject canvas = MakeUi("Canvas");
            canvas.transform.SetAsFirstSibling();

            Assert.AreNotEqual(before, StructuralHash(out _), "the cube's ObjectID moved from 1 to 2");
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
