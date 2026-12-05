using System.Collections.Generic;
using GLTF.Schema;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityGLTF;
using UnityGLTF.Plugins;

namespace MoodyBlues
{
    /// <summary>
    /// Exports a scene to an in-memory, self-contained .glb (see Spec.md Section 13.3). Editor only
    /// in practice: the build-time export and the MoodyBlues menu call it; a running game never
    /// exports its scene.
    ///
    /// Exactly the transforms in the ObjectID map are exported, each carrying its ObjectID in
    /// node.extras (see <see cref="ObjectIdExportPlugin"/>). Anything else in the scene -- objects
    /// spawned after the walk, EditorOnly objects, the scene-identity holder -- is left out.
    /// Nodes with a Camera also carry extras.camera = { index, tag } (see ExportJob.BuildCameraIndices).
    ///
    /// The scene's lighting travels with it so a viewer can reproduce the game's look: per-node
    /// static / lightmap / lightBake extras, and the MOODYBLUES_scene root extension with ambient,
    /// fog, sky, sun, post-processing and the RGBM lightmap textures (see <see cref="SceneLookExporter"/>).
    ///
    /// Note on mesh compression: UnityGLTF's KHR_draco_mesh_compression support is import-only, so
    /// MoodyBluesUploadClient gzips the upload instead.
    /// </summary>
    public static class SceneGltfExporter
    {
        /// <summary>The export in progress, read by ObjectIdExportPlugin. Main thread only.</summary>
        internal static ExportJob Current { get; private set; }

        /// <summary>Exports <paramref name="ids"/>' transforms as they are in the open scene. Throws if UnityGLTF fails.</summary>
        public static byte[] Export(Scene scene, IReadOnlyDictionary<Transform, ushort> ids)
        {
            var settings = ScriptableObject.CreateInstance<GLTFSettings>();
            settings.ExportDisabledGameObjects = true; // Inactive objects (and the template library) are part of the scene.
            settings.UseMainCameraVisibility = false;  // Every tracked object, whatever the camera's culling mask.
            settings.ExportAnimations = false;         // Replays drive transforms from the recording.
            EnsureObjectIdPlugin(settings);

            var job = new ExportJob(scene, ids);
            Current = job;
            try
            {
                var exporter = new GLTFSceneExporter(CollectExportRoots(scene, ids), new ExportContext(settings));
                byte[] glb = exporter.SaveGLBToByteArray(scene.name);

                return glb;
            }
            finally
            {
                Current = null;
                job.DestroyTemporaryTextures();
                DestroySettings(settings);
            }
        }

        private static void EnsureObjectIdPlugin(GLTFSettings settings)
        {
            // UnityGLTF registers every GLTFExportPlugin type it finds on new settings, so the
            // plugin is normally there already; this covers a Player where discovery missed it.
            settings.ExportPlugins ??= new List<GLTFExportPlugin>();
            ObjectIdExportPlugin plugin = null;
            foreach (GLTFExportPlugin p in settings.ExportPlugins)
            {
                if (p is ObjectIdExportPlugin found) plugin = found;
            }

            if (plugin == null)
            {
                plugin = ScriptableObject.CreateInstance<ObjectIdExportPlugin>();
                settings.ExportPlugins.Add(plugin);
            }

            plugin.Enabled = true;
        }

        private static void DestroySettings(GLTFSettings settings)
        {
            if (settings == null) return;

            if (settings.ExportPlugins != null)
            {
                foreach (GLTFExportPlugin p in settings.ExportPlugins) DestroyObject(p);
            }
            if (settings.ImportPlugins != null)
            {
                foreach (GLTFImportPlugin p in settings.ImportPlugins) DestroyObject(p);
            }
            DestroyObject(settings);
        }

        private static void DestroyObject(Object o)
        {
            if (o == null) return;
            if (Application.isPlaying) Object.Destroy(o);
            else Object.DestroyImmediate(o);
        }

        /// <summary>The scene's roots that carry an ObjectID, in scene order.</summary>
        private static Transform[] CollectExportRoots(Scene scene, IReadOnlyDictionary<Transform, ushort> ids)
        {
            GameObject[] roots = scene.GetRootGameObjects();
            var result = new List<Transform>(roots.Length);

            foreach (GameObject root in roots)
            {
                if (ids.ContainsKey(root.transform)) result.Add(root.transform);
            }

            return result.ToArray();
        }

        /// <summary>State of one export, consulted by ObjectIdExportPlugin's callbacks.</summary>
        internal sealed class ExportJob
        {
            private readonly Scene _scene;
            private readonly IReadOnlyDictionary<Transform, ushort> _ids;
            private readonly Dictionary<Transform, int> _cameraIndices;
            private readonly List<Texture2D> _temporaryTextures = new();

            public ExportJob(Scene scene, IReadOnlyDictionary<Transform, ushort> ids)
            {
                _scene = scene;
                _ids = ids;
                _cameraIndices = BuildCameraIndices(ids);
            }

            /// <summary>
            /// Numbers every exported camera, 0-based and dense: MainCamera-tagged cameras first, then
            /// by <see cref="Camera.depth"/> ascending, then by ObjectID ascending. Done up front
            /// because AfterNodeExport sees one node at a time.
            /// </summary>
            private static Dictionary<Transform, int> BuildCameraIndices(IReadOnlyDictionary<Transform, ushort> ids)
            {
                var cameras = new List<(Transform Transform, bool IsMain, float Depth, ushort Id)>();
                foreach (KeyValuePair<Transform, ushort> pair in ids)
                {
                    if (pair.Key == null || !pair.Key.TryGetComponent(out Camera camera)) continue;
                    cameras.Add((pair.Key, pair.Key.CompareTag("MainCamera"), camera.depth, pair.Value));
                }

                cameras.Sort((a, b) =>
                {
                    if (a.IsMain != b.IsMain) return a.IsMain ? -1 : 1;
                    int byDepth = a.Depth.CompareTo(b.Depth);
                    return byDepth != 0 ? byDepth : a.Id.CompareTo(b.Id);
                });

                var indices = new Dictionary<Transform, int>(cameras.Count);
                for (int i = 0; i < cameras.Count; i++) indices[cameras[i].Transform] = i;
                return indices;
            }

            public bool ShouldExport(Transform t) => t != null && _ids.ContainsKey(t);

            /// <summary>Adds the MOODYBLUES_scene extension and its lightmap textures to the glTF root.</summary>
            public void AfterSceneExport(GLTFSceneExporter exporter, GLTFRoot root)
            {
                SceneLookExporter.AddToRoot(exporter, root, _scene, _ids, _temporaryTextures);
            }

            /// <summary>Frees the RGBM lightmap copies; their bytes are already in the GLB.</summary>
            public void DestroyTemporaryTextures()
            {
                foreach (Texture2D texture in _temporaryTextures) DestroyObject(texture);
                _temporaryTextures.Clear();
            }

            /// <summary>
            /// Writes node.extras: objectId, plus isHidden and invertLook when set, plus camera
            /// { index, tag } when the transform has a Camera, plus the lighting extras (static,
            /// lightmap, lightBake; see <see cref="SceneLookExporter.AddNodeExtras"/>).
            /// </summary>
            public void AfterNodeExport(Transform t, Node node)
            {
                if (!_ids.TryGetValue(t, out ushort objectId)) return;

                // UnityGLTF turns the rotation of every Camera or Light node by 180 degrees about Y,
                // enabled or not and whether or not the light is itself exported, so a receiver
                // cannot infer it from the GLB. The backend needs the flag to convert streamed
                // rotations (raw Unity local rotations) into the exported node's space.
                bool invertLook = HasInvertedLook(t);

                // activeSelf rather than activeInHierarchy on purpose: glTF consumers propagate a
                // hidden node to its descendants, so flagging only the inactive object reproduces
                // activeInHierarchy for the whole subtree.
                bool activeSelf = t.gameObject.activeSelf;

                var extras = new JObject { ["objectId"] = objectId };
                if (!activeSelf) extras["isHidden"] = true;
                if (invertLook) extras["invertLook"] = true;
                if (_cameraIndices.TryGetValue(t, out int cameraIndex))
                {
                    extras["camera"] = new JObject { ["index"] = cameraIndex, ["tag"] = t.gameObject.tag };
                }
                SceneLookExporter.AddNodeExtras(t, extras);
                node.Extras = extras;
            }

            private static bool HasInvertedLook(Transform t) =>
                t.GetComponent<Camera>() != null || t.GetComponent<Light>() != null;
        }
    }
}
