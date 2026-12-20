using System;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace MoodyBlues
{
    /// <summary>
    /// HTTP calls the running game makes to the backend (see Spec.md Section 13): the session
    /// handshake, with the record key. Scene checks, scene uploads and the connection test are
    /// Editor-only and live in the Editor tools (MoodyBluesUploadClient). Pure transport:
    /// MoodyBluesSessionManager decides when to call these and what to do with the result. All
    /// methods must be called from the main thread (UnityWebRequest requires it) and never throw.
    /// </summary>
    public static class MoodyBluesHttpClient
    {
        /// <summary>Header carrying the project's record or upload key on every backend call (Spec.md Section 13.1).</summary>
        public const string KeyHeader = "X-MoodyBlues-Ingest-Key";

        /// <summary>Header carrying the session's stream token on the WebSocket upgrade.</summary>
        public const string StreamTokenHeader = "X-MoodyBlues-Stream-Token";

        private static readonly int[] BackoffMillis = { 1000, 2000, 4000, 8000 };

        /// <summary>Adds the key header, if there is a key.</summary>
        public static void SetKey(UnityWebRequest request, string key)
        {
            if (!string.IsNullOrEmpty(key)) request.SetRequestHeader(KeyHeader, key);
        }

        /// <summary>
        /// POSTs /handshake, retrying transient failures until <paramref name="deadlineUtc"/>.
        /// Returns null on failure, after logging why. <paramref name="isCancelled"/> is checked
        /// between attempts so a StopRecording during the handshake ends the retries.
        /// </summary>
        public static Task<HandshakeResponse> HandshakeAsync(
            MoodyBluesConnection connection,
            HandshakeRequest request,
            DateTime deadlineUtc,
            Func<bool> isCancelled)
        {
            return PostJsonWithRetriesAsync<HandshakeResponse>(
                $"{connection.BaseUrl}/handshake", connection.Key, JsonUtility.ToJson(request), "handshake", deadlineUtc, isCancelled);
        }

        /// <summary>
        /// POSTs JSON, retrying transient failures (network errors, 408, 5xx other than 507) with
        /// backoff until <paramref name="deadlineUtc"/>. Other 4xx answers and 507 are final: the
        /// request is wrong, or the server has said no, and asking again cannot change that.
        /// Returns null on failure, after logging why.
        /// </summary>
        public static async Task<T> PostJsonWithRetriesAsync<T>(
            string url,
            string key,
            string json,
            string what,
            DateTime deadlineUtc,
            Func<bool> isCancelled) where T : class
        {
            try
            {
                if (string.IsNullOrEmpty(key))
                {
                    Debug.LogError($"MoodyBluesHttpClient: {what} skipped. {MoodyBluesProjectSettings.NotSetMessage}");
                    return null;
                }

                for (int attempt = 0; ; attempt++)
                {
                    if (isCancelled != null && isCancelled()) return null;

                    int remainingSeconds = (int)Math.Ceiling((deadlineUtc - DateTime.UtcNow).TotalSeconds);
                    if (remainingSeconds <= 0)
                    {
                        Debug.LogError($"MoodyBluesHttpClient: {what} did not succeed before the timeout, giving up.");
                        return null;
                    }

                    using UnityWebRequest req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST)
                    {
                        uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json)),
                        downloadHandler = new DownloadHandlerBuffer(),
                        timeout = remainingSeconds,
                    };
                    req.SetRequestHeader("Content-Type", "application/json");
                    SetKey(req, key);

                    await SendAsync(req);

                    if (req.result == UnityWebRequest.Result.Success)
                    {
                        try
                        {
                            return JsonUtility.FromJson<T>(req.downloadHandler.text);
                        }
                        catch (Exception ex)
                        {
                            // Backend contract mismatch, not a transient failure -- retrying won't help.
                            Debug.LogError($"MoodyBluesHttpClient: failed to parse {what} response - {ex.Message}\nBody: {req.downloadHandler.text}");
                            return null;
                        }
                    }

                    // 4xx other than 408 (a wrong key, a paused project, a quota) and 507 (storage
                    // full) are answers, not glitches. Retrying cannot fix them, and would hammer
                    // the server with the same refusal.
                    long status = req.responseCode;
                    if ((status >= 400 && status < 500 && status != 408) || status == 507)
                    {
                        Debug.LogError($"MoodyBluesHttpClient: {what} rejected by the backend ({status}). {DescribeRejection(status, req.downloadHandler.text)}");
                        return null;
                    }

                    int delay = BackoffMillis[Math.Min(attempt, BackoffMillis.Length - 1)];
                    Debug.LogWarning($"MoodyBluesHttpClient: {what} attempt {attempt + 1} failed - {req.error}. Retrying in {delay}ms.");

                    if (DateTime.UtcNow + TimeSpan.FromMilliseconds(delay) >= deadlineUtc)
                    {
                        Debug.LogError($"MoodyBluesHttpClient: {what} did not succeed before the timeout, giving up.");
                        return null;
                    }

                    await Task.Delay(delay);
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"MoodyBluesHttpClient: {what} failed unexpectedly - {ex}");
                return null;
            }
        }

        /// <summary>A sentence saying what a final HTTP refusal means and what to do about it.</summary>
        public static string DescribeRejection(long status, string body)
        {
            string detail = string.IsNullOrWhiteSpace(body) ? "" : $" Server says: {Truncate(body.Trim(), 300)}";
            switch (status)
            {
                case 401:
                    return "The key was not recognised; it may have been rotated. Paste the current key from the " +
                           "project page of the dashboard into MoodyBlues > Settings." + detail;
                case 403:
                    return "The server refused this request. Either recording is paused for this project (resume it on the " +
                           "project page of the dashboard), or the key is the wrong kind: recording needs the record key (mbr_...), " +
                           "scene uploads the upload key (mbu_...)." + detail;
                case 429:
                    return "This project has reached its recording limit (too many recordings at once, or too many today). " +
                           "Nothing is recorded now; try again later, or ask the project owner to raise the limit." + detail;
                case 507:
                    return "This project's storage is full, so the server cannot accept new recordings. Delete old recordings or " +
                           "scenes on the dashboard to free space." + detail;
                default:
                    return detail.Length > 0 ? detail.TrimStart() : "";
            }
        }

        private static string Truncate(string text, int max) => text.Length <= max ? text : text.Substring(0, max) + "...";

        /// <summary>Sends the request and completes when it is done, on the main thread.</summary>
        public static Task SendAsync(UnityWebRequest request)
        {
            MoodyBluesNetworkGuard.Check(new Uri(request.url));
            var tcs = new TaskCompletionSource<bool>();
            UnityWebRequestAsyncOperation op = request.SendWebRequest();
            op.completed += _ => tcs.TrySetResult(true);
            return tcs.Task;
        }
    }
}
