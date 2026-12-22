using System;
using System.Collections.Generic;
using System.Text;
using MoodyBlues.EditorCore;
using MoodyBlues.EditorTools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MoodyBlues.Tests
{
    /// <summary>The Focus tag: added to the project once, and exported as node.extras.focus.</summary>
    public class FocusTagTests
    {
        private const string TempFolder = "Assets/_MoodyBluesFocusTagTestsTemp";

        private Scene _scene;

        [SetUp]
        public void SetUp()
        {
            _scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Assert.IsTrue(MoodyBluesFocusTag.Ensure(MoodyBluesFocusTag.Name));
        }

        [TearDown]
        public void TearDown()
        {
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            AssetDatabase.DeleteAsset(TempFolder);
        }

        private Dictionary<string, JToken> Export()
        {
            var walk = new List<SceneWalk.Node>();
            SceneWalk.Collect(_scene, walk);
            var ids = new Dictionary<Transform, ushort>();
            for (int i = 0; i < walk.Count; i++) ids[walk[i].Transform] = (ushort)(i + 1);

            byte[] glb = SceneGltfExporter.Export(_scene, ids);
            JObject json = JObject.Parse(Encoding.UTF8.GetString(glb, 20, BitConverter.ToInt32(glb, 12)));
            var nodes = new Dictionary<string, JToken>();
            foreach (JToken node in json["nodes"]) nodes[(string)node["name"]] = node;
            return nodes;
        }

        [Test]
        public void TaggedObject_ExportsFocus_UntaggedHasNoKey()
        {
            new GameObject("Tagged").tag = MoodyBluesFocusTag.Name;
            new GameObject("Plain");

            Dictionary<string, JToken> nodes = Export();

            Assert.IsTrue((bool)nodes["Tagged"]["extras"]["focus"]);
            Assert.IsNull(nodes["Plain"]["extras"]["focus"]);
        }

        [Test]
        public void TaggedLibraryPrefab_ExportsFocusOnItsTemplateNode()
        {
            AssetDatabase.CreateFolder("Assets", "_MoodyBluesFocusTagTestsTemp");
            var go = new GameObject("Spawned") { tag = MoodyBluesFocusTag.Name };
            GameObject prefab = PrefabUtility.SaveAsPrefabAsset(go, $"{TempFolder}/Spawned.prefab");
            UnityEngine.Object.DestroyImmediate(go);

            var host = new GameObject("Host");
            MoodyBluesRuntimeManager.BuildTemplateLibrary(host.transform, new[] { prefab });

            JToken template = null;
            foreach (KeyValuePair<string, JToken> pair in Export())
            {
                if (pair.Key.StartsWith("Spawned", StringComparison.Ordinal)) template = pair.Value;
            }

            Assert.IsNotNull(template, "the template node is exported");
            Assert.IsTrue((bool)template["extras"]["focus"]);
        }

        [Test]
        public void Ensure_AddsAMissingTagOnce_AndLeavesTheOthers()
        {
            // A tag of its own, appended and removed again, so the project's tags end up as they were.
            const string tag = "MoodyBluesTagTest";
            string[] before = InternalEditorUtility.tags;
            CollectionAssert.DoesNotContain(before, tag);

            try
            {
                Assert.IsTrue(MoodyBluesFocusTag.Ensure(tag));
                Assert.IsTrue(MoodyBluesFocusTag.Ensure(tag));

                var expected = new List<string>(before) { tag };
                CollectionAssert.AreEqual(expected, InternalEditorUtility.tags);
            }
            finally
            {
                InternalEditorUtility.RemoveTag(tag);
            }

            CollectionAssert.AreEqual(before, InternalEditorUtility.tags);
        }
    }
}
