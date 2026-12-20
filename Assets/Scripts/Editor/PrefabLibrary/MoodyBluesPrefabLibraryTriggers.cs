using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MoodyBlues.EditorTools
{
    /// <summary>
    /// The automatic Collect Prefabs triggers (the button is the manual one): entering Play, saving
    /// a scene, and the pre-build step. They only update a library that is already linked; they never
    /// modify or save a scene, and a failure only warns, so Play and the build are never blocked.
    /// See <see cref="MoodyBluesPrefabLibraryService"/>.
    /// </summary>
    [InitializeOnLoad]
    public static class MoodyBluesPrefabLibraryTriggers
    {
        static MoodyBluesPrefabLibraryTriggers()
        {
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
            EditorSceneManager.sceneSaved += OnSceneSaved;
        }

        private static void OnPlayModeChanged(PlayModeStateChange change)
        {
            // Before the scene reloads for Play, so the running game and its hash see the new list.
            if (change == PlayModeStateChange.ExitingEditMode) BeforePlay();
        }

        public static void BeforePlay()
        {
            try
            {
                MoodyBluesPrefabLibraryService.UpdateScenes(MoodyBluesPrefabLibraryService.OpenRecorderScenes(), "entering Play", exportFollows: false);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBlues: could not collect prefabs before Play - {ex.Message}");
            }
        }

        private static void OnSceneSaved(Scene scene)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) return;
            AfterSave(scene);
        }

        public static void AfterSave(Scene scene)
        {
            try
            {
                if (!scene.IsValid() || !scene.isLoaded) return;
                MoodyBluesPrefabLibraryService.UpdateScenes(new[] { scene }, "saving", exportFollows: false);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBlues: could not collect prefabs after saving '{scene.name}' - {ex.Message}");
            }
        }

        /// <summary>
        /// Updates every recorder scene of the next build, opened or not. Unopened scenes are read in
        /// a preview scene, so open scenes (and their unsaved changes) are never touched.
        /// </summary>
        public static void BeforeBuild()
        {
            List<string> paths = MoodyBluesSceneExport.FindRecorderScenesInBuild();
            var loaded = new List<Scene>();
            var previews = new List<Scene>();
            try
            {
                foreach (string path in paths)
                {
                    Scene open = default;
                    for (int i = 0; i < SceneManager.sceneCount; i++)
                    {
                        Scene s = SceneManager.GetSceneAt(i);
                        if (s.isLoaded && s.path == path) open = s;
                    }

                    if (open.IsValid())
                    {
                        loaded.Add(open);
                        continue;
                    }

                    try
                    {
                        Scene preview = EditorSceneManager.OpenPreviewScene(path);
                        previews.Add(preview);
                        loaded.Add(preview);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"MoodyBlues: could not read '{path}' to collect its prefabs - {ex.Message}");
                    }
                }

                MoodyBluesPrefabLibraryService.UpdateScenes(loaded, "before build", exportFollows: true);
            }
            finally
            {
                foreach (Scene preview in previews) EditorSceneManager.ClosePreviewScene(preview);
            }
        }
    }

    /// <summary>
    /// Runs before the build's scene export (<see cref="MoodyBluesBuildExport"/>, order 0), so the
    /// exported GLB and the scene hash already include the collected prefabs.
    /// </summary>
    internal sealed class MoodyBluesPrefabLibraryBuildStep : IPreprocessBuildWithReport
    {
        public int callbackOrder => -100;

        public void OnPreprocessBuild(BuildReport report)
        {
            try
            {
                MoodyBluesPrefabLibraryTriggers.BeforeBuild();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBlues: collecting prefabs before the build failed - {ex.Message}. The build continues.");
            }
        }
    }
}
