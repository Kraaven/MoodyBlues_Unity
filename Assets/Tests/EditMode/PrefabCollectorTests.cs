using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Events;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using MoodyBlues.EditorTools;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests
{
    /// <summary>
    /// The prefab collector and the library service, against temporary assets under a temporary
    /// Assets folder that is deleted in teardown.
    /// </summary>
    [TestFixture]
    public sealed class PrefabCollectorTests
    {
        private const string TempFolder = "Assets/_MoodyBluesCollectorTestsTemp";

        private Scene _scene;
        private int _counter;

        [SetUp]
        public void SetUp()
        {
            AssetDatabase.DeleteAsset(TempFolder);
            AssetDatabase.CreateFolder("Assets", "_MoodyBluesCollectorTestsTemp");
            _scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            MoodyBluesPrefabLibraryService.ResetWarnings();
        }

        [TearDown]
        public void TearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(TempFolder);
            AssetDatabase.Refresh();
        }

        // ---- Helpers ----------------------------------------------------------------------------

        private GameObject MakePrefab(string name, Action<GameObject> setup = null)
        {
            var go = new GameObject(name);
            setup?.Invoke(go);
            GameObject asset = PrefabUtility.SaveAsPrefabAsset(go, $"{TempFolder}/{name}.prefab");
            Object.DestroyImmediate(go);
            return asset;
        }

        // A prefab whose component holds a reference to something else.
        private GameObject MakeReferrer(string name, Action<CollectorTestBehaviour> fill)
        {
            return MakePrefab(name, go => fill(go.AddComponent<CollectorTestBehaviour>()));
        }

        private CollectorTestBehaviour AddSceneBehaviour(string name = "Spawner")
        {
            var go = new GameObject(name);
            SceneManager.MoveGameObjectToScene(go, _scene);
            return go.AddComponent<CollectorTestBehaviour>();
        }

        private MoodyBluesRuntimeManager AddRecorder(MoodyBluesPrefabLibrary library = null)
        {
            var session = new GameObject("Session");
            session.AddComponent<MoodyBluesSessionManager>();
            SceneManager.MoveGameObjectToScene(session, _scene);

            var go = new GameObject("RuntimeManager");
            SceneManager.MoveGameObjectToScene(go, _scene);
            var manager = go.AddComponent<MoodyBluesRuntimeManager>();
            if (library != null) Link(manager, library);
            return manager;
        }

        private static void Link(MoodyBluesRuntimeManager manager, MoodyBluesPrefabLibrary library)
        {
            var so = new SerializedObject(manager);
            so.FindProperty("library").objectReferenceValue = library;
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private MoodyBluesPrefabLibrary MakeLibrary(string name = "Lib")
        {
            var library = ScriptableObject.CreateInstance<MoodyBluesPrefabLibrary>();
            AssetDatabase.CreateAsset(library, $"{TempFolder}/{name}{_counter++}.asset");
            return library;
        }

        private static string Guid(GameObject prefab) => AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(prefab));

        private List<GameObject> Collect() => MoodyBluesPrefabCollector.Collect(_scene);

        // ---- Reference shapes -------------------------------------------------------------------

        [Test]
        public void DirectField_IsCollected()
        {
            GameObject p = MakePrefab("P");
            AddSceneBehaviour().direct = p;
            CollectionAssert.AreEqual(new[] { p }, Collect());
        }

        [Test]
        public void ArrayField_IsCollected()
        {
            GameObject a = MakePrefab("A"), b = MakePrefab("B");
            AddSceneBehaviour().array = new[] { a, b };
            CollectionAssert.AreEquivalent(new[] { a, b }, Collect());
        }

        [Test]
        public void NestedSerializableClass_IsCollected()
        {
            GameObject p = MakePrefab("P");
            AddSceneBehaviour().nested = new CollectorTestBehaviour.Slot { prefab = p };
            CollectionAssert.AreEqual(new[] { p }, Collect());
        }

        [Test]
        public void SerializeReference_IsCollected()
        {
            GameObject p = MakePrefab("P");
            AddSceneBehaviour().boxed = new CollectorTestBehaviour.Slot { prefab = p };
            CollectionAssert.AreEqual(new[] { p }, Collect());
        }

        [Test]
        public void UnityEventArgument_IsCollected()
        {
            GameObject p = MakePrefab("P");
            CollectorTestBehaviour b = AddSceneBehaviour();
            UnityEventTools.AddObjectPersistentListener<GameObject>(b.onSpawn, b.Take, p);
            CollectionAssert.AreEqual(new[] { p }, Collect());
        }

        [Test]
        public void ComponentTypedField_YieldsThePrefabRoot()
        {
            GameObject target = MakeReferrer("Target", _ => { });
            AddSceneBehaviour().componentField = target.GetComponent<CollectorTestBehaviour>();
            CollectionAssert.AreEqual(new[] { target }, Collect());
        }

        [Test]
        public void ReferenceToAChild_YieldsThePrefabRoot_NotTheChild()
        {
            GameObject p = MakePrefab("P", go => new GameObject("Child").transform.SetParent(go.transform));
            AddSceneBehaviour().direct = p.transform.GetChild(0).gameObject;
            CollectionAssert.AreEqual(new[] { p }, Collect());
        }

        [Test]
        public void ScriptableObjectIndirection_IsFollowed_IncludingCycles()
        {
            GameObject p = MakePrefab("P"), q = MakePrefab("Q");
            var first = ScriptableObject.CreateInstance<CollectorTestAsset>();
            var second = ScriptableObject.CreateInstance<CollectorTestAsset>();
            first.prefabs = new[] { p };
            first.other = second;
            second.prefabs = new[] { q };
            second.other = first; // cycle
            AssetDatabase.CreateAsset(first, $"{TempFolder}/First.asset");
            AssetDatabase.CreateAsset(second, $"{TempFolder}/Second.asset");

            AddSceneBehaviour().asset = first;
            CollectionAssert.AreEquivalent(new[] { p, q }, Collect());
        }

        [Test]
        public void PrefabReferencedByAPrefab_IsCollected()
        {
            GameObject inner = MakePrefab("Inner");
            GameObject outer = MakeReferrer("Outer", b => b.direct = inner);
            AddSceneBehaviour().direct = outer;
            CollectionAssert.AreEquivalent(new[] { outer, inner }, Collect());
        }

        // ---- What does not count ----------------------------------------------------------------

        [Test]
        public void PlacedButUnreferencedPrefab_IsNotCollected()
        {
            GameObject p = MakePrefab("P");
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(p, _scene);
            Assert.IsNotNull(instance);
            CollectionAssert.IsEmpty(Collect());
        }

        [Test]
        public void PrefabPlacedInScene_ButReferencedByItsOwnScript_IsCollected()
        {
            GameObject target = MakePrefab("Target");
            GameObject spawner = MakeReferrer("Spawner", b => b.direct = target);
            PrefabUtility.InstantiatePrefab(spawner, _scene);
            CollectionAssert.AreEqual(new[] { target }, Collect());
        }

        [Test]
        public void NestedPrefabInstance_AndVariantBase_AreNotSpawns()
        {
            GameObject inner = MakePrefab("Inner");
            GameObject outer = MakePrefab("Outer", go =>
            {
                var nested = (GameObject)PrefabUtility.InstantiatePrefab(inner);
                nested.transform.SetParent(go.transform);
            });

            var baseInstance = (GameObject)PrefabUtility.InstantiatePrefab(MakePrefab("Base"));
            GameObject variant = PrefabUtility.SaveAsPrefabAsset(baseInstance, $"{TempFolder}/Variant.prefab");
            Object.DestroyImmediate(baseInstance);

            AddSceneBehaviour().array = new[] { outer, variant };
            CollectionAssert.AreEquivalent(new[] { outer, variant }, Collect());
        }

        [Test]
        public void EditorOnlyTaggedPrefab_IsExcluded()
        {
            GameObject p = MakePrefab("P", go => go.tag = "EditorOnly");
            AddSceneBehaviour().direct = p;
            CollectionAssert.IsEmpty(Collect());
        }

        [Test]
        public void ReferenceFromAnEditorOnlySceneObject_IsExcluded()
        {
            GameObject p = MakePrefab("P");
            CollectorTestBehaviour b = AddSceneBehaviour();
            b.gameObject.tag = "EditorOnly";
            b.direct = p;
            CollectionAssert.IsEmpty(Collect());
        }

        [Test]
        public void SceneObjectReferences_AreIgnored()
        {
            CollectorTestBehaviour b = AddSceneBehaviour("A");
            b.componentField = AddSceneBehaviour("B");
            CollectionAssert.IsEmpty(Collect());
        }

        [Test]
        public void LibraryAsset_DoesNotFeedItself_AndRemovalShrinksTheList()
        {
            GameObject p = MakePrefab("P"), stale = MakePrefab("Stale");
            MoodyBluesPrefabLibrary library = MakeLibrary();
            MoodyBluesRuntimeManager manager = AddRecorder(library);
            CollectorTestBehaviour spawner = AddSceneBehaviour();
            spawner.direct = p;

            Assert.IsTrue(MoodyBluesPrefabLibraryService.Write(library, new List<GameObject> { p, stale }, false, out _, out _));
            CollectionAssert.AreEqual(new[] { p }, MoodyBluesPrefabCollector.Collect(_scene), "an entry only the library holds is not a reference");

            spawner.direct = null;
            CollectionAssert.IsEmpty(MoodyBluesPrefabCollector.Collect(_scene));

            MoodyBluesPrefabLibraryService.Result result = MoodyBluesPrefabLibraryService.UpdateLinked(_scene);
            Assert.AreEqual(MoodyBluesPrefabLibraryService.Outcome.Changed, result.Outcome);
            CollectionAssert.IsEmpty(library.Collected);
            Assert.IsNotNull(manager);
        }

        [Test]
        public void AlwaysInclude_IsKept_AndNotDuplicatedInCollected()
        {
            GameObject p = MakePrefab("P"), q = MakePrefab("Q");
            MoodyBluesPrefabLibrary library = MakeLibrary();
            library.SetAlwaysInclude(new[] { p });
            AddRecorder(library);
            AddSceneBehaviour().array = new[] { p, q };

            MoodyBluesPrefabLibraryService.UpdateLinked(_scene);
            CollectionAssert.AreEqual(new[] { q }, library.Collected);
            CollectionAssert.AreEquivalent(new[] { p, q }, library.Prefabs);
        }

        // ---- Order and writes -------------------------------------------------------------------

        [Test]
        public void Order_IsByGuid_AndStable()
        {
            var made = new List<GameObject>();
            for (int i = 0; i < 6; i++) made.Add(MakePrefab("Prefab" + i));
            AddSceneBehaviour().array = made.ToArray();

            var expected = new List<GameObject>(made);
            expected.Sort((x, y) => string.CompareOrdinal(Guid(x), Guid(y)));

            CollectionAssert.AreEqual(expected, Collect());
            CollectionAssert.AreEqual(Collect(), Collect());
        }

        [Test]
        public void UpdateLinked_WritesNothingWhenUnchanged()
        {
            GameObject p = MakePrefab("P");
            MoodyBluesPrefabLibrary library = MakeLibrary();
            AddRecorder(library);
            AddSceneBehaviour().direct = p;

            Assert.AreEqual(MoodyBluesPrefabLibraryService.Outcome.Changed, MoodyBluesPrefabLibraryService.UpdateLinked(_scene).Outcome);
            string file = AssetDatabase.GetAssetPath(library);
            byte[] before = File.ReadAllBytes(file);
            DateTime stamp = File.GetLastWriteTimeUtc(file);

            Assert.AreEqual(MoodyBluesPrefabLibraryService.Outcome.Unchanged, MoodyBluesPrefabLibraryService.UpdateLinked(_scene).Outcome);
            CollectionAssert.AreEqual(before, File.ReadAllBytes(file));
            Assert.AreEqual(stamp, File.GetLastWriteTimeUtc(file));
            Assert.IsFalse(EditorUtility.IsDirty(library));
        }

        // ---- Triggers never touch the scene -----------------------------------------------------

        [Test]
        public void PlayAndSaveTriggers_NeverDirtyTheScene_NorCreateALibrary()
        {
            AddRecorder();
            AddSceneBehaviour().direct = MakePrefab("P");

            // Saving fires the save trigger, which gives the one warning; the rest stay silent.
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("has no prefab library"));
            EditorSceneManager.SaveScene(_scene, $"{TempFolder}/Trigger.unity");
            Assert.IsFalse(_scene.isDirty);

            MoodyBluesPrefabLibraryTriggers.BeforePlay();
            MoodyBluesPrefabLibraryTriggers.AfterSave(_scene);

            Assert.IsFalse(_scene.isDirty, "the automatic triggers must not modify the scene");
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<MoodyBluesPrefabLibrary>($"{MoodyBluesPrefabLibraryService.Folder}/Trigger.asset"));
        }

        [Test]
        public void PlayAndSaveTriggers_UpdateALinkedLibrary_WithoutDirtyingTheScene()
        {
            MoodyBluesPrefabLibrary library = MakeLibrary();
            AddRecorder(library);
            GameObject p = MakePrefab("P");
            AddSceneBehaviour().direct = p;

            LogAssert.Expect(LogType.Log, new System.Text.RegularExpressions.Regex("needs export"));
            EditorSceneManager.SaveScene(_scene, $"{TempFolder}/Linked.unity"); // the save trigger writes the list
            MoodyBluesPrefabLibraryTriggers.BeforePlay(); // nothing more to change

            CollectionAssert.AreEqual(new[] { p }, library.Collected);
            Assert.IsFalse(_scene.isDirty);
        }

        [Test]
        public void Button_CreatesAndLinksALibrary_MarksSceneDirty_DoesNotSave()
        {
            MoodyBluesRuntimeManager manager = AddRecorder();
            GameObject p = MakePrefab("P");
            AddSceneBehaviour().direct = p;
            EditorSceneManager.SaveScene(_scene, $"{TempFolder}/Button.unity");

            MoodyBluesPrefabLibrary library = MoodyBluesPrefabLibraryService.CollectNow(manager);

            try
            {
                Assert.IsNotNull(library);
                Assert.AreSame(library, manager.Library);
                Assert.IsTrue(_scene.isDirty, "linking a library changes the scene");
                CollectionAssert.AreEqual(new[] { p }, library.Collected);
            }
            finally
            {
                // Created under the real Assets/MoodyBlues folder, not the temp one.
                AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(library));
            }
        }

        // ---- Real vs virtual structure ----------------------------------------------------------

        [Test]
        public void VirtualLibrary_EqualsRealLibrary_ForAVariantAndANestedPrefab()
        {
            GameObject inner = MakePrefab("Inner", go => new GameObject("Leaf").transform.SetParent(go.transform));
            GameObject outer = MakePrefab("Outer", go =>
            {
                var nested = (GameObject)PrefabUtility.InstantiatePrefab(inner);
                nested.transform.SetParent(go.transform);
                nested.transform.localPosition = new Vector3(1f, 2f, 3f);
            });

            var baseInstance = (GameObject)PrefabUtility.InstantiatePrefab(inner);
            baseInstance.transform.GetChild(0).localPosition = new Vector3(5f, 0f, 0f); // an override
            GameObject variant = PrefabUtility.SaveAsPrefabAsset(baseInstance, $"{TempFolder}/InnerVariant.prefab");
            Object.DestroyImmediate(baseInstance);

            GameObject host = new GameObject("Host");
            SceneManager.MoveGameObjectToScene(host, _scene);
            new GameObject("Last").transform.SetParent(host.transform);

            GameObject[] prefabs = { outer, variant };
            var virtualNodes = new List<SceneWalk.Node>();
            SceneWalk.Collect(_scene, virtualNodes, host.transform, prefabs);

            GameObject library = MoodyBluesRuntimeManager.BuildTemplateLibrary(host.transform, prefabs);
            var realNodes = new List<SceneWalk.Node>();
            SceneWalk.Collect(_scene, realNodes);

            Assert.AreEqual(realNodes.Count, virtualNodes.Count);
            for (int i = 0; i < realNodes.Count; i++)
            {
                Assert.AreEqual(realNodes[i].Name, virtualNodes[i].Name, $"node {i}");
                Assert.AreEqual(realNodes[i].Parent, virtualNodes[i].Parent, $"node {i}");
                Assert.AreEqual(realNodes[i].Position, virtualNodes[i].Position, $"node {i}");
                Assert.AreEqual(realNodes[i].ActiveSelf, virtualNodes[i].ActiveSelf, $"node {i}");
            }

            Assert.AreEqual(
                SceneHasher.ComputeStructuralHash(_scene.name, realNodes),
                SceneHasher.ComputeStructuralHash(_scene.name, virtualNodes));
            Object.DestroyImmediate(library);
        }
    }
}
