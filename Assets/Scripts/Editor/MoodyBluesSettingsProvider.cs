using System.IO;
using UnityEditor;
using UnityEngine;

namespace MoodyBlues.EditorTools
{
    /// <summary>
    /// Project Settings > MoodyBlues (also MoodyBlues > Settings...). Holds the two connection strings
    /// every project sets, with a Test Connection button, and the MoodyBlues tools as buttons.
    ///
    /// - The record connection string (<c>mbr_</c>) is saved in <see cref="MoodyBluesProjectSettings.AssetPath"/>,
    ///   which builds include through Resources. It can only start recordings, so it may be committed.
    /// - The upload connection string (<c>mbu_</c>) is saved in <see cref="MoodyBluesUploadKey.FilePath"/>
    ///   (UserSettings, outside version control) unless the <see cref="MoodyBluesUploadKey.EnvironmentVariable"/>
    ///   environment variable is set, which takes precedence. It never ships in a build.
    /// </summary>
    public static class MoodyBluesSettingsProvider
    {
        public const string SettingsPath = "Project/MoodyBlues";

        private static string _recordTestMessage;
        private static MessageType _recordTestType;
        private static string _uploadTestMessage;
        private static MessageType _uploadTestType;
        private static bool _testing;

        public static void Open() => SettingsService.OpenProjectSettings(SettingsPath);

        [SettingsProvider]
        public static SettingsProvider Create()
        {
            return new SettingsProvider(SettingsPath, SettingsScope.Project)
            {
                label = "MoodyBlues",
                guiHandler = _ => DrawGui(),
                keywords = new[] { "MoodyBlues", "connection", "record", "upload", "key", "server", "recording", "export" },
            };
        }

        /// <summary>The settings asset, created under Assets/Resources if it does not exist yet.</summary>
        public static MoodyBluesProjectSettings GetOrCreate()
        {
            MoodyBluesProjectSettings settings = MoodyBluesProjectSettings.Load();
            if (settings != null) return settings;

            string folder = Path.GetDirectoryName(MoodyBluesProjectSettings.AssetPath)!.Replace('\\', '/');
            if (!AssetDatabase.IsValidFolder(folder))
            {
                AssetDatabase.CreateFolder(Path.GetDirectoryName(folder)!.Replace('\\', '/'), Path.GetFileName(folder));
            }

            settings = ScriptableObject.CreateInstance<MoodyBluesProjectSettings>();
            AssetDatabase.CreateAsset(settings, MoodyBluesProjectSettings.AssetPath);
            AssetDatabase.SaveAssets();
            MoodyBluesProjectSettings.ClearCache();
            return settings;
        }

        private static void DrawGui()
        {
            DrawRecordConnection();
            DrawUploadConnection();
            DrawObjectRecording();

            EditorGUILayout.Space();
            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.FlexibleSpace();
                using (new EditorGUI.DisabledScope(_testing))
                {
                    if (GUILayout.Button(_testing ? "Testing..." : "Test Connection", GUILayout.Width(140)))
                    {
                        RunTests(report: false);
                    }
                }
            }

            if (!string.IsNullOrEmpty(_recordTestMessage)) EditorGUILayout.HelpBox("Record key: " + _recordTestMessage, _recordTestType);
            if (!string.IsNullOrEmpty(_uploadTestMessage)) EditorGUILayout.HelpBox("Upload key: " + _uploadTestMessage, _uploadTestType);

            EditorGUILayout.Space(12);
            EditorGUILayout.LabelField("Tools", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                "The same actions are in the MoodyBlues menu. Per-scene settings (recording mode, export, ranges) are on " +
                "each scene's optional config: Assets > Create > MoodyBlues > Scene Config.",
                EditorStyles.wordWrappedMiniLabel);

            // Deferred: these open dialogs and scenes, which must not happen inside a layout pass.
            ToolButton("Export This Scene", "Export the active scene and upload it, with the upload key, if the server lacks this version.", MoodyBluesMenu.ExportThisScene);
            ToolButton("Export All Scenes", "Every scene under Assets/ that has a MoodyBluesSessionManager.", MoodyBluesMenu.ExportAllScenes);
            ToolButton("Upload Pending Exports", "Upload exports that were saved but not uploaded yet (needs the upload key).", MoodyBluesMenu.UploadPendingExports);
            ToolButton("Validate Scenes", "List problems that would make a replay differ from the game.", MoodyBluesMenu.ValidateScenes);
        }

        private static void DrawRecordConnection()
        {
            MoodyBluesProjectSettings existing = MoodyBluesProjectSettings.Load();

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Record key (included in builds)", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                "Copy the record key (https://mbr_...@server) from your project's page in the MoodyBlues " +
                "dashboard and paste it here. It is set once for the whole Unity project and included in builds. " +
                "It can only start recordings, so it is fine to commit.",
                EditorStyles.wordWrappedMiniLabel);

            string current = existing != null ? existing.RecordConnectionString : "";
            EditorGUI.BeginChangeCheck();
            string edited = EditorGUILayout.TextField("Record key", current);
            if (EditorGUI.EndChangeCheck())
            {
                SaveRecord(edited.Trim());
                _recordTestMessage = null;
            }

            if (string.IsNullOrWhiteSpace(current))
            {
                EditorGUILayout.HelpBox(MoodyBluesProjectSettings.NotSetMessage + " Until then nothing is recorded.", MessageType.Warning);
            }
            else if (!MoodyBluesConnection.TryParse(current, MoodyBluesConnection.RecordKeyPrefix, out MoodyBluesConnection connection, out string error))
            {
                EditorGUILayout.HelpBox(error, MessageType.Error);
            }
            else
            {
                EditorGUILayout.LabelField("Server", connection.DisplayHost);
                EditorGUILayout.LabelField("Record key", ShortKey(connection.Key));
            }
        }

        private static void DrawObjectRecording()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Object recording", EditorStyles.boldLabel);

            bool consistent = MoodyBluesObjectHooksSetting.Consistent;
            EditorGUI.showMixedValue = !consistent;
            EditorGUI.BeginChangeCheck();
            bool enabled = EditorGUILayout.Toggle("Record object calls automatically", MoodyBluesObjectHooksSetting.Enabled);
            bool changed = EditorGUI.EndChangeCheck();
            EditorGUI.showMixedValue = false;
            if (changed) MoodyBluesObjectHooksSetting.Enabled = enabled;

            EditorGUILayout.LabelField(
                "Records Instantiate, Destroy, SetActive and SetParent in your scripts without changing them. Turning it off records " +
                "only direct MoodyBluesObjects calls. Changing it recompiles scripts.",
                EditorStyles.wordWrappedMiniLabel);

            if (!consistent)
            {
                EditorGUILayout.HelpBox("The build targets disagree. Toggling the setting applies it to all of them.", MessageType.Warning);
            }
        }

        private static void DrawUploadConnection()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Upload key (this machine only)", EditorStyles.boldLabel);
            EditorGUILayout.LabelField(
                "Scenes are uploaded from the Editor, in builds and by MoodyBlues > Upload Pending Exports, with the upload " +
                "key (https://mbu_...@server) from the same dashboard page. It is never part of a build.",
                EditorStyles.wordWrappedMiniLabel);

            bool fromEnvironment = MoodyBluesUploadKey.IsFromEnvironment;
            string stored = MoodyBluesUploadKey.ReadFile();

            EditorGUI.BeginChangeCheck();
            string edited = EditorGUILayout.PasswordField("Upload key", stored);
            if (EditorGUI.EndChangeCheck())
            {
                MoodyBluesUploadKey.WriteFile(edited);
                _uploadTestMessage = null;
            }

            EditorGUILayout.HelpBox(
                $"Stored in {Path.GetFullPath(MoodyBluesUploadKey.FilePath)}, which Unity's .gitignore keeps out of version control. " +
                "Do not commit this key or copy it into Assets/: anyone who has it can replace this project's scenes.",
                MessageType.Info);

            if (fromEnvironment)
            {
                EditorGUILayout.HelpBox(
                    $"The {MoodyBluesUploadKey.EnvironmentVariable} environment variable is set and overrides the value above.",
                    MessageType.Warning);
            }

            if (!MoodyBluesUploadKey.TryGetConnection(out MoodyBluesConnection connection, out string error))
            {
                bool unset = string.IsNullOrWhiteSpace(MoodyBluesUploadKey.Read());
                EditorGUILayout.HelpBox(unset ? MoodyBluesUploadKey.NotSetMessage : error, unset ? MessageType.Warning : MessageType.Error);
            }
            else
            {
                EditorGUILayout.LabelField("Server", connection.DisplayHost);
                EditorGUILayout.LabelField("Upload key", ShortKey(connection.Key));
            }
        }

        private static string ShortKey(string key) => key.Length > 10 ? key.Substring(0, 10) + "..." : key;

        private static void ToolButton(string label, string tooltip, System.Action action)
        {
            if (GUILayout.Button(new GUIContent(label, tooltip), GUILayout.Width(220)))
            {
                EditorApplication.delayCall += () => action();
            }
        }

        private static void SaveRecord(string connectionString)
        {
            MoodyBluesProjectSettings settings = GetOrCreate();
            var so = new SerializedObject(settings);
            so.FindProperty("recordConnectionString").stringValue = connectionString;
            so.ApplyModifiedPropertiesWithoutUndo();
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssetIfDirty(settings);
        }

        /// <summary>MoodyBlues > Test Connection: tests both keys and reports in a dialog.</summary>
        public static void TestConnectionAndReport() => RunTests(report: true);

        /// <summary>Tests the record key and the upload key (whichever are set), one after the other.</summary>
        private static async void RunTests(bool report)
        {
            _testing = true;
            _recordTestMessage = null;
            _uploadTestMessage = null;
            RepaintSettings();
            try
            {
                string recordMessage = await TestOne(
                    MoodyBluesProjectSettings.TryGetRecordConnection(out MoodyBluesConnection record, out string recordError),
                    record, recordError, MoodyBluesConnection.RecordKeyPrefix, isRecord: true);
                string uploadMessage = await TestOne(
                    MoodyBluesUploadKey.TryGetConnection(out MoodyBluesConnection upload, out string uploadError),
                    upload, uploadError, MoodyBluesConnection.UploadKeyPrefix, isRecord: false);

                if (report)
                {
                    EditorUtility.DisplayDialog("MoodyBlues", $"Record key: {recordMessage}\n\nUpload key: {uploadMessage}", "OK");
                }
            }
            finally
            {
                _testing = false;
                RepaintSettings();
            }
        }

        private static async System.Threading.Tasks.Task<string> TestOne(
            bool configured, MoodyBluesConnection connection, string notConfiguredError, string prefix, bool isRecord)
        {
            bool ok;
            string message;
            if (!configured)
            {
                ok = false;
                message = notConfiguredError;
            }
            else
            {
                (ok, message) = await MoodyBluesUploadClient.TestConnectionAsync(connection, prefix);
            }

            string label = isRecord ? "record key" : "upload key";
            if (ok) Debug.Log($"MoodyBlues: {label}: {message}");
            else Debug.LogWarning($"MoodyBlues: {label} test failed. {message}");

            if (isRecord)
            {
                _recordTestMessage = message;
                _recordTestType = ok ? MessageType.Info : MessageType.Error;
            }
            else
            {
                _uploadTestMessage = message;
                _uploadTestType = ok ? MessageType.Info : MessageType.Error;
            }
            return message;
        }

        private static void RepaintSettings()
        {
            foreach (EditorWindow window in Resources.FindObjectsOfTypeAll<EditorWindow>())
            {
                if (window.GetType().Name == "ProjectSettingsWindow") window.Repaint();
            }
        }
    }
}
