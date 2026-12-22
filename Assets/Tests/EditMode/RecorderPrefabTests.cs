using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using MoodyBlues.EditorCore;
using MoodyBlues.EditorTools;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace MoodyBlues.Tests
{
    /// <summary>The recorder prefab, what adding it does, and which scenes a build needs the record key for.</summary>
    public class RecorderPrefabTests
    {
        private const string Temp = "Assets/MoodyBluesPrefabTestTmp";

        // Libraries are named after their scene, so every scene saved here starts with this: what a test
        // creates can be told apart and removed, also what an earlier, cancelled run left behind.
        private const string Prefix = "MBPrefabTest_";

        private static void RemoveLeftovers()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            if (AssetDatabase.IsValidFolder(MoodyBluesPrefabLibraryService.Folder))
            {
                foreach (string guid in AssetDatabase.FindAssets(
                             "t:MoodyBluesPrefabLibrary", new[] { MoodyBluesPrefabLibraryService.Folder }))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (System.IO.Path.GetFileName(path).StartsWith(Prefix)) AssetDatabase.DeleteAsset(path);
                }
            }
            if (AssetDatabase.IsValidFolder(Temp)) AssetDatabase.DeleteAsset(Temp);
        }

        [SetUp]
        public void SetUp()
        {
            RemoveLeftovers();
            AssetDatabase.CreateFolder("Assets", "MoodyBluesPrefabTestTmp");
            MoodyBluesPrefabLibraryService.ResetWarnings();
        }

        [TearDown]
        public void TearDown() => RemoveLeftovers();

        private static Scene Saved(string name)
        {
            Scene scene = SceneManager.GetActiveScene();
            EditorSceneManager.SaveScene(scene, $"{Temp}/{Prefix}{name}.unity");
            return scene;
        }

        private static GameObject Drop() => (GameObject)PrefabUtility.InstantiatePrefab(MoodyBluesRecorderPrefab.Load());

        private static MoodyBluesPrefabLibrary LibraryOf(GameObject recorder) =>
            recorder.GetComponent<MoodyBluesRuntimeManager>().Library;

        [Test]
        public void Prefab_HasBothManagers_AndNoConfigOrLibrary()
        {
            GameObject prefab = MoodyBluesRecorderPrefab.Load();
            var session = prefab.GetComponent<MoodyBluesSessionManager>();
            Assert.IsNull(new SerializedObject(session).FindProperty("config").objectReferenceValue);
            Assert.IsNull(prefab.GetComponent<MoodyBluesRuntimeManager>().Library);
        }

        [Test]
        public void SetUpThisScene_PlacesAPrefabInstance_WithItsOwnLibrary()
        {
            Scene scene = Saved("SetUp");

            MoodyBluesSceneSetup.SetUp(scene);

            GameObject host = scene.GetRootGameObjects()[0];
            Assert.AreEqual(MoodyBluesSceneSetup.HostName, host.name);
            Assert.AreSame(MoodyBluesRecorderPrefab.Load(), PrefabUtility.GetCorrespondingObjectFromSource(host));
            Assert.IsNotNull(LibraryOf(host));
        }

        [Test]
        public void AddedToASavedScene_LinksALibraryAsAnOverride_AndASecondWarns()
        {
            Saved("Dropped");
            GameObject first = Drop();

            MoodyBluesRecorderPrefab.OnAdded(first);

            Assert.IsNotNull(LibraryOf(first));
            Assert.IsNull(MoodyBluesRecorderPrefab.Load().GetComponent<MoodyBluesRuntimeManager>().Library, "the asset is untouched");

            GameObject second = Drop();
            LogAssert.Expect(LogType.Warning, new Regex("more than one recorder"));
            MoodyBluesRecorderPrefab.OnAdded(second);
            Assert.IsNull(second.GetComponent<MoodyBluesRuntimeManager>().Library);
        }

        [UnityTest]
        public IEnumerator DroppingItWithUndo_TriggersTheLink()
        {
            Saved("Event");
            GameObject instance = Drop();
            Undo.RegisterCreatedObjectUndo(instance, "Drop");

            for (int i = 0; i < 30 && instance.GetComponent<MoodyBluesRuntimeManager>().Library == null; i++) yield return null;

            Assert.IsNotNull(LibraryOf(instance));
        }

        [Test]
        public void AddedToAnUnsavedScene_LinksOnTheFirstSave()
        {
            GameObject instance = Drop();
            MoodyBluesRecorderPrefab.OnAdded(instance);
            Assert.IsNull(instance.GetComponent<MoodyBluesRuntimeManager>().Library);

            Scene scene = Saved("FirstSave");

            Assert.IsNotNull(LibraryOf(instance));
            Assert.IsFalse(scene.isDirty, "the link is saved with the scene");
        }

        [Test]
        public void PreviewScenes_AreNotTouched()
        {
            Scene preview = EditorSceneManager.NewPreviewScene();
            try
            {
                var instance = (GameObject)PrefabUtility.InstantiatePrefab(MoodyBluesRecorderPrefab.Load(), preview);
                MoodyBluesRecorderPrefab.OnAdded(instance);
                Assert.IsNull(instance.GetComponent<MoodyBluesRuntimeManager>().Library);
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(preview);
            }
        }

        [Test]
        public void CopiedScene_WarnsThatTheLibraryIsShared()
        {
            Scene scene = Saved("Original");
            MoodyBluesSceneSetup.SetUp(scene);
            LibraryOf(scene.GetRootGameObjects()[0]);
            EditorSceneManager.SaveScene(scene);
            AssetDatabase.CopyAsset($"{Temp}/{Prefix}Original.unity", $"{Temp}/{Prefix}Copy.unity");

            MoodyBluesPrefabLibraryService.ResetWarnings();
            LogAssert.Expect(LogType.Warning, new Regex("share the prefab library"));
            MoodyBluesRecorderPrefab.CheckScenes(new[] { $"{Temp}/{Prefix}Copy.unity" });
        }

        [Test]
        public void RecordKey_IsNeededOnlyForAScene_ThatRecords()
        {
            Saved("Plain");
            Assert.IsFalse(MoodyBluesRecorderScenes.AnyRecords(new[] { $"{Temp}/{Prefix}Plain.unity" }));

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var config = ScriptableObject.CreateInstance<MoodyBluesClientConfig>();
            AssetDatabase.CreateAsset(config, $"{Temp}/Off.asset");
            var serialized = new SerializedObject(config);
            serialized.FindProperty("recordingEnabled").boolValue = false;
            serialized.ApplyModifiedPropertiesWithoutUndo();
            AssetDatabase.SaveAssets();
            var recorder = new SerializedObject(Drop().GetComponent<MoodyBluesSessionManager>());
            recorder.FindProperty("config").objectReferenceValue = config;
            recorder.ApplyModifiedPropertiesWithoutUndo();
            Saved("Disabled");
            Assert.IsFalse(MoodyBluesRecorderScenes.AnyRecords(new[] { $"{Temp}/{Prefix}Disabled.unity" }));

            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Drop();
            Saved("Records");
            Assert.IsTrue(MoodyBluesRecorderScenes.AnyRecords(new[] { $"{Temp}/{Prefix}Plain.unity", $"{Temp}/{Prefix}Records.unity" }));
        }

        [Test]
        public void WebGlBuild_Warns()
        {
            LogAssert.Expect(LogType.Warning, new Regex("WebGL builds cannot record"));
            MoodyBluesBuildExport.WarnIfCannotRecord(BuildTarget.WebGL);
            MoodyBluesBuildExport.WarnIfCannotRecord(BuildTarget.StandaloneLinux64);
            LogAssert.NoUnexpectedReceived();
        }
    }
}
