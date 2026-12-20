#if UNITY_EDITOR
using System;
using System.Collections;
using System.Linq;
using System.Runtime.CompilerServices;
using MoodyBlues.Tests.ObjectHooks.Fixtures;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.ObjectHooks
{
    /// <summary>
    /// The shapes of IL a C# compiler produces around a Unity call: generics over the caller's own type
    /// parameter, iterators, lambdas, local functions, nested types, properties and branches.
    /// </summary>
    public class ObjectHooksCallSiteTests
    {
        private GameObject _prefab;

        [SetUp]
        public void SetUp() => _prefab = new GameObject("prefab", typeof(Light));

        [TearDown]
        public void TearDown()
        {
            MoodyBluesObjects.Observer = null;
            if (_prefab) Object.DestroyImmediate(_prefab);
        }

        [Test]
        public void GenericClassOverItsOwnTypeParameterIsHooked()
        {
            var spawner = new HookedCalls.Spawner<Light>();
            Light original = _prefab.GetComponent<Light>();
            using (var log = new HookLog())
            {
                Light clone = spawner.Spawn(original);
                Light at = spawner.SpawnAt(original, new Vector3(1, 2, 3));
                Light under = spawner.SpawnUnder(original, original);

                Assert.AreEqual(new[]
                {
                    "Object.Instantiate<T>(T)",
                    "Object.Instantiate<T>(T,Vector3,Quaternion)",
                    "Object.Instantiate<T>(T,Transform)",
                }, log.Hits);
                Assert.AreEqual(new Vector3(1, 2, 3), at.transform.position);

                // The original was a Component: the event carries its GameObject, and the clone's.
                HookEvent end = log.Events.First(e => e.Kind == "@EndSpawn");
                Assert.AreSame(_prefab, end.First);
                Assert.AreSame(clone.gameObject, end.Second);
                foreach (Light l in new[] { clone, at, under }) Object.DestroyImmediate(l.gameObject);
            }
        }

        [Test]
        public void GenericMethodOverAnyObjectTypeIsHookedAndAssetsAreNotReported()
        {
            using (var log = new HookLog())
            {
                GameObject clone = HookedCalls.SpawnGeneric(_prefab);
                Assert.AreEqual(new[] { "@BeginSpawn", "@EndSpawn" }, log.Notes);

                log.Clear();
                var material = new Material(Shader.Find("Sprites/Default"));
                Material copy = HookedCalls.SpawnGeneric(material);
                Assert.IsNotNull(copy);
                Assert.AreEqual(new[] { "Object.Instantiate<T>(T)" }, log.Hits);
                Assert.IsEmpty(log.Notes, "a Material is not a scene object");

                Object.DestroyImmediate(clone);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(copy);
            }
        }

        [UnityTest]
        public IEnumerator IteratorCoroutineIsHooked()
        {
            GameObject made = null;
            using (var log = new HookLog())
            {
                yield return HookedCalls.Coroutine(_prefab, c => made = c);
                Assert.AreEqual(new[] { "Object.Instantiate<T>(T)", "Object.Destroy(Object)" }, log.Hits);
                Assert.AreEqual(new[] { "@BeginSpawn", "@EndSpawn", "@Destroying" }, log.Notes);
            }

            yield return null;
            Assert.IsTrue(made == null, "the coroutine destroyed its clone");
        }

        [Test]
        public void LambdaLocalFunctionNestedTypeAndPropertyAreHooked()
        {
            using (var log = new HookLog())
            {
                GameObject clone = HookedCalls.FromLambda(_prefab);
                HookedCalls.FromLocalFunction(clone);
                HookedCalls.Nested.Toggle(_prefab, false);
                HookedCalls.Parent = _prefab.transform;
                var child = new GameObject("child");
                log.Clear();
                Assert.IsTrue(HookedCalls.Reparent(child.transform));

                Assert.AreEqual(new[] { "Transform.set_parent(Transform)" }, log.Hits);

                log.Clear();
                HookedCalls.FromLambda(_prefab);
                HookedCalls.FromLocalFunction(child);
                HookedCalls.Nested.Toggle(_prefab, true);
                Assert.AreEqual(new[] { "Object.Instantiate<T>(T)", "Object.Destroy(Object)", "GameObject.SetActive(Boolean)" }, log.Hits);
                HookedCalls.Parent = null;
            }
        }

        [Test]
        public void BranchHeavyMethodStillComputesTheSameResult()
        {
            using (var log = new HookLog())
            {
                int total = HookedCalls.Branchy(_prefab, 7);
                // i = 0..6: even i activates (1), odd i deactivates (2): 4 * 1 + 3 * 2.
                Assert.AreEqual(10, total);
                Assert.AreEqual(7, log.Hits.Count(h => h == "GameObject.SetActive(Boolean)"));
            }
        }

        [Test]
        public void IgnoredCodeIsNotHooked()
        {
            using (var log = new HookLog())
            {
                var a = new GameObject("a");
                var b = new GameObject("b");
                var c = new GameObject("c");
                var d = new GameObject("d");
                var e = new GameObject("e");
                var f = new GameObject("f");
                var g = new GameObject("g");
                log.Clear();

                IgnoredCalls.WholeClass.Destroy(a);
                IgnoredCalls.WholeClass.NestedInside.Destroy(b);
                IgnoredCalls.MethodLevel(c);
                IgnoredCalls.LambdaInIgnoredMethod(d)();
                IEnumerator iterator = IgnoredCalls.IteratorInIgnoredMethod(e);
                while (iterator.MoveNext()) { }
                IgnoredCalls.LocalFunctionInIgnoredMethod(f);
                IgnoredCalls.IgnoredProperty = g.transform;

                Assert.IsEmpty(log.Hits, "nothing marked [MoodyBluesIgnoreObjectHooks] may reach a hook");

                IgnoredCalls.HookedNeighbour(Object.Instantiate(_prefab));
                Assert.AreEqual(new[] { "Object.Instantiate<T>(T)", "Object.Destroy(Object)" }, log.Hits, "an unmarked neighbour is still hooked");
            }
        }

        [Test]
        public void StackTraceKeepsTheCallersFileAndLine()
        {
            int line = 0;
            Exception caught = null;
            try
            {
                // Same physical line: the line the exception must be attributed to is the one recorded here.
                line = ThisLine(); Object.Instantiate((Object)null);
            }
            catch (Exception e)
            {
                caught = e;
            }

            Assert.IsInstanceOf<ArgumentException>(caught);
            string trace = caught.StackTrace;
            StringAssert.Contains("ObjectHooksCallSiteTests.cs", trace);
            StringAssert.Contains("ObjectHooksCallSiteTests.cs:" + line, trace.Replace(":line ", ":"),
                "the test method's frame must point at the line of the original call");
            Assert.Less(trace.IndexOf("MoodyBluesObjects", StringComparison.Ordinal), trace.IndexOf("StackTraceKeepsTheCallersFileAndLine", StringComparison.Ordinal),
                "the hook frame sits above the caller's frame");
        }

        private static int ThisLine([CallerLineNumber] int line = 0) => line;
    }
}
#endif
