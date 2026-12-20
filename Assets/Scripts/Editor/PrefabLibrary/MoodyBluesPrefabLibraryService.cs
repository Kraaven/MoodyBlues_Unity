using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace MoodyBlues.EditorTools
{
    /// <summary>
    /// Keeps each recorder scene's <see cref="MoodyBluesPrefabLibrary"/> equal to what
    /// <see cref="MoodyBluesPrefabCollector"/> finds (Spec.md Section 6.6). Two ways in:
    ///
    /// - <see cref="CollectNow"/>, the Collect Prefabs button and menu item: creates and links the
    ///   library when the scene has none (Undo-able, marks the scene dirty, never saves it);
    /// - <see cref="UpdateLinked"/>, for the automatic triggers (entering Play, saving a scene,
    ///   pre-build): only ever rewrites an ALREADY linked asset. They never touch a scene, so a
    ///   scene without a library gets one warning, naming the fix, and nothing else.
    ///
    /// The asset is rewritten only when the list really changed, so version control sees no churn
    /// and the scene hash (which depends on the library) does not move needlessly.
    /// </summary>
    public static class MoodyBluesPrefabLibraryService
    {
        public const string Folder = "Assets/MoodyBlues/PrefabLibraries";

        public enum Outcome
        {
            NotRecorder,
            NoManager,
            NoLibrary,
            Unchanged,
            Changed,
            Failed,
        }

        public readonly struct Result
        {
            public readonly Outcome Outcome;
            public readonly MoodyBluesPrefabLibrary Library;
            public readonly int Added;
            public readonly int Removed;

            public Result(Outcome outcome, MoodyBluesPrefabLibrary library = null, int added = 0, int removed = 0)
            {
                Outcome = outcome;
                Library = library;
                Added = added;
                Removed = removed;
            }
        }

        // One warning per scene and problem per Editor session; the triggers run on every Play and Save.
        private static readonly HashSet<string> Warned = new();

        public static void ResetWarnings() => Warned.Clear();

        // ---- Scenes -----------------------------------------------------------------------------

        public static bool HasRecorder(Scene scene)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (root.GetComponentInChildren<MoodyBluesSessionManager>(includeInactive: true) != null) return true;
            }
            return false;
        }

        /// <summary>The scene's RuntimeManager: the one that hosts the library, else any.</summary>
        public static MoodyBluesRuntimeManager FindManager(Scene scene)
        {
            MoodyBluesRuntimeManager host = SceneWalk.FindLibraryHost(scene);
            if (host != null) return host;

            foreach (GameObject root in scene.GetRootGameObjects())
            {
                MoodyBluesRuntimeManager found = root.GetComponentInChildren<MoodyBluesRuntimeManager>(includeInactive: true);
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>Every loaded (not preview) scene that has a recorder.</summary>
        public static List<Scene> OpenRecorderScenes()
        {
            var result = new List<Scene>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded && HasRecorder(scene)) result.Add(scene);
            }
            return result;
        }

        /// <summary>The fresh collection for the scene, without what the library lists under Always Include.</summary>
        public static List<GameObject> CollectFor(Scene scene, MoodyBluesPrefabLibrary library)
        {
            return MoodyBluesPrefabCollector.Collect(scene, library != null ? library.AlwaysInclude : null);
        }

        public static bool SameSequence(IReadOnlyList<GameObject> a, IReadOnlyList<GameObject> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        // ---- Automatic triggers -----------------------------------------------------------------

        /// <summary>
        /// Brings the scene's already linked library up to date. Never modifies the scene and never
        /// creates a library; warns once if there is none. Never throws.
        /// </summary>
        public static Result UpdateLinked(Scene scene)
        {
            try
            {
                if (!HasRecorder(scene)) return new Result(Outcome.NotRecorder);

                MoodyBluesRuntimeManager manager = FindManager(scene);
                if (manager == null)
                {
                    WarnOnce(scene, "manager",
                        $"scene '{scene.name}' has a MoodyBluesSessionManager but no MoodyBluesRuntimeManager, so it has no prefab library " +
                        "and prefabs it spawns are not recorded. Add a MoodyBluesRuntimeManager and press Collect Prefabs.");
                    return new Result(Outcome.NoManager);
                }

                MoodyBluesPrefabLibrary library = manager.Library;
                if (library == null)
                {
                    WarnOnce(scene, "library",
                        $"scene '{scene.name}' has no prefab library, so prefabs it spawns are not recorded. " +
                        "Select its MoodyBluesRuntimeManager and press Collect Prefabs (or use MoodyBlues > Collect Prefabs).");
                    return new Result(Outcome.NoLibrary);
                }

                if (string.IsNullOrEmpty(AssetDatabase.GetAssetPath(library))) return new Result(Outcome.Failed);

                List<GameObject> fresh = CollectFor(scene, library);
                if (!Write(library, fresh, undo: false, out int added, out int removed))
                {
                    return new Result(Outcome.Unchanged, library);
                }
                return new Result(Outcome.Changed, library, added, removed);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"MoodyBlues: could not update the prefab library of scene '{scene.name}' - {ex.Message}");
                return new Result(Outcome.Failed);
            }
        }

        /// <summary>
        /// Updates several scenes, then warns if two of them share one library asset. Returns the
        /// per-scene results; logs one Info line per changed library.
        /// </summary>
        public static void UpdateScenes(IReadOnlyList<Scene> scenes, string trigger, bool exportFollows)
        {
            var users = new Dictionary<MoodyBluesPrefabLibrary, List<string>>();

            foreach (Scene scene in scenes)
            {
                Result result = UpdateLinked(scene);
                if (result.Library != null)
                {
                    if (!users.TryGetValue(result.Library, out List<string> names)) users[result.Library] = names = new List<string>();
                    names.Add(scene.name);
                }

                if (result.Outcome != Outcome.Changed) continue;

                string change = $"+{result.Added} / -{result.Removed} prefab(s)";
                Debug.Log(exportFollows
                    ? $"MoodyBlues: {trigger}: the prefab library of scene '{scene.name}' changed ({change}); it is exported with the build."
                    : $"MoodyBlues: {trigger}: the prefab library of scene '{scene.name}' changed ({change}). " +
                      "The scene now has a new version and needs export (MoodyBlues > Export This Scene).");
            }

            WarnShared(users);
        }

        private static void WarnShared(Dictionary<MoodyBluesPrefabLibrary, List<string>> users)
        {
            foreach (KeyValuePair<MoodyBluesPrefabLibrary, List<string>> pair in users)
            {
                if (pair.Value.Count < 2) continue;
                string key = "shared:" + AssetDatabase.GetAssetPath(pair.Key);
                if (!Warned.Add(key)) continue;
                Debug.LogWarning(
                    $"MoodyBlues: scenes {string.Join(", ", pair.Value)} share the prefab library '{AssetDatabase.GetAssetPath(pair.Key)}', " +
                    "so each one collects into the other's list. Give each scene its own library.");
            }
        }

        private static void WarnOnce(Scene scene, string kind, string message)
        {
            string key = kind + ":" + (string.IsNullOrEmpty(scene.path) ? scene.name : scene.path);
            if (Warned.Add(key)) Debug.LogWarning("MoodyBlues: " + message);
        }

        // ---- The button -------------------------------------------------------------------------

        /// <summary>
        /// Collect Prefabs for the manager's scene. Creates and links a library if there is none
        /// (Undo-able; marks the scene dirty, does not save it). Returns the library, or null if the
        /// manager is not in a scene.
        /// </summary>
        public static MoodyBluesPrefabLibrary CollectNow(MoodyBluesRuntimeManager manager)
        {
            if (manager == null || EditorUtility.IsPersistent(manager) || !manager.gameObject.scene.IsValid()) return null;

            Scene scene = manager.gameObject.scene;
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName("Collect Prefabs");
            int group = Undo.GetCurrentGroup();

            MoodyBluesPrefabLibrary library = manager.Library;
            if (library == null)
            {
                library = CreateLibraryAsset(scene);
                var serialized = new SerializedObject(manager);
                serialized.FindProperty("library").objectReferenceValue = library;
                serialized.ApplyModifiedProperties(); // records Undo
                EditorSceneManager.MarkSceneDirty(scene);
                Debug.Log($"MoodyBlues: created prefab library '{AssetDatabase.GetAssetPath(library)}' for scene '{scene.name}'. Save the scene to keep the link.");
            }

            List<GameObject> fresh = CollectFor(scene, library);
            if (Write(library, fresh, undo: true, out int added, out int removed))
            {
                Debug.Log($"MoodyBlues: collected {fresh.Count} prefab(s) for scene '{scene.name}' (+{added} / -{removed}). " +
                          "The scene now has a new version and needs export.");
            }
            else
            {
                Debug.Log($"MoodyBlues: scene '{scene.name}' already lists all {fresh.Count} prefab(s) it can spawn.");
            }

            Undo.CollapseUndoOperations(group);
            WarnIfShared(library);
            return library;
        }

        /// <summary>Collect Prefabs for a library without an open scene: finds the recorder scene that uses it.</summary>
        public static bool CollectForLibrary(MoodyBluesPrefabLibrary library)
        {
            List<string> users = FindScenesUsing(library);
            if (users.Count == 0) return false;

            if (users.Count > 1) WarnIfShared(library);

            string path = users[0];
            Scene open = default;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene s = SceneManager.GetSceneAt(i);
                if (s.isLoaded && s.path == path) open = s;
            }

            Scene scene = open.IsValid() ? open : EditorSceneManager.OpenPreviewScene(path);
            try
            {
                List<GameObject> fresh = CollectFor(scene, library);
                Undo.IncrementCurrentGroup();
                Undo.SetCurrentGroupName("Collect Prefabs");
                if (Write(library, fresh, undo: true, out int added, out int removed))
                {
                    Debug.Log($"MoodyBlues: collected {fresh.Count} prefab(s) for scene '{scene.name}' (+{added} / -{removed}). " +
                              "The scene now has a new version and needs export.");
                }
                else
                {
                    Debug.Log($"MoodyBlues: scene '{scene.name}' already lists all {fresh.Count} prefab(s) it can spawn.");
                }
            }
            finally
            {
                if (!open.IsValid()) EditorSceneManager.ClosePreviewScene(scene);
            }
            return true;
        }

        /// <summary>The project's recorder scenes that reference <paramref name="library"/>.</summary>
        public static List<string> FindScenesUsing(MoodyBluesPrefabLibrary library)
        {
            var result = new List<string>();
            string libraryPath = AssetDatabase.GetAssetPath(library);
            if (string.IsNullOrEmpty(libraryPath)) return result;

            foreach (string scenePath in MoodyBluesSceneExport.FindRecorderScenesInProject())
            {
                if (Array.IndexOf(AssetDatabase.GetDependencies(scenePath, recursive: true), libraryPath) >= 0) result.Add(scenePath);
            }
            return result;
        }

        private static void WarnIfShared(MoodyBluesPrefabLibrary library)
        {
            List<string> users = FindScenesUsing(library);
            if (users.Count < 2) return;

            var names = new List<string>();
            foreach (string path in users) names.Add(Path.GetFileNameWithoutExtension(path));
            var map = new Dictionary<MoodyBluesPrefabLibrary, List<string>> { [library] = names };
            WarnShared(map);
        }

        // ---- Library assets ---------------------------------------------------------------------

        private static MoodyBluesPrefabLibrary CreateLibraryAsset(Scene scene)
        {
            EnsureFolder(Folder);

            string name = string.IsNullOrEmpty(scene.name) ? "Untitled" : scene.name;
            string guid = AssetDatabase.AssetPathToGUID(scene.path);
            if (!string.IsNullOrEmpty(guid) && IsNameShared(name)) name = $"{name}_{guid.Substring(0, 8)}";

            // An unused library already here is this scene's own, left by an undone link: take it back
            // rather than piling up numbered copies.
            string path = $"{Folder}/{name}.asset";
            var existing = AssetDatabase.LoadAssetAtPath<MoodyBluesPrefabLibrary>(path);
            if (existing != null && FindScenesUsing(existing).Count == 0) return existing;

            path = AssetDatabase.GenerateUniqueAssetPath(path);
            var library = ScriptableObject.CreateInstance<MoodyBluesPrefabLibrary>();
            // Not registered with Undo: undoing would destroy the object but leave its file behind.
            AssetDatabase.CreateAsset(library, path);
            return library;
        }

        // Two scenes with the same file name in different folders would fight over one library asset.
        private static bool IsNameShared(string sceneName)
        {
            int count = 0;
            foreach (string guid in AssetDatabase.FindAssets($"{sceneName} t:Scene"))
            {
                if (Path.GetFileNameWithoutExtension(AssetDatabase.GUIDToAssetPath(guid)) == sceneName) count++;
            }
            return count > 1;
        }

        private static void EnsureFolder(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder)) return;
            string parent = Path.GetDirectoryName(folder)!.Replace('\\', '/');
            EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
        }

        /// <summary>
        /// Writes the collected list if it differs; returns whether it did. Saves just that asset.
        /// Goes through SerializedObject because the library's own setter is internal to the runtime assembly.
        /// </summary>
        public static bool Write(MoodyBluesPrefabLibrary library, List<GameObject> fresh, bool undo, out int added, out int removed)
        {
            added = removed = 0;

            IReadOnlyList<GameObject> current = library.Collected;
            if (SameSequence(current, fresh)) return false;

            var before = new HashSet<GameObject>(current);
            var after = new HashSet<GameObject>(fresh);
            foreach (GameObject prefab in fresh) if (!before.Contains(prefab)) added++;
            foreach (GameObject prefab in current) if (prefab != null && !after.Contains(prefab)) removed++;

            var serialized = new SerializedObject(library);
            SerializedProperty list = serialized.FindProperty("collected");
            list.arraySize = fresh.Count;
            for (int i = 0; i < fresh.Count; i++) list.GetArrayElementAtIndex(i).objectReferenceValue = fresh[i];

            if (undo) serialized.ApplyModifiedProperties();
            else serialized.ApplyModifiedPropertiesWithoutUndo();

            EditorUtility.SetDirty(library);
            AssetDatabase.SaveAssetIfDirty(library);
            return true;
        }

        // ---- Validate Scenes --------------------------------------------------------------------

        internal static class Validation
        {
            private static Dictionary<MoodyBluesPrefabLibrary, List<string>> _users;

            public static void Begin() => _users = new Dictionary<MoodyBluesPrefabLibrary, List<string>>();

            /// <summary>Checks one open scene; appends what is wrong to <paramref name="report"/>. Returns the problem count.</summary>
            public static int Check(Scene scene, StringBuilder report)
            {
                MoodyBluesRuntimeManager manager = FindManager(scene);
                if (manager == null) return 0;

                MoodyBluesPrefabLibrary library = manager.Library;
                if (library == null)
                {
                    report.AppendLine($"{scene.path}: no prefab library, so prefabs it spawns are not recorded. Press Collect Prefabs on its MoodyBluesRuntimeManager.");
                    return 1;
                }

                int issues = 0;
                if (HasNull(library.Collected) || HasNull(library.AlwaysInclude))
                {
                    report.AppendLine($"{scene.path}: prefab library '{AssetDatabase.GetAssetPath(library)}' has empty entries (a prefab was deleted?). Press Collect Prefabs and clear empty 'Always include' slots.");
                    issues++;
                }

                if (!SameSequence(library.Collected, CollectFor(scene, library)))
                {
                    report.AppendLine($"{scene.path}: prefab library '{AssetDatabase.GetAssetPath(library)}' is stale (the scene references different prefabs). Press Collect Prefabs, then export the scene.");
                    issues++;
                }

                if (_users != null)
                {
                    if (!_users.TryGetValue(library, out List<string> names)) _users[library] = names = new List<string>();
                    names.Add(scene.path);
                }
                return issues;
            }

            public static int End(StringBuilder report)
            {
                int issues = 0;
                if (_users != null)
                {
                    foreach (KeyValuePair<MoodyBluesPrefabLibrary, List<string>> pair in _users)
                    {
                        if (pair.Value.Count < 2) continue;
                        report.AppendLine($"Scenes {string.Join(", ", pair.Value)} share the prefab library '{AssetDatabase.GetAssetPath(pair.Key)}'. Give each scene its own.");
                        issues++;
                    }
                }
                _users = null;
                return issues;
            }

            private static bool HasNull(IReadOnlyList<GameObject> list)
            {
                foreach (GameObject go in list) if (go == null) return true;
                return false;
            }
        }
    }
}
