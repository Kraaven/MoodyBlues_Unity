using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace MoodyBlues.Tests
{
    /// <summary>
    /// The server answers 400 and creates no session for over-limit metadata, so the client must
    /// never send it.
    /// </summary>
    [TestFixture]
    public sealed class SessionMetadataTests
    {
        private static HandshakeRequest Build(SessionMetadata m)
        {
            var r = new HandshakeRequest { sceneId = "s", sceneHash = "h", sessionId = "x" };
            m.ApplyTo(r);
            return r;
        }

        [Test]
        public void SerialisedRequestContainsAllFields()
        {
            string json = JsonUtility.ToJson(Build(new SessionMetadata()));
            foreach (string f in new[] { "buildVersion", "platform", "unityVersion", "label", "tags" })
                StringAssert.Contains($"\"{f}\":", json);
        }

        [Test]
        public void UnsetLabelAndTagsSerialiseAsEmpty()
        {
            string json = JsonUtility.ToJson(Build(new SessionMetadata()));
            StringAssert.Contains("\"label\":\"\"", json);
            StringAssert.Contains("\"tags\":[]", json);
        }

        [Test]
        public void AutomaticValuesArePresent()
        {
            HandshakeRequest r = Build(new SessionMetadata());
            Assert.AreEqual(Application.version, r.buildVersion);
            Assert.AreEqual(Application.platform.ToString(), r.platform);
            Assert.AreEqual(Application.unityVersion, r.unityVersion);
            Assert.IsNotEmpty(r.unityVersion);
        }

        [Test]
        public void LongLabelIsTruncatedTo100()
        {
            var m = new SessionMetadata();
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("label"));
            m.SetLabel(new string('a', 150));
            Assert.AreEqual(100, Build(m).label.Length);
        }

        [Test]
        public void TagsAreCappedAt20()
        {
            var m = new SessionMetadata();
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("dropped"));
            for (int i = 0; i < 25; i++) m.AddTag("t" + i);
            Assert.AreEqual(20, Build(m).tags.Length);
        }

        [Test]
        public void LongTagIsTruncatedTo40()
        {
            var m = new SessionMetadata();
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("tag"));
            m.AddTag(new string('b', 60));
            Assert.AreEqual(40, Build(m).tags[0].Length);
        }

        [Test]
        public void ClearTagsEmptiesAndBlankTagsAreIgnored()
        {
            var m = new SessionMetadata();
            m.AddTag("a");
            m.AddTag("  ");
            Assert.AreEqual(1, Build(m).tags.Length);
            m.ClearTags();
            Assert.AreEqual(0, Build(m).tags.Length);
        }
    }
}
