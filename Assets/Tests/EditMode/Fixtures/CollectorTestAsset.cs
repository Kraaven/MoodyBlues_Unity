using UnityEngine;

namespace MoodyBlues.Tests
{
    /// <summary>A ScriptableObject that lists prefabs, like a spawn table (PrefabCollectorTests).</summary>
    public sealed class CollectorTestAsset : ScriptableObject
    {
        public GameObject[] prefabs;
        public CollectorTestAsset other;
    }
}
