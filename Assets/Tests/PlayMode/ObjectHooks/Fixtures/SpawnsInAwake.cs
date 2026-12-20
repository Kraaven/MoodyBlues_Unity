using UnityEngine;

namespace MoodyBlues.Tests.ObjectHooks.Fixtures
{
    /// <summary>A clone that spawns another object while it wakes up: a spawn nested inside a spawn.</summary>
    public sealed class SpawnsInAwake : MonoBehaviour
    {
        public static bool Armed;
        public GameObject Child;

        private void Awake()
        {
            if (Armed && Child != null) Object.Instantiate(Child);
        }
    }
}
