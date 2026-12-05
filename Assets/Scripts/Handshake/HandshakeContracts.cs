using System;

namespace MoodyBlues
{
    /// <summary>
    /// Wire DTOs for the backend handshake (see Spec.md Section 13). Field names/casing must match
    /// the backend's JSON contract exactly -- JsonUtility maps them verbatim, no [JsonProperty]
    /// renaming is applied. The project is identified by the record key header, not by a field.
    /// </summary>
    [Serializable]
    public class HandshakeRequest
    {
        public string sceneId;
        public string sceneHash;
        public string sessionId;

        // Optional session metadata. JsonUtility writes unset strings as "" and unset arrays as [];
        // the server reads "" as null and only replaces tags when the array is non-empty. The
        // server answers 400 (and creates no session) when a limit is exceeded, so these are
        // always filled through SessionMetadata, which enforces the limits.
        public string buildVersion;
        public string platform;
        public string unityVersion;
        public string label;
        public string[] tags;
    }

    [Serializable]
    public class HandshakeResponse
    {
        public string webSocketUrl;
        /// <summary>Secret for this session's WebSocket, sent in the X-MoodyBlues-Stream-Token header.</summary>
        public string streamToken;
        /// <summary>
        /// True if the server has no copy of this scene version. Recording works regardless; the
        /// replay waits until the version is uploaded from the Editor.
        /// </summary>
        public bool sceneMissing;
    }
}
