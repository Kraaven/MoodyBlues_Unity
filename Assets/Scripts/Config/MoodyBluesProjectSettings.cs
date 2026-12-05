using System;
using UnityEngine;

namespace MoodyBlues
{
    /// <summary>
    /// Settings shared by the whole Unity project: today, only the connection to the backend.
    /// Edited in Project Settings > MoodyBlues (MoodyBlues > Settings...), stored at
    /// <see cref="AssetPath"/>, and loaded from Resources at runtime, so builds carry it with no
    /// extra step. Per-scene behaviour (recording mode, export, ranges) stays on each scene's
    /// optional <see cref="MoodyBluesClientConfig"/>.
    ///
    /// This asset holds the RECORD connection string only (<c>mbr_</c>). The record key can start
    /// recordings and nothing else, so it may ship in builds and be committed. The upload key
    /// (<c>mbu_</c>) is never stored here: it lives in the Editor's UserSettings folder or in an
    /// environment variable (see MoodyBluesUploadKey in the Editor tools).
    /// </summary>
    public sealed class MoodyBluesProjectSettings : ScriptableObject
    {
        /// <summary>Name under Resources, for Resources.Load.</summary>
        public const string ResourceName = "MoodyBluesProjectSettings";

        /// <summary>Where the editor creates the asset.</summary>
        public const string AssetPath = "Assets/Resources/" + ResourceName + ".asset";

        public const string NotSetMessage =
            "MoodyBlues is not connected to a project. Copy the record connection string from your project's page in the " +
            "MoodyBlues dashboard and paste it into MoodyBlues > Settings.";

        [Tooltip("The record connection string from your project's page in the MoodyBlues dashboard, e.g. " +
                 "https://mbr_...@moodyblues.example.com. It names the server and holds the project's record key. " +
                 "The record key can only start recordings, but it ships inside builds; rotate it in the dashboard " +
                 "if a build leaks.")]
        [SerializeField] private string recordConnectionString = "";

        public string RecordConnectionString => recordConnectionString ?? "";

        private static MoodyBluesProjectSettings _cached;

        /// <summary>The project's settings asset, or null if it has not been created yet.</summary>
        public static MoodyBluesProjectSettings Load()
        {
            if (_cached == null) _cached = Resources.Load<MoodyBluesProjectSettings>(ResourceName);
            return _cached;
        }

        /// <summary>The project's record connection. False (with a message saying what to fix) if none is set or it does not parse.</summary>
        public static bool TryGetRecordConnection(out MoodyBluesConnection connection, out string error)
        {
            MoodyBluesProjectSettings settings = Load();
            if (settings == null || string.IsNullOrWhiteSpace(settings.recordConnectionString))
            {
                connection = default;
                error = NotSetMessage;
                return false;
            }
            return MoodyBluesConnection.TryParse(settings.recordConnectionString, MoodyBluesConnection.RecordKeyPrefix, out connection, out error);
        }

#if UNITY_EDITOR
        /// <summary>Editor only: forget the cached asset after it was created, moved or edited.</summary>
        public static void ClearCache() => _cached = null;
#endif
    }

    /// <summary>
    /// A parsed connection string: the backend's base URL and one project key (record or upload).
    /// The key is sent in the X-MoodyBlues-Ingest-Key header; the URL with the key in it is never
    /// requested. The key may only be sent to the server in <see cref="BaseUrl"/>; see
    /// <see cref="TryValidateServerUrl"/> for URLs the server hands back.
    /// </summary>
    public readonly struct MoodyBluesConnection
    {
        /// <summary>Prefix of record keys, which start recordings. Safe to ship in builds.</summary>
        public const string RecordKeyPrefix = "mbr_";

        /// <summary>Prefix of upload keys, which upload scene exports. Editor only; never ship or commit.</summary>
        public const string UploadKeyPrefix = "mbu_";

        /// <summary>Scheme, host, port and path, with no trailing slash, e.g. https://moodyblues.example.com.</summary>
        public readonly string BaseUrl;

        public readonly string Key;

        public MoodyBluesConnection(string baseUrl, string key)
        {
            BaseUrl = baseUrl;
            Key = key;
        }

        /// <summary>Host (and port), for messages. Never includes the key.</summary>
        public string DisplayHost => Uri.TryCreate(BaseUrl, UriKind.Absolute, out Uri uri) ? uri.Authority : BaseUrl;

        /// <summary>The key's kind as the dashboard names it, for messages.</summary>
        public static string KindName(string keyPrefix) => keyPrefix == UploadKeyPrefix ? "upload" : "record";

        /// <summary>
        /// Parses <c>https://mbr_...@host[:port][/path]</c> (or <c>mbu_</c>), where
        /// <paramref name="expectedPrefix"/> is the kind of key the caller needs. Plain http is
        /// accepted only for localhost, 127.0.0.1 and ::1, since the key would otherwise cross
        /// the network in the clear.
        /// </summary>
        public static bool TryParse(string text, string expectedPrefix, out MoodyBluesConnection connection, out string error)
        {
            connection = default;
            string kind = KindName(expectedPrefix);
            string trimmed = text?.Trim() ?? "";

            if (trimmed.Length == 0)
            {
                error = MoodyBluesProjectSettings.NotSetMessage;
                return false;
            }

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                error = $"The {kind} connection string should look like https://{expectedPrefix}...@your-server. Copy it again from the project page of the dashboard.";
                return false;
            }

            string key = Uri.UnescapeDataString(uri.UserInfo);
            string actualPrefix = key.StartsWith(RecordKeyPrefix, StringComparison.Ordinal) ? RecordKeyPrefix
                : key.StartsWith(UploadKeyPrefix, StringComparison.Ordinal) ? UploadKeyPrefix
                : null;
            if (actualPrefix != null && actualPrefix != expectedPrefix)
            {
                error = $"This is a {KindName(actualPrefix)} connection string ({actualPrefix}...), but the {kind} one " +
                        $"({expectedPrefix}...) is needed here. Copy the {kind} connection string from the project page of the dashboard.";
                return false;
            }

            if (!key.StartsWith(expectedPrefix, StringComparison.Ordinal) || key.Contains(":"))
            {
                error = $"The connection string has no {kind} key (the {expectedPrefix}... part before the @). Copy it again from the project page of the dashboard.";
                return false;
            }

            if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                error = "The connection string should not contain ? or #. Copy it again from the project page of the dashboard.";
                return false;
            }

            if (uri.Scheme == Uri.UriSchemeHttp && !IsLocalHost(uri))
            {
                error = $"The connection string uses plain http:// to {uri.Host}, which would send the key unencrypted. " +
                        "Use an https:// server. (http:// is only accepted for localhost, 127.0.0.1 and ::1.)";
                return false;
            }

            connection = new MoodyBluesConnection($"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath.TrimEnd('/')}", key);
            error = null;
            return true;
        }

        /// <summary>
        /// Checks a URL the server returned (the WebSocket URL, a scene upload URL) before a key or
        /// stream token is sent to it: same host and port as this connection, and the secure scheme
        /// that matches it (https/wss, or http/ws for the localhost-only plain case). Returns false,
        /// with a message saying what was wrong, otherwise.
        /// </summary>
        /// <param name="webSocket">True for ws/wss URLs, false for http/https ones.</param>
        public bool TryValidateServerUrl(string url, bool webSocket, out Uri parsed, out string error)
        {
            parsed = null;
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out Uri baseUri))
            {
                error = "the connection string is not a valid URL";
                return false;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri))
            {
                error = $"'{url}' is not a valid URL";
                return false;
            }

            bool secure = baseUri.Scheme == Uri.UriSchemeHttps;
            string expectedScheme = webSocket ? (secure ? "wss" : "ws") : (secure ? Uri.UriSchemeHttps : Uri.UriSchemeHttp);
            if (!string.Equals(uri.Scheme, expectedScheme, StringComparison.Ordinal))
            {
                error = $"'{uri.Scheme}://' is not the expected '{expectedScheme}://' for a server at {baseUri.Authority}";
                return false;
            }

            if (!string.Equals(uri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) || uri.Port != baseUri.Port)
            {
                error = $"the server named {uri.Authority}, which is not the connection string's server ({baseUri.Authority})";
                return false;
            }

            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                error = "the URL contains credentials";
                return false;
            }

            parsed = uri;
            error = null;
            return true;
        }

        private static bool IsLocalHost(Uri uri)
        {
            string host = uri.Host;
            return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                   host == "127.0.0.1" || host == "[::1]" || host == "::1";
        }
    }
}
