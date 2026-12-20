using UnityEngine;

namespace MoodyBlues.Tests.ObjectHooks.Fixtures
{
    /// <summary>Switches its own object off again from OnEnable: a SetActive nested inside a SetActive.</summary>
    public sealed class FlipsBackOnEnable : MonoBehaviour
    {
        public static bool Armed;

        private void OnEnable()
        {
            if (Armed) gameObject.SetActive(false);
        }
    }
}
