using System.Collections.Generic;
using MoodyBlues.EditorTools;
using NUnit.Framework;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MoodyBlues.Tests
{
    public class MoodyBluesSettingsTextTests
    {
        private const string Server = "https://example.test";

        /// <summary>A state in which everything is fine: both keys work, the scene is recorded and uploaded.</summary>
        private static SettingsState Ready()
        {
            var s = new SettingsState { ProjectRoot = "/work/game", SceneName = "Level", SceneSaved = true, HasRecorder = true, SceneUpload = SceneUploadState.Uploaded };
            Work(s.Record, "Demo");
            Work(s.Upload, "Demo");
            return s;
        }

        private static void Work(KeyState key, string project)
        {
            key.IsSet = true;
            key.Host = "example.test";
            key.ServerUrl = Server;
            key.Test = KeyTestStatus.Works;
            key.ProjectName = project;
        }

        private static void Unset(KeyState key)
        {
            key.IsSet = false;
            key.Host = key.ServerUrl = key.ProjectName = null;
            key.Test = KeyTestStatus.NotTested;
        }

        [Test]
        public void Header_AllGood_IsReady()
        {
            StatusLine line = MoodyBluesSettingsText.Header(Ready());
            Assert.AreEqual(StatusLevel.Ready, line.Level);
            Assert.AreEqual("Ready to record", line.Text);
        }

        [Test]
        public void Header_NoKeys_ComesFirst()
        {
            SettingsState s = Ready();
            Unset(s.Record);
            Unset(s.Upload);
            s.HasRecorder = false;
            StatusLine line = MoodyBluesSettingsText.Header(s);
            Assert.AreEqual(StatusLevel.Problem, line.Level);
            StringAssert.Contains("Add your keys", line.Text);
        }

        [Test]
        public void Header_RecordKeyMissing()
        {
            SettingsState s = Ready();
            Unset(s.Record);
            StringAssert.Contains("Record key missing", MoodyBluesSettingsText.Header(s).Text);
        }

        [Test]
        public void Header_RejectedKey_SaysWhich()
        {
            SettingsState s = Ready();
            s.Upload.Test = KeyTestStatus.Rejected;
            StatusLine line = MoodyBluesSettingsText.Header(s);
            Assert.AreEqual(StatusLevel.Problem, line.Level);
            Assert.AreEqual("Upload key rejected", line.Text);

            s.Record.Test = KeyTestStatus.Rejected;
            Assert.AreEqual("Record key rejected", MoodyBluesSettingsText.Header(s).Text);
        }

        [Test]
        public void Header_KeyThatDoesNotParse_SaysWhich()
        {
            SettingsState s = Ready();
            s.Upload.ParseError = "wrong";
            Assert.AreEqual("Upload key is not valid", MoodyBluesSettingsText.Header(s).Text);
        }

        [Test]
        public void Header_ServerDown()
        {
            SettingsState s = Ready();
            s.Record.Test = KeyTestStatus.Unreachable;
            Assert.AreEqual("Server not reachable", MoodyBluesSettingsText.Header(s).Text);
        }

        [Test]
        public void Header_KeysOfDifferentProjects_IsAProblemWithTheNamesInTheDetail()
        {
            SettingsState s = Ready();
            s.Upload.ProjectName = "Other";
            StatusLine line = MoodyBluesSettingsText.Header(s);
            Assert.AreEqual(StatusLevel.Problem, line.Level);
            StringAssert.Contains("different projects", line.Text);
            StringAssert.Contains("Other", MoodyBluesSettingsText.KeyDetail(s.Upload, s));
            StringAssert.Contains("Demo", MoodyBluesSettingsText.KeyDetail(s.Record, s));
        }

        [Test]
        public void Header_KeysOnDifferentServers_IsAProblem()
        {
            SettingsState s = Ready();
            s.Upload.ServerUrl = "https://other.test";
            StringAssert.Contains("different servers", MoodyBluesSettingsText.Header(s).Text);
        }

        [Test]
        public void Header_WhileTesting_IsPendingNotReady()
        {
            SettingsState s = Ready();
            s.Record.Test = KeyTestStatus.Testing;
            StatusLine line = MoodyBluesSettingsText.Header(s);
            Assert.AreEqual(StatusLevel.Attention, line.Level);
            StringAssert.Contains("Testing", line.Text);
        }

        [Test]
        public void Header_RejectedWinsOverTesting()
        {
            SettingsState s = Ready();
            s.Record.Test = KeyTestStatus.Testing;
            s.Upload.Test = KeyTestStatus.Rejected;
            Assert.AreEqual("Upload key rejected", MoodyBluesSettingsText.Header(s).Text);
        }

        [Test]
        public void Header_RecordOnly_CanRecordButNotUpload()
        {
            SettingsState s = Ready();
            Unset(s.Upload);
            s.HasRecorder = false;
            Assert.AreEqual("Can record. Scenes cannot be uploaded yet.", MoodyBluesSettingsText.Header(s).Text);
        }

        [Test]
        public void Header_SceneWithoutRecorder()
        {
            SettingsState s = Ready();
            s.HasRecorder = false;
            StringAssert.Contains("no recorder", MoodyBluesSettingsText.Header(s).Text);
        }

        [Test]
        public void Header_SceneNotUploaded_AndChangedSinceSave()
        {
            SettingsState s = Ready();
            s.SceneUpload = SceneUploadState.NotUploaded;
            StringAssert.Contains("not uploaded", MoodyBluesSettingsText.Header(s).Text);

            s.SceneUpload = SceneUploadState.ChangedSinceSave;
            StringAssert.Contains("changed since it was saved", MoodyBluesSettingsText.Header(s).Text);
        }

        [Test]
        public void Header_UploadStateNotKnown_DoesNotBlockReady()
        {
            SettingsState s = Ready();
            s.SceneUpload = SceneUploadState.NotChecked;
            Assert.AreEqual(StatusLevel.Ready, MoodyBluesSettingsText.Header(s).Level);
        }

        [Test]
        public void Mask_NeverContainsAnyCharacterOfTheKey()
        {
            // The mask is decided by the kind and whether the key parses, so there is no key text to leak.
            const string secret = "mbr_SECRETSECRETSECRET123";
            foreach (string prefix in new[] { MoodyBluesConnection.RecordKeyPrefix, MoodyBluesConnection.UploadKeyPrefix })
            {
                var key = new KeyState { Prefix = prefix, IsSet = true, Host = secret, ProjectName = secret, Reason = secret };
                string mask = MoodyBluesSettingsText.Mask(key);
                Assert.AreEqual(prefix + MoodyBluesSettingsText.MaskDots, mask);
                StringAssert.DoesNotContain("SECRET", mask);
                StringAssert.DoesNotContain("123", mask);

                key.ParseError = "bad";
                Assert.AreEqual(MoodyBluesSettingsText.MaskDots, MoodyBluesSettingsText.Mask(key));
            }
            Assert.AreEqual("Not set", MoodyBluesSettingsText.Mask(new KeyState { Prefix = "mbr_" }));
        }

        [Test]
        public void Replace_IsDisabledWithAReason_WhenTheKeyComesFromTheEnvironment()
        {
            var key = new KeyState { Prefix = "mbr_", IsSet = true, FromEnvironment = true };
            string reason = MoodyBluesSettingsText.ReplaceDisabledReason(key, MoodyBluesEnvFile.RecordKeyName);
            StringAssert.Contains(MoodyBluesEnvFile.RecordKeyName, reason);
            Assert.IsNull(MoodyBluesSettingsText.ReplaceDisabledReason(new KeyState { Prefix = "mbr_", IsSet = true }, "X"));
            Assert.AreEqual("Replace", MoodyBluesSettingsText.ReplaceLabel(key));
            Assert.AreEqual("Add", MoodyBluesSettingsText.ReplaceLabel(new KeyState { Prefix = "mbr_" }));
        }

        [Test]
        public void SavedIn_BeforeTheFileExists_AndAfter()
        {
            SettingsState s = Ready();
            Assert.AreEqual("Will be saved in ./.env", MoodyBluesSettingsText.SavedIn(s));

            s.EnvFilePath = "/work/game/.env";
            Assert.AreEqual("Saved in ./.env", MoodyBluesSettingsText.SavedIn(s));

            s.EnvFilePath = "/work/.env";
            Assert.AreEqual("Saved in /work/.env", MoodyBluesSettingsText.SavedIn(s));
        }

        [Test]
        public void GitStatus_NamesIgnoredNotIgnoredAndTracked()
        {
            SettingsState s = Ready();
            s.EnvFilePath = "/work/game/.env";
            s.Git = GitIgnoreState.Ignored;
            StringAssert.Contains("ignored by git", MoodyBluesSettingsText.GitStatus(s));
            Assert.IsFalse(MoodyBluesSettingsText.GitIsProblem(s));

            s.Git = GitIgnoreState.Tracked;
            StringAssert.Contains("tracked by git", MoodyBluesSettingsText.GitStatus(s));
            Assert.IsTrue(MoodyBluesSettingsText.GitIsProblem(s));

            s.Git = GitIgnoreState.NotIgnored;
            StringAssert.Contains("not ignored", MoodyBluesSettingsText.GitStatus(s));

            s.EnvFilePath = null;
            Assert.AreEqual("", MoodyBluesSettingsText.GitStatus(s));
        }

        [Test]
        public void UploadButton_SaysWhyItIsDisabled()
        {
            SettingsState s = Ready();
            Assert.IsNull(MoodyBluesSettingsText.UploadDisabledReason(s));

            s.SceneSaved = false;
            StringAssert.Contains("Save the scene", MoodyBluesSettingsText.UploadDisabledReason(s));

            s.HasRecorder = false;
            StringAssert.Contains("no recorder", MoodyBluesSettingsText.UploadDisabledReason(s));

            s = Ready();
            Unset(s.Upload);
            StringAssert.Contains("upload key", MoodyBluesSettingsText.UploadDisabledReason(s));

            s = Ready();
            s.Upload.Test = KeyTestStatus.Rejected;
            StringAssert.Contains("rejected", MoodyBluesSettingsText.UploadDisabledReason(s));
        }

        [Test]
        public void CheckButton_IsOnlyOfferedWhenTheStateIsUnknownAndAskable()
        {
            SettingsState s = Ready();
            s.SceneUpload = SceneUploadState.NotChecked;
            Assert.IsTrue(MoodyBluesSettingsText.CanCheck(s));
            s.SceneUpload = SceneUploadState.Uploaded;
            Assert.IsFalse(MoodyBluesSettingsText.CanCheck(s));
            s.SceneUpload = SceneUploadState.NotChecked;
            s.Upload.Test = KeyTestStatus.Rejected;
            Assert.IsFalse(MoodyBluesSettingsText.CanCheck(s));
        }

        [Test]
        public void UploadStatus_CoversEveryState()
        {
            SettingsState s = Ready();
            var seen = new HashSet<string>();
            foreach (SceneUploadState state in System.Enum.GetValues(typeof(SceneUploadState)))
            {
                s.SceneUpload = state;
                seen.Add(MoodyBluesSettingsText.UploadStatus(s));
            }
            Assert.AreEqual(5, seen.Count);
        }

        [Test]
        public void SceneHash_OfAnOpenScene_IsTheSameWhetherTheLibraryIsVirtualOrBuilt()
        {
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            try
            {
                MoodyBluesSceneSetup.SetUp(scene);
                MoodyBluesRuntimeManager runtime = Object.FindAnyObjectByType<MoodyBluesRuntimeManager>();

                var virtualWalk = new List<SceneWalk.Node>();
                SceneWalk.Collect(scene, virtualWalk, runtime.transform, runtime.Prefabs);

                GameObject library = MoodyBluesRuntimeManager.BuildTemplateLibrary(runtime.transform, runtime.Prefabs);
                var realWalk = new List<SceneWalk.Node>();
                SceneWalk.Collect(scene, realWalk);
                Object.DestroyImmediate(library);

                Assert.AreEqual(
                    MoodyBluesSceneExport.ComputeSceneHash(scene, realWalk),
                    MoodyBluesSceneExport.ComputeSceneHash(scene, virtualWalk));
            }
            finally
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            }
        }
    }
}
