using System;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace MoodyBlues.EditorTools
{
    /// <summary>POST /scenes/check (Spec.md Section 13): does the backend hold an export matching this scene hash?</summary>
    [Serializable]
    public class SceneCheckRequest
    {
        public string sceneId;
        public string sceneHash;
    }

    [Serializable]
    public class SceneCheckResponse
    {
        public bool sceneUploadRequired;
        public string sceneUploadUrl;
    }

    /// <summary>GET /connection (Spec.md Section 13.6): the project a key belongs to and what kind of key it is.</summary>
    [Serializable]
    public class ConnectionResponse
    {
        public string projectName;

        /// <summary>"record" or "upload".</summary>
        public string keyKind;
    }

    /// <summary>
    /// The Editor's HTTP calls that use the upload key (Spec.md Section 13): scene check and scene
    /// upload, plus the connection test, which works with either key. Builds never call these; the
    /// running game only does the handshake (see MoodyBluesHttpClient).
    /// </summary>
    public static class MoodyBluesUploadClient
    {
        /// <summary>POSTs /scenes/check with the upload key. Returns null on failure, after logging why.</summary>
        public static Task<SceneCheckResponse> CheckSceneAsync(
            MoodyBluesConnection uploadConnection,
            SceneCheckRequest request,
            DateTime deadlineUtc)
        {
            return MoodyBluesHttpClient.PostJsonWithRetriesAsync<SceneCheckResponse>(
                $"{uploadConnection.BaseUrl}/scenes/check", uploadConnection.Key, JsonUtility.ToJson(request), "scene check", deadlineUtc, null);
        }

        /// <summary>
        /// GET /connection, once, no retries. Never throws. On success the message names the
        /// project and the key's kind; otherwise it says what to fix. <paramref name="expectedPrefix"/>
        /// is the kind the key should be (record or upload).
        /// </summary>
        public static async Task<(bool Ok, string Message)> TestConnectionAsync(
            MoodyBluesConnection connection, string expectedPrefix, int timeoutSeconds = 15)
        {
            string kind = MoodyBluesConnection.KindName(expectedPrefix);
            try
            {
                using UnityWebRequest req = UnityWebRequest.Get($"{connection.BaseUrl}/connection");
                req.timeout = timeoutSeconds;
                MoodyBluesHttpClient.SetKey(req, connection.Key);
                await MoodyBluesHttpClient.SendAsync(req);

                if (req.result == UnityWebRequest.Result.Success)
                {
                    ConnectionResponse body = JsonUtility.FromJson<ConnectionResponse>(req.downloadHandler.text);
                    if (body != null && !string.IsNullOrEmpty(body.keyKind) && body.keyKind != kind)
                    {
                        return (false, $"The server says this is a {body.keyKind} key, but a {kind} key is needed here.");
                    }
                    return (true, $"The {kind} key works: project \"{body?.projectName}\" on {connection.DisplayHost}.");
                }

                if (req.responseCode == 404)
                {
                    return (false, $"{connection.DisplayHost} answered, but it is not a MoodyBlues server (or an older version). Check the connection string.");
                }

                if (req.responseCode > 0)
                {
                    string rejection = MoodyBluesHttpClient.DescribeRejection(req.responseCode, req.downloadHandler.text);
                    return (false, rejection.Length > 0
                        ? $"{connection.DisplayHost} answered with HTTP {req.responseCode}. {rejection}"
                        : $"{connection.DisplayHost} answered with HTTP {req.responseCode}. Try again in a moment.");
                }

                return (false, $"Could not reach {connection.DisplayHost}: {req.error}");
            }
            catch (Exception ex)
            {
                return (false, $"The connection test failed unexpectedly: {ex.Message}");
            }
        }

        /// <summary>
        /// POSTs an exported scene's .glb to the backend's sceneUploadUrl (Spec.md Section 13.3), gzipped
        /// because UnityGLTF has no export-side Draco support (see SceneGltfExporter). The URL came
        /// from the server, so it is checked against the connection first: the upload key is only
        /// ever sent to the connection string's own server. Returns false on failure, after logging why.
        /// </summary>
        public static async Task<bool> UploadSceneAsync(MoodyBluesConnection uploadConnection, string sceneUploadUrl, byte[] glb)
        {
            try
            {
                if (!uploadConnection.TryValidateServerUrl(sceneUploadUrl, webSocket: false, out Uri uploadUri, out string urlError))
                {
                    Debug.LogError($"MoodyBlues: scene upload refused, so the upload key was not sent: {urlError}.");
                    return false;
                }

                using UnityWebRequest req = new UnityWebRequest(uploadUri, UnityWebRequest.kHttpVerbPOST)
                {
                    uploadHandler = new UploadHandlerRaw(Gzip(glb)),
                    downloadHandler = new DownloadHandlerBuffer()
                };
                req.SetRequestHeader("Content-Type", "model/gltf-binary");
                req.SetRequestHeader("Content-Encoding", "gzip");
                MoodyBluesHttpClient.SetKey(req, uploadConnection.Key);

                await MoodyBluesHttpClient.SendAsync(req);

                if (req.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogError($"MoodyBlues: scene upload to {uploadConnection.DisplayHost} failed ({req.responseCode}) - " +
                                   $"{req.error} {MoodyBluesHttpClient.DescribeRejection(req.responseCode, req.downloadHandler?.text)}");
                    return false;
                }

                Debug.Log($"MoodyBlues: scene upload complete ({glb.Length} bytes).");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBlues: scene upload failed - {ex.Message}");
                return false;
            }
        }

        private static byte[] Gzip(byte[] data)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(data, 0, data.Length);
            }
            return output.ToArray();
        }
    }
}
