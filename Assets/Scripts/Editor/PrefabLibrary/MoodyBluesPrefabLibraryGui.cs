using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace MoodyBlues.EditorTools
{
    /// <summary>
    /// The prefab-library section shared by the MoodyBluesPrefabLibrary and MoodyBluesRuntimeManager
    /// inspectors: the collected list (visible, not editable; a click pings the prefab), the Collect
    /// Prefabs button, and the editable Always include list with its warnings.
    /// </summary>
    internal static class MoodyBluesPrefabLibraryGui
    {
        private static readonly GUIContent CollectedTitle = new(
            "Prefab Library (collected automatically)",
            "Prefabs this scene can spawn, found by Collect Prefabs. Read-only: change what the scene references, or use 'Always include'.");

        private static readonly GUIContent AlwaysTitle = new(
            "Always include",
            "Prefabs to keep in the library even though nothing in the scene references them (loaded by name or from a bundle).");

        /// <summary>The collected list, drawn disabled. Rows still ping the prefab on click.</summary>
        public static void DrawCollected(MoodyBluesPrefabLibrary library)
        {
            EditorGUILayout.LabelField(CollectedTitle, EditorStyles.boldLabel);

            IReadOnlyList<GameObject> collected = library.Collected;
            if (collected.Count == 0)
            {
                EditorGUILayout.HelpBox("No prefabs are referenced by this scene. Add any loaded from code to Always include.", MessageType.None);
                return;
            }

            float height = EditorGUIUtility.singleLineHeight + 2f;
            foreach (GameObject prefab in collected)
            {
                Rect row = GUILayoutUtility.GetRect(0f, height, GUILayout.ExpandWidth(true));
                if (prefab == null)
                {
                    using (new EditorGUI.DisabledScope(true)) EditorGUI.LabelField(row, "(missing prefab)");
                    continue;
                }

                string path = AssetDatabase.GetAssetPath(prefab);
                GUIContent content = EditorGUIUtility.ObjectContent(prefab, typeof(GameObject));
                content.tooltip = path;

                // Drawn disabled so it reads as read-only; the click is handled on the raw event, which
                // a disabled scope does not swallow.
                using (new EditorGUI.DisabledScope(true))
                {
                    var icon = new Rect(row.x, row.y, 18f, row.height);
                    if (content.image != null) GUI.DrawTexture(icon, content.image, ScaleMode.ScaleToFit);

                    var label = new Rect(row.x + 20f, row.y, Mathf.Max(60f, row.width * 0.35f), row.height);
                    GUI.Label(label, content.text, EditorStyles.label);

                    var pathRect = new Rect(label.xMax + 4f, row.y, row.xMax - label.xMax - 4f, row.height);
                    GUI.Label(pathRect, path, EditorStyles.miniLabel);
                }

                EditorGUIUtility.AddCursorRect(row, MouseCursor.Link);
                Event e = Event.current;
                if (e.type == EventType.MouseDown && e.button == 0 && row.Contains(e.mousePosition))
                {
                    EditorGUIUtility.PingObject(prefab);
                    e.Use();
                }
            }
        }

        /// <summary>The editable Always include list, with warnings for scene objects, empty slots and repeats.</summary>
        public static void DrawAlwaysInclude(SerializedObject library)
        {
            SerializedProperty list = library.FindProperty("alwaysInclude");
            EditorGUILayout.PropertyField(list, AlwaysTitle, includeChildren: true);

            if (library.isEditingMultipleObjects) return;

            string problems = Validate(list);
            if (problems.Length > 0) EditorGUILayout.HelpBox(problems, MessageType.Warning);
        }

        private static string Validate(SerializedProperty list)
        {
            var text = new StringBuilder();
            var seen = new HashSet<Object>();
            int empty = 0;

            for (int i = 0; i < list.arraySize; i++)
            {
                Object value = list.GetArrayElementAtIndex(i).objectReferenceValue;
                if (value == null) { empty++; continue; }

                if (!EditorUtility.IsPersistent(value)) text.AppendLine($"'{value.name}' is a scene object; use a prefab asset. Scene objects are lost in a build.");
                else if (!seen.Add(value)) text.AppendLine($"'{value.name}' is listed more than once.");
            }

            if (empty > 0) text.AppendLine($"{empty} empty slot(s); they are ignored.");
            return text.ToString().TrimEnd();
        }

        /// <summary>The Collect Prefabs button. Returns true if it was pressed.</summary>
        public static bool DrawCollectButton(bool enabled, string disabledReason)
        {
            if (!enabled && !string.IsNullOrEmpty(disabledReason)) EditorGUILayout.HelpBox(disabledReason, MessageType.Info);

            bool pressed;
            using (new EditorGUI.DisabledScope(!enabled))
            {
                pressed = GUILayout.Button(new GUIContent("Collect Prefabs",
                    "Finds the prefabs this scene references and writes them into the library. Also runs on Play, scene save and build."));
            }
            return pressed;
        }
    }

    /// <summary>Inspector for a prefab library asset. See <see cref="MoodyBluesPrefabLibraryGui"/>.</summary>
    [CustomEditor(typeof(MoodyBluesPrefabLibrary))]
    [CanEditMultipleObjects]
    internal sealed class MoodyBluesPrefabLibraryEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();

            if (targets.Length == 1)
            {
                var library = (MoodyBluesPrefabLibrary)target;
                MoodyBluesPrefabLibraryGui.DrawCollected(library);
                EditorGUILayout.Space(4);

                bool free = !Application.isPlaying;
                if (MoodyBluesPrefabLibraryGui.DrawCollectButton(free, free ? null : "Not available in Play mode."))
                {
                    if (!MoodyBluesPrefabLibraryService.CollectForLibrary(library))
                    {
                        Debug.LogWarning($"MoodyBlues: no recorder scene uses '{AssetDatabase.GetAssetPath(library)}'. " +
                                         "Select the RuntimeManager in a scene and press Collect Prefabs there.");
                    }
                    GUIUtility.ExitGUI();
                }
            }
            else
            {
                EditorGUILayout.HelpBox("Select a single library to see its collected prefabs.", MessageType.None);
            }

            EditorGUILayout.Space(6);
            MoodyBluesPrefabLibraryGui.DrawAlwaysInclude(serializedObject);

            serializedObject.ApplyModifiedProperties();
        }
    }

    /// <summary>
    /// Inspector for <see cref="MoodyBluesRuntimeManager"/>: the library link, then the same library
    /// section as the library asset's own inspector.
    /// </summary>
    [CustomEditor(typeof(MoodyBluesRuntimeManager))]
    [CanEditMultipleObjects]
    internal sealed class MoodyBluesRuntimeManagerEditor : Editor
    {
        private SerializedObject _libraryObject;
        private Object _libraryOf;

        public override void OnInspectorGUI()
        {
            serializedObject.Update();

            EditorGUILayout.PropertyField(serializedObject.FindProperty("library"), new GUIContent("Prefab library",
                "The prefabs this scene can spawn while recording. One library asset per scene."));
            EditorGUILayout.Space(4);

            if (targets.Length > 1)
            {
                EditorGUILayout.HelpBox("Select a single RuntimeManager to see and collect its prefab library.", MessageType.None);
                serializedObject.ApplyModifiedProperties();
                return;
            }

            var manager = (MoodyBluesRuntimeManager)target;
            serializedObject.ApplyModifiedProperties();
            MoodyBluesPrefabLibrary library = manager.Library;

            if (library != null)
            {
                MoodyBluesPrefabLibraryGui.DrawCollected(library);
                EditorGUILayout.Space(4);
            }
            else
            {
                EditorGUILayout.HelpBox(
                    "This scene has no prefab library, so prefabs it spawns are not recorded. Press Collect Prefabs to create one.",
                    MessageType.Warning);
            }

            bool inScene = !EditorUtility.IsPersistent(manager) && manager.gameObject.scene.IsValid();
            bool canCollect = inScene && !Application.isPlaying;
            string reason = !inScene ? "Open the scene that holds this RuntimeManager to collect." : Application.isPlaying ? "Not available in Play mode." : null;

            if (MoodyBluesPrefabLibraryGui.DrawCollectButton(canCollect, reason))
            {
                MoodyBluesPrefabLibraryService.CollectNow(manager);
                GUIUtility.ExitGUI();
            }

            if (library != null)
            {
                EditorGUILayout.Space(6);
                if (_libraryObject == null || _libraryOf != library)
                {
                    _libraryObject = new SerializedObject(library);
                    _libraryOf = library;
                }

                _libraryObject.Update();
                MoodyBluesPrefabLibraryGui.DrawAlwaysInclude(_libraryObject);
                _libraryObject.ApplyModifiedProperties();
            }
        }
    }
}
