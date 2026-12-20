using System;
using UnityEngine;
using UnityEngine.Events;

namespace MoodyBlues.Tests
{
    /// <summary>A component with every kind of prefab reference the collector must follow (PrefabCollectorTests).</summary>
    public sealed class CollectorTestBehaviour : MonoBehaviour
    {
        [Serializable]
        public sealed class Slot
        {
            public GameObject prefab;
        }

        public GameObject direct;
        public GameObject[] array;
        public Slot nested;
        public CollectorTestBehaviour componentField;
        public CollectorTestAsset asset;
        public UnityEvent onSpawn = new();

        [SerializeReference] public object boxed;

        // Target of the UnityEvent in the tests.
        public void Take(GameObject prefab) { }
    }
}
