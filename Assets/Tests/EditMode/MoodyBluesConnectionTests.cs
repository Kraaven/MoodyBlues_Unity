using NUnit.Framework;

namespace MoodyBlues.Tests
{
    public class MoodyBluesConnectionTests
    {
        private const string Record = MoodyBluesConnection.RecordKeyPrefix;
        private const string Upload = MoodyBluesConnection.UploadKeyPrefix;

        [Test]
        public void TryParse_AcceptsMatchingKeyKind()
        {
            Assert.IsTrue(MoodyBluesConnection.TryParse("https://mbr_abc@example.com/", Record, out MoodyBluesConnection c, out _));
            Assert.AreEqual("https://example.com", c.BaseUrl);
            Assert.AreEqual("mbr_abc", c.Key);
            Assert.IsTrue(MoodyBluesConnection.TryParse("https://mbu_abc@example.com", Upload, out _, out _));
        }

        [Test]
        public void TryParse_WrongKeyKind_SaysWhichKindWasPasted()
        {
            Assert.IsFalse(MoodyBluesConnection.TryParse("https://mbu_abc@example.com", Record, out _, out string error));
            StringAssert.Contains("upload", error);
            StringAssert.Contains("record", error);
            Assert.IsFalse(MoodyBluesConnection.TryParse("https://mbr_abc@example.com", Upload, out _, out error));
            StringAssert.Contains("record", error);
        }

        [Test]
        public void TryParse_RejectsLegacyAndMissingKeys()
        {
            Assert.IsFalse(MoodyBluesConnection.TryParse("https://mbk_abc@example.com", Record, out _, out _));
            Assert.IsFalse(MoodyBluesConnection.TryParse("https://example.com", Record, out _, out _));
        }

        [TestCase("http://mbr_abc@localhost:5000", true)]
        [TestCase("http://mbr_abc@127.0.0.1:5000", true)]
        [TestCase("http://mbr_abc@[::1]:5000", true)]
        [TestCase("http://mbr_abc@example.com", false)]
        [TestCase("http://mbr_abc@192.168.1.5", false)]
        public void TryParse_PlainHttpOnlyForLocalhost(string text, bool accepted)
        {
            Assert.AreEqual(accepted, MoodyBluesConnection.TryParse(text, Record, out _, out string error), error);
        }

        [TestCase("wss://example.com/stream/abc", true, true)]
        [TestCase("wss://example.com:443/stream", true, true)]
        [TestCase("ws://example.com/stream", true, false)]
        [TestCase("wss://evil.example.org/stream", true, false)]
        [TestCase("wss://example.com:8443/stream", true, false)]
        [TestCase("https://example.com/scenes/x", false, true)]
        [TestCase("http://example.com/scenes/x", false, false)]
        [TestCase("https://user:pw@example.com/scenes/x", false, false)]
        public void TryValidateServerUrl_HttpsServer(string url, bool webSocket, bool accepted)
        {
            MoodyBluesConnection.TryParse("https://mbr_abc@example.com", Record, out MoodyBluesConnection c, out _);
            Assert.AreEqual(accepted, c.TryValidateServerUrl(url, webSocket, out _, out string error), error);
        }

        [Test]
        public void TryValidateServerUrl_LocalHttpServerUsesWs()
        {
            MoodyBluesConnection.TryParse("http://mbr_abc@localhost:5000", Record, out MoodyBluesConnection c, out _);
            Assert.IsTrue(c.TryValidateServerUrl("ws://localhost:5000/stream", true, out _, out _));
            Assert.IsFalse(c.TryValidateServerUrl("wss://localhost:5000/stream", true, out _, out _));
            Assert.IsFalse(c.TryValidateServerUrl("ws://localhost:5001/stream", true, out _, out _));
        }
    }
}
