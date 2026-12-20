using System;
using System.Collections;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.ObjectHooks.Fixtures
{
    /// <summary>
    /// Plain Unity calls in the shapes the compiler turns into different IL: generic code over the
    /// caller's own type parameter, iterators, lambdas, local functions, nested types, properties.
    /// This assembly is not a test assembly, so the post-processor rewrites it by default.
    /// </summary>
    public static class HookedCalls
    {
        public sealed class Spawner<T> where T : Component
        {
            // The type argument is this class's own generic parameter.
            public T Spawn(T prefab) => Object.Instantiate(prefab);

            public T SpawnAt(T prefab, Vector3 position) => Object.Instantiate(prefab, position, Quaternion.identity);

            public T SpawnUnder<U>(T prefab, U parent) where U : Component => Object.Instantiate(prefab, parent.transform);
        }

        public static T SpawnGeneric<T>(T prefab) where T : Object => Object.Instantiate(prefab);

        public static IEnumerator Coroutine(GameObject prefab, Action<GameObject> made)
        {
            yield return null;
            GameObject clone = Object.Instantiate(prefab);
            made(clone);
            yield return null;
            Object.Destroy(clone);
        }

        public static GameObject FromLambda(GameObject prefab)
        {
            Func<GameObject> make = () => Object.Instantiate(prefab);
            return make();
        }

        public static void FromLocalFunction(GameObject target)
        {
            Kill(target);

            void Kill(GameObject go) => Object.Destroy(go);
        }

        public static class Nested
        {
            public static void Toggle(GameObject go, bool on) => go.SetActive(on);
        }

        public static Transform Parent { get; set; }

        public static bool Reparent(Transform t)
        {
            t.parent = Parent;
            return t.parent == Parent;
        }

        /// <summary>Branch-heavy body around hooked calls, to show branch targets survive the rewrite.</summary>
        public static int Branchy(GameObject go, int n)
        {
            int total = 0;
            for (int i = 0; i < n; i++)
            {
                if (i % 2 == 0) go.SetActive(true);
                else go.SetActive(false);
                total += go.activeSelf ? 1 : 2;
            }

            return total;
        }
    }
}
