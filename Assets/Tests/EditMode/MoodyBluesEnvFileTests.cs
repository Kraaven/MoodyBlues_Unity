using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using MoodyBlues.EditorCore;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace MoodyBlues.Tests
{
    /// <summary>The .env code, always on temporary folders and fake keys: never the project's real .env.</summary>
    public class MoodyBluesEnvFileTests
    {
        private const string Record = MoodyBluesEnvFile.RecordKeyName;
        private const string Upload = MoodyBluesEnvFile.UploadKeyName;

        private string _root;
        private string _home;
        private string _project;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "mb-env-" + Guid.NewGuid().ToString("N"));
            _home = Path.Combine(_root, "home");
            _project = Path.Combine(_home, "work", "game");
            Directory.CreateDirectory(_project);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        private static string NoEnv(string _) => null;

        private string Make(string folder, string name, string text)
        {
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, name);
            File.WriteAllText(path, text);
            return path;
        }

        // ---- Lookup ----

        [Test]
        public void Find_UsesTheNearestEnv_ProjectFolderBeforeParents()
        {
            Make(Path.Combine(_home, "work"), ".env", "A=1\n");
            string near = Make(_project, ".env", "A=2\n");
            Assert.AreEqual(near, MoodyBluesEnvFile.Find(_project, _home));
        }

        [Test]
        public void Find_WalksUpToAParentFolder()
        {
            string parent = Make(Path.Combine(_home, "work"), ".env", "A=1\n");
            Assert.AreEqual(parent, MoodyBluesEnvFile.Find(_project, _home));
        }

        [Test]
        public void Find_StopsBeforeTheHomeFolder_SoItsEnvIsNeverRead()
        {
            Make(_home, ".env", MoodyBluesEnvFile.RecordKeyName + "=https://mbr_home@localhost\n");
            Assert.IsNull(MoodyBluesEnvFile.Find(_project, _home));
            Assert.AreEqual("", MoodyBluesEnvFile.Read(Record, _project, _home, NoEnv));
        }

        [Test]
        public void Find_NeverLooksAboveTheHomeFolder()
        {
            Make(_root, ".env", "A=1\n");
            Assert.IsNull(MoodyBluesEnvFile.Find(_project, _home));
        }

        [Test]
        public void Write_WithNoEnv_CreatesOneInTheProjectFolder_NotInAParent()
        {
            MoodyBluesEnvFile.WriteResult result = MoodyBluesEnvFile.Write(Record, "https://mbr_x@localhost", _project, _home);
            Assert.AreEqual(Path.Combine(_project, ".env"), result.Path);
            Assert.IsTrue(result.Created);
            Assert.AreEqual("MOODYBLUES_RECORD_KEY=https://mbr_x@localhost\n", File.ReadAllText(result.Path));
        }

        [Test]
        public void Write_NeverWritesInTheHomeFolder()
        {
            MoodyBluesEnvFile.WriteResult result = MoodyBluesEnvFile.Write(Record, "https://mbr_x@localhost", _home, _home);
            Assert.IsFalse(File.Exists(Path.Combine(_home, ".env")));
            Assert.IsNotEmpty(result.Warnings);
        }

        [Test]
        public void Write_UsesTheFoundEnv_ForBothKeys()
        {
            string parent = Make(Path.Combine(_home, "work"), ".env", "");
            MoodyBluesEnvFile.Write(Record, "https://mbr_x@localhost", _project, _home);
            MoodyBluesEnvFile.Write(Upload, "https://mbu_y@localhost", _project, _home);
            Assert.IsFalse(File.Exists(Path.Combine(_project, ".env")));
            Assert.AreEqual("https://mbr_x@localhost", MoodyBluesEnvFile.Read(Record, _project, _home, NoEnv));
            Assert.AreEqual("https://mbu_y@localhost", MoodyBluesEnvFile.Read(Upload, _project, _home, NoEnv));
            Assert.IsTrue(File.ReadAllText(parent).Contains(Upload));
        }

        // ---- Environment override ----

        [Test]
        public void Environment_WinsOverTheFile_ForBothKeys()
        {
            Make(_project, ".env", "MOODYBLUES_RECORD_KEY=https://mbr_file@localhost\nMOODYBLUES_UPLOAD_KEY=https://mbu_file@localhost\n");
            string Env(string n) => n == Record ? "https://mbr_env@localhost" : n == Upload ? " https://mbu_env@localhost " : null;
            Assert.AreEqual("https://mbr_env@localhost", MoodyBluesEnvFile.Read(Record, _project, _home, Env));
            Assert.AreEqual("https://mbu_env@localhost", MoodyBluesEnvFile.Read(Upload, _project, _home, Env));
            Assert.AreEqual("https://mbr_file@localhost", MoodyBluesEnvFile.Read(Record, _project, _home, NoEnv));
        }

        // ---- Parsing ----

        [TestCase("MOODYBLUES_RECORD_KEY=v", "v")]
        [TestCase("  MOODYBLUES_RECORD_KEY = v  ", "v")]
        [TestCase("export MOODYBLUES_RECORD_KEY=v", "v")]
        [TestCase("export   MOODYBLUES_RECORD_KEY = \"v\"", "v")]
        [TestCase("MOODYBLUES_RECORD_KEY='v w'", "v w")]
        [TestCase("MOODYBLUES_RECORD_KEY=\"a # b\" # note", "a # b")]
        [TestCase("MOODYBLUES_RECORD_KEY=v # note", "v")]
        [TestCase("MOODYBLUES_RECORD_KEY=https://mbr_a@h/#x", "https://mbr_a@h/#x")]
        [TestCase("MOODYBLUES_RECORD_KEY=", "")]
        [TestCase("MOODYBLUES_RECORD_KEY=\"a \\\"b\\\"\"", "a \"b\"")]
        public void Parse_IsTolerant(string line, string expected)
        {
            Assert.AreEqual(expected, MoodyBluesEnvFile.ParseValue("# first\n\nOTHER=1\n" + line + "\r\n", Record));
        }

        [Test]
        public void Parse_IgnoresCommentedOutLines_AndOtherNames()
        {
            Assert.IsNull(MoodyBluesEnvFile.ParseValue("# MOODYBLUES_RECORD_KEY=a\nMOODYBLUES_RECORD_KEY_X=b\n", Record));
        }

        [Test]
        public void Parse_LastLineWins()
        {
            Assert.AreEqual("b", MoodyBluesEnvFile.ParseValue("MOODYBLUES_RECORD_KEY=a\nMOODYBLUES_RECORD_KEY=b\n", Record));
        }

        // ---- Writing keeps everything else ----

        [Test]
        public void Apply_ReplacesOnlyOurLine_AndKeepsCommentsOrderAndCrLf()
        {
            string before = "# my env\r\nFOO=bar\r\n\r\nMOODYBLUES_RECORD_KEY=old # old key\r\nBAZ='q q'\r\n";
            string after = MoodyBluesEnvFile.Apply(before, Record, "new");
            Assert.AreEqual("# my env\r\nFOO=bar\r\n\r\nMOODYBLUES_RECORD_KEY=new\r\nBAZ='q q'\r\n", after);
        }

        [Test]
        public void Apply_KeepsTheExportPrefix()
        {
            Assert.AreEqual("export MOODYBLUES_RECORD_KEY=n\n", MoodyBluesEnvFile.Apply("export MOODYBLUES_RECORD_KEY=o\n", Record, "n"));
        }

        [Test]
        public void Apply_AppendsWhenMissing_UsingTheFilesNewlineStyle_AndFixingAMissingFinalNewline()
        {
            Assert.AreEqual("A=1\nMOODYBLUES_RECORD_KEY=v\n", MoodyBluesEnvFile.Apply("A=1", Record, "v"));
            Assert.AreEqual("A=1\r\nMOODYBLUES_RECORD_KEY=v\r\n", MoodyBluesEnvFile.Apply("A=1\r\n", Record, "v"));
            Assert.AreEqual("MOODYBLUES_RECORD_KEY=v\n", MoodyBluesEnvFile.Apply("", Record, "v"));
        }

        [Test]
        public void Apply_EmptyValueRemovesOurLine_AndNothingElse()
        {
            string before = "A=1\nMOODYBLUES_RECORD_KEY=x\n# c\nMOODYBLUES_UPLOAD_KEY=u\n";
            Assert.AreEqual("A=1\n# c\nMOODYBLUES_UPLOAD_KEY=u\n", MoodyBluesEnvFile.Apply(before, Record, ""));
        }

        [Test]
        public void Apply_QuotesAValueThatNeedsIt()
        {
            string text = MoodyBluesEnvFile.Apply("", Record, "a b#c");
            Assert.AreEqual("a b#c", MoodyBluesEnvFile.ParseValue(text, Record));
        }

        [Test]
        public void Write_EmptyValueOnAMissingFile_CreatesNothing()
        {
            MoodyBluesEnvFile.Write(Record, "", _project, _home);
            Assert.IsFalse(File.Exists(Path.Combine(_project, ".env")));
        }

        [Test]
        public void Write_ReplacesTheFileAtomically_NoTempFileLeftBehind()
        {
            string env = Make(_project, ".env", "A=1\n");
            MoodyBluesEnvFile.Write(Record, "https://mbr_x@localhost", _project, _home);
            Assert.AreEqual("A=1\nMOODYBLUES_RECORD_KEY=https://mbr_x@localhost\n", File.ReadAllText(env));
            Assert.AreEqual(new[] { ".env" }, Directory.GetFiles(_project).Select(Path.GetFileName).Where(n => n.Contains("env")).ToArray());
        }

        // ---- .gitignore ----

        [Test]
        public void Write_AppendsEnvToAnExistingGitignore_ThatDoesNotIgnoreIt()
        {
            string ignore = Make(_project, ".gitignore", "Library/\nTemp");
            MoodyBluesEnvFile.WriteResult result = MoodyBluesEnvFile.Write(Record, "https://mbr_x@localhost", _project, _home);
            Assert.AreEqual("Library/\nTemp\n.env\n", File.ReadAllText(ignore));
            Assert.IsTrue(result.GitignoreUpdated);
        }

        [TestCase(".env")]
        [TestCase("/.env")]
        [TestCase("**/.env")]
        [TestCase(".env*")]
        [TestCase("*.env")]
        [TestCase(".e*")]
        public void Write_LeavesAGitignoreThatAlreadyIgnoresEnvAlone(string pattern)
        {
            string ignore = Make(_project, ".gitignore", "Library/\n" + pattern + "\n");
            MoodyBluesEnvFile.WriteResult result = MoodyBluesEnvFile.Write(Record, "https://mbr_x@localhost", _project, _home);
            Assert.AreEqual("Library/\n" + pattern + "\n", File.ReadAllText(ignore));
            Assert.IsFalse(result.GitignoreUpdated);
        }

        [Test]
        public void Write_AGitignoreThatUnIgnoresEnv_GetsTheLineAgain()
        {
            string ignore = Make(_project, ".gitignore", ".env\n!.env\n");
            MoodyBluesEnvFile.Write(Record, "https://mbr_x@localhost", _project, _home);
            Assert.AreEqual(".env\n!.env\n.env\n", File.ReadAllText(ignore));
        }

        [Test]
        public void Write_WithoutAGitignore_CreatesNone_AndWarns()
        {
            MoodyBluesEnvFile.WriteResult result = MoodyBluesEnvFile.Write(Record, "https://mbr_x@localhost", _project, _home);
            Assert.IsFalse(File.Exists(Path.Combine(_project, ".gitignore")));
            Assert.IsTrue(result.Warnings.Any(w => w.Contains(".gitignore")));
        }

        [Test]
        public void Write_UsesTheRepositoryRootsGitignore_WhenTheEnvFolderHasNone()
        {
            string repo = Path.Combine(_home, "work");
            Directory.CreateDirectory(Path.Combine(repo, ".git"));
            string ignore = Make(repo, ".gitignore", "Library/\n");
            MoodyBluesEnvFile.Write(Record, "https://mbr_x@localhost", _project, _home);
            Assert.AreEqual("Library/\n.env\n", File.ReadAllText(ignore));
            Assert.IsFalse(File.Exists(Path.Combine(_project, ".gitignore")));
        }

        [Test]
        public void Write_WarnsWhenTheEnvIsAlreadyTrackedByGit()
        {
            if (!GitWorks(_project)) Assert.Ignore("git is not available");
            Git(_project, "init -q");
            Make(_project, ".env", "A=1\n");
            Git(_project, "add -f .env");

            MoodyBluesEnvFile.WriteResult result = MoodyBluesEnvFile.Write(Record, "https://mbr_x@localhost", _project, _home);
            Assert.IsTrue(result.Warnings.Any(w => w.Contains("tracked")), string.Join("|", result.Warnings));
        }

        private static bool GitWorks(string folder) => Git(folder, "--version") == 0;

        private static int Git(string folder, string args)
        {
            try
            {
                var info = new ProcessStartInfo("git", args) { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (Process p = Process.Start(info)) { p.WaitForExit(10000); return p.ExitCode; }
            }
            catch (Exception) { return -1; }
        }

        // ---- The upload key and builds ----

        [Test]
        public void TheGeneratedBuildAsset_HoldsTheRecordKeyOnly()
        {
            var fields = typeof(MoodyBluesProjectSettings)
                .GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                .Where(f => f.IsPublic || f.GetCustomAttributes(typeof(SerializeField), false).Length > 0)
                .Select(f => f.Name).ToArray();
            Assert.AreEqual(new[] { "recordConnectionString" }, fields);
        }

        [Test]
        public void TheBuildStep_WritesTheRecordKeyAndNeverTheUploadKey_AndRemovesItAgain()
        {
            string oldRecord = Environment.GetEnvironmentVariable(Record);
            string oldUpload = Environment.GetEnvironmentVariable(Upload);
            try
            {
                Environment.SetEnvironmentVariable(Record, "https://mbr_testrecord@localhost");
                Environment.SetEnvironmentVariable(Upload, "https://mbu_testupload@localhost");

                new MoodyBluesBuildKey().OnPreprocessBuild(null);
                string asset = File.ReadAllText(MoodyBluesProjectSettings.AssetPath);
                Assert.IsTrue(asset.Contains("mbr_testrecord"));
                Assert.IsFalse(asset.Contains("mbu_testupload"));
                Assert.IsFalse(asset.Contains("mbu_"));
                foreach (string file in Directory.GetFiles(MoodyBluesProjectSettings.GeneratedFolder, "*", SearchOption.AllDirectories))
                {
                    Assert.IsFalse(File.ReadAllText(file).Contains("mbu_"), file);
                }
                Assert.AreEqual("# Generated for the build and deleted after it. Never commit.\n*\n",
                    File.ReadAllText(Path.Combine(MoodyBluesProjectSettings.GeneratedFolder, ".gitignore")));

                new MoodyBluesBuildKey().OnPostprocessBuild(null);
                Assert.IsFalse(Directory.Exists(MoodyBluesProjectSettings.GeneratedFolder));
                Assert.IsFalse(File.Exists(MoodyBluesProjectSettings.GeneratedFolder + ".meta"));
            }
            finally
            {
                Environment.SetEnvironmentVariable(Record, oldRecord);
                Environment.SetEnvironmentVariable(Upload, oldUpload);
                MoodyBluesBuildKey.Remove();
            }
        }
    }
}
