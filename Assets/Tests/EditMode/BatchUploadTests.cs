using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using MoodyBlues.EditorTools;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace MoodyBlues.Tests
{
    /// <summary>The upload a batch mode build waits for: finished on return, and bounded.</summary>
    public class BatchUploadTests
    {
        private HttpListener _listener;
        private Thread _server;
        private string _folder;
        private readonly List<string> _paths = new();
        private bool _answer;
        private MoodyBluesConnection _connection;

        [SetUp]
        public void SetUp()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            string url = $"http://localhost:{port}";
            _connection = new MoodyBluesConnection(url, "mbu_test");
            _listener = new HttpListener();
            _listener.Prefixes.Add(url + "/");
            _listener.Start();
            _paths.Clear();
            _answer = true;
            _server = new Thread(() =>
            {
                var held = new List<HttpListenerContext>();
                try
                {
                    while (true)
                    {
                        HttpListenerContext context = _listener.GetContext();
                        lock (_paths) _paths.Add(context.Request.Url.AbsolutePath);
                        context.Request.InputStream.CopyTo(Stream.Null);
                        if (!_answer)
                        {
                            held.Add(context);
                            continue;
                        }

                        byte[] body = Encoding.UTF8.GetBytes($"{{\"sceneUploadRequired\":true,\"sceneUploadUrl\":\"{url}/upload\"}}");
                        context.Response.OutputStream.Write(body, 0, body.Length);
                        context.Response.Close();
                    }
                }
                catch (Exception)
                {
                    // The listener was closed.
                }
            }) { IsBackground = true };
            _server.Start();

            _folder = Path.Combine("Temp", "mb-batch-upload-" + port);
            Directory.CreateDirectory(_folder);
        }

        [TearDown]
        public void TearDown()
        {
            _listener.Close();
            _server.Join(2000);
            Directory.Delete(_folder, true);
        }

        private MoodyBluesSceneExport.SavedExport Export()
        {
            var saved = new MoodyBluesSceneExport.SavedExport
            {
                sceneId = "id", sceneHash = "hash", sceneName = "Scene",
                GlbPath = Path.Combine(_folder, "a.glb"), JsonPath = Path.Combine(_folder, "a.json"),
            };
            File.WriteAllBytes(saved.GlbPath, new byte[] { 1, 2, 3 });
            File.WriteAllText(saved.JsonPath, "{}");
            return saved;
        }

        [Test]
        public void UploadAndWait_HasUploadedWhenItReturns()
        {
            MoodyBluesSceneExport.SavedExport saved = Export();

            MoodyBluesSceneExport.UploadAndWait(new[] { saved }, _connection, TimeSpan.FromSeconds(30));

            lock (_paths) CollectionAssert.AreEqual(new[] { "/scenes/check", "/upload" }, _paths);
            Assert.IsFalse(File.Exists(saved.GlbPath), "an uploaded export is deleted");
        }

        [Test]
        public void UploadAndWait_GivesUpAtTheLimit_AndKeepsTheExport()
        {
            _answer = false;
            MoodyBluesSceneExport.SavedExport saved = Export();
            LogAssert.ignoreFailingMessages = true;
            var time = Stopwatch.StartNew();

            MoodyBluesSceneExport.UploadAndWait(new[] { saved }, _connection, TimeSpan.FromSeconds(2));

            Assert.Less(time.Elapsed.TotalSeconds, 10);
            Assert.IsTrue(File.Exists(saved.GlbPath));
        }
    }
}
