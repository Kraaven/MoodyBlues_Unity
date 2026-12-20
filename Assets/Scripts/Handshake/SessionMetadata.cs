using System.Collections.Generic;
using UnityEngine;

namespace MoodyBlues
{
    /// <summary>
    /// Holds the user-set label and tags and fills the optional metadata on a handshake. The server
    /// rejects over-limit values with a 400 and creates no session, so the limits are enforced here:
    /// strings are truncated, extra tags dropped and long tags truncated, with one warning per call.
    /// </summary>
    internal sealed class SessionMetadata
    {
        internal const int MaxStringLength = 100;
        internal const int MaxTags = 20;
        internal const int MaxTagLength = 40;

        private string _label;
        private bool _warnedTagOverflow; // one warning per overflow, not one per dropped tag
        private readonly List<string> _tags = new List<string>();

        public string Label => _label;
        public IReadOnlyList<string> Tags => _tags;

        public void SetLabel(string label)
        {
            _label = Truncate(label, MaxStringLength, out bool truncated);
            if (truncated)
                Debug.LogWarning($"MoodyBlues: the recording label was longer than {MaxStringLength} characters and was truncated.");
        }

        public void AddTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return;
            if (_tags.Count >= MaxTags)
            {
                if (!_warnedTagOverflow)
                    Debug.LogWarning($"MoodyBlues: a recording holds at most {MaxTags} tags; further tags were dropped.");
                _warnedTagOverflow = true;
                return;
            }
            _tags.Add(Truncate(tag, MaxTagLength, out bool truncated));
            if (truncated)
                Debug.LogWarning($"MoodyBlues: a tag was longer than {MaxTagLength} characters and was truncated.");
        }

        public void ClearTags()
        {
            _tags.Clear();
            _warnedTagOverflow = false;
        }

        /// <summary>Fills the automatic values and the user-set label and tags.</summary>
        public void ApplyTo(HandshakeRequest request)
        {
            request.buildVersion = Truncate(Application.version, MaxStringLength, out _);
            request.platform = Truncate(Application.platform.ToString(), MaxStringLength, out _);
            request.unityVersion = Truncate(Application.unityVersion, MaxStringLength, out _);
            request.label = _label ?? string.Empty;
            request.tags = _tags.ToArray();
        }

        private static string Truncate(string value, int max, out bool truncated)
        {
            truncated = false;
            if (value == null) return string.Empty;
            if (value.Length <= max) return value;
            truncated = true;
            // Do not split a surrogate pair; a lone surrogate is invalid UTF-16 in the JSON.
            int len = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
            return value.Substring(0, len);
        }
    }
}
