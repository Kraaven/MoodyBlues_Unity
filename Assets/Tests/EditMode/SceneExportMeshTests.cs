using System;
using System.Collections.Generic;
using System.Text;
using MoodyBlues.EditorTools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MoodyBlues.Tests
{
    /// <summary>Which meshes reach the GLB: not those of disabled renderers or of lower LOD levels.</summary>
    public class SceneExportMeshTests
    {
        private Scene _scene;

        [SetUp]
        public void SetUp() => _scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        [TearDown]
        public void TearDown() => EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        private static GameObject Cube(string name, Transform parent = null)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(parent, false);
            return go;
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
        public void DisabledRenderer_KeepsItsNodeIdAndChildren_ButNoMesh()
        {
            GameObject hidden = Cube("Hidden");
            Cube("Child", hidden.transform);
            var renderer = hidden.GetComponent<MeshRenderer>();
            Material material = renderer.sharedMaterial;
            renderer.enabled = false;
            Cube("Inactive").SetActive(false);

            Dictionary<string, JToken> nodes = Export();

            Assert.IsNull(nodes["Hidden"]["mesh"]);
            Assert.IsNotNull(nodes["Hidden"]["extras"]["objectId"]);
            Assert.IsNotNull(nodes["Child"]["mesh"]);
            Assert.IsNotNull(nodes["Inactive"]["mesh"], "inactive objects can be shown later, so they keep their mesh");
            Assert.AreSame(material, renderer.sharedMaterial, "the scene is left as it was");
        }

        [Test]
        public void LodGroup_ExportsOnlyLodZeroMeshes()
        {
            var tree = new GameObject("Tree");
            var group = tree.AddComponent<LODGroup>();
            var lod0 = Cube("Lod0", tree.transform).GetComponent<MeshRenderer>();
            var lod1 = Cube("Lod1", tree.transform).GetComponent<MeshRenderer>();
            var both = Cube("Both", tree.transform).GetComponent<MeshRenderer>();
            group.SetLODs(new[] { new LOD(0.6f, new Renderer[] { lod0, both }), new LOD(0.1f, new Renderer[] { lod1, both }) });

            Dictionary<string, JToken> nodes = Export();

            Assert.IsNotNull(nodes["Lod0"]["mesh"]);
            Assert.IsNotNull(nodes["Both"]["mesh"]);
            Assert.IsNull(nodes["Lod1"]["mesh"]);
            Assert.IsNotNull(nodes["Lod1"]["extras"]["objectId"]);
            Assert.AreEqual(1, lod1.sharedMaterials.Length);

            group.enabled = false; // Unity then draws every level
            Assert.IsNotNull(Export()["Lod1"]["mesh"]);
        }
    }
}
