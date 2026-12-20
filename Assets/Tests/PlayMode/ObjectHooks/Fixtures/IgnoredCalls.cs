using System;
using System.Collections;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.ObjectHooks.Fixtures
{
    /// <summary>Every shape of [MoodyBluesIgnoreObjectHooks]; none of these calls may be rewritten.</summary>
    public static class IgnoredCalls
    {
        [MoodyBluesIgnoreObjectHooks]
        public static class WholeClass
        {
            public static void Destroy(Object o) => Object.Destroy(o);

            public static class NestedInside
            {
                public static void Destroy(Object o) => Object.Destroy(o);
            }
        }

        [MoodyBluesIgnoreObjectHooks]
        public static void MethodLevel(Object o) => Object.Destroy(o);

        [MoodyBluesIgnoreObjectHooks]
        public static Func<Object> LambdaInIgnoredMethod(Object o)
        {
            return () =>
            {
                Object.Destroy(o);
                return o;
            };
        }

        [MoodyBluesIgnoreObjectHooks]
        public static IEnumerator IteratorInIgnoredMethod(Object o)
        {
            yield return null;
            Object.Destroy(o);
        }

        [MoodyBluesIgnoreObjectHooks]
        public static void LocalFunctionInIgnoredMethod(Object o)
        {
            Local();

            void Local() => Object.Destroy(o);
        }

        /// <summary>[MoodyBluesIgnoreObjectHooks] on a property covers its accessors.</summary>
        [MoodyBluesIgnoreObjectHooks]
        public static Transform IgnoredProperty
        {
            set => value.SetParent(null);
        }

        public static void HookedNeighbour(Object o) => Object.Destroy(o);

        // Raw views of the same operations for behaviour comparisons: always unhooked.
        [MoodyBluesIgnoreObjectHooks]
        public static class Raw
        {
            public static Action<bool> SetActiveDelegate(GameObject go)
            {
                Action<bool> a = go.SetActive;
                return a;
            }

            public static Action<Object> DestroyDelegate()
            {
                Action<Object> d = Object.Destroy;
                return d;
            }

            public static Func<GameObject, GameObject> InstantiateDelegate()
            {
                Func<GameObject, GameObject> f = Object.Instantiate;
                return f;
            }

            public static Action DetachDelegate(Transform t)
            {
                Action a = t.DetachChildren;
                return a;
            }

            public static void SetParentDelegate(Transform t, Transform p) => t.SetParent(p);

            public static void SetActive(GameObject go, bool on) => go.SetActive(on);

            public static Object Instantiate(Object original) => Object.Instantiate(original);

            public static GameObject InstantiateAt(GameObject original, Transform parent) => Object.Instantiate(original, parent);

            public static void Destroy(Object o) => Object.Destroy(o);

            public static void DestroyImmediate(Object o) => Object.DestroyImmediate(o);

            public static void SetParent(Transform t, Transform p) => t.SetParent(p);

            public static void DetachChildren(Transform t) => t.DetachChildren();
        }
    }
}
