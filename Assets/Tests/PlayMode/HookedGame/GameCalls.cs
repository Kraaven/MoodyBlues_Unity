using System;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.HookedGame
{
    /// <summary>
    /// Game code that makes plain Unity calls and never mentions MoodyBlues. This assembly is not a
    /// test assembly, so the post-processor rewrites it like any game's: whatever reaches the
    /// recorder from here went through the hooks.
    /// </summary>
    public static class GameCalls
    {
        public static GameObject Spawn(GameObject prefab, Vector3 position, Quaternion rotation, Transform parent) =>
            Object.Instantiate(prefab, position, rotation, parent);

        public static GameObject Spawn(GameObject prefab) => Object.Instantiate(prefab);

        public static GameObject SpawnAndDestroy(GameObject prefab)
        {
            GameObject clone = Object.Instantiate(prefab);
            Object.Destroy(clone);
            return clone;
        }

        public static void Destroy(GameObject go) => Object.Destroy(go);

        public static void Destroy(GameObject go, float delay) => Object.Destroy(go, delay);

        public static void Destroy(Component component) => Object.Destroy(component);

        public static void SetActive(GameObject go, bool active) => go.SetActive(active);

        public static void SetParent(Transform t, Transform parent) => t.SetParent(parent);

        public static void SetParentProperty(Transform t, Transform parent) => t.parent = parent;

        public static Action<bool> ActiveSetter(GameObject go)
        {
            Action<bool> setter = go.SetActive;
            return setter;
        }
    }

    /// <summary>Spawns a prefab while it wakes up, from plain game code.</summary>
    public sealed class SpawnsWhenAwake : MonoBehaviour
    {
        public static bool Armed;
        public static GameObject Child;

        private void Awake()
        {
            if (Armed) Instantiate(Child);
        }
    }
}
