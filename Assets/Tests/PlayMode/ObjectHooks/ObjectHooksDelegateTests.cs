#if UNITY_EDITOR
using System;
using NUnit.Framework;
using MoodyBlues.Tests.ObjectHooks.Fixtures;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.ObjectHooks
{
    /// <summary>
    /// Method group conversions (<c>Action&lt;bool&gt; a = go.SetActive</c>) are rewritten too: the delegate
    /// then targets the static hook, closed over the receiver, the shape C# uses for extension methods.
    /// </summary>
    public class ObjectHooksDelegateTests
    {
        private GameObject _go;

        [SetUp]
        public void SetUp() => _go = new GameObject("delegate target");

        [TearDown]
        public void TearDown()
        {
            MoodyBluesObjects.Observer = null;
            if (_go) Object.DestroyImmediate(_go);
        }

        [Test]
        public void InstanceMethodDelegateIsClosedOverTheReceiverAndRunsTheHook()
        {
            using (var log = new HookLog())
            {
                Action<bool> a = _go.SetActive;
                Assert.IsEmpty(log.Hits, "creating the delegate must not call the hook");
                Assert.AreEqual(typeof(MoodyBluesObjects), a.Method.DeclaringType, "the delegate should target the hook");
                Assert.AreSame(_go, a.Target, "and be closed over the receiver");

                a(false);
                Assert.AreEqual(new[] { "GameObject.SetActive(Boolean)" }, log.Hits);
                Assert.AreEqual(new[] { "@ActiveChanged" }, log.Notes);
                Assert.IsFalse(_go.activeSelf);
            }
        }

        [Test]
        public void StaticMethodDelegateRunsTheHook()
        {
            using (var log = new HookLog())
            {
                Action<Object> d = Object.Destroy;
                Assert.AreEqual(typeof(MoodyBluesObjects), d.Method.DeclaringType);
                Assert.IsNull(d.Target, "a static hook: no receiver");
                Assert.IsEmpty(log.Hits);

                d(_go);
                Assert.AreEqual(new[] { "Object.Destroy(Object)" }, log.Hits);
                Assert.AreEqual(new[] { "@Destroying" }, log.Notes);
            }
        }

        [Test]
        public void ContravariantAndOverloadSelectingConversionsPickTheRightHook()
        {
            var other = new GameObject("other");
            using (var log = new HookLog())
            {
                Action<GameObject> narrow = Object.Destroy;
                Action<Object, float> timed = Object.Destroy;
                Func<GameObject, GameObject> clone = Object.Instantiate;

                GameObject copy = clone(other);
                timed(copy, 10f);
                narrow(other);

                Assert.AreEqual(new[]
                {
                    "Object.Instantiate<T>(T)",
                    "Object.Destroy(Object,Single)",
                    "Object.Destroy(Object)",
                }, log.Hits);
                Assert.AreEqual(new[] { "@BeginSpawn", "@EndSpawn", "@DestroyScheduled", "@Destroying" }, log.Notes);
                Object.DestroyImmediate(copy);
            }
        }

        [Test]
        public void ParentingDelegatesRunTheirHooks()
        {
            Transform parent = new GameObject("p").transform;
            using (var log = new HookLog())
            {
                Action<Transform> setParent = _go.transform.SetParent;
                Action detach = parent.DetachChildren;
                setParent(parent);
                detach();

                Assert.AreEqual(new[] { "Transform.SetParent(Transform)", "Transform.DetachChildren()" }, log.Hits);
                Assert.AreEqual(new[] { "@ParentChanged", "@ParentChanged" }, log.Notes);
            }

            Object.DestroyImmediate(parent.gameObject);
        }

        [Test]
        public void DelegateOverNullReceiverBehavesLikeUnity()
        {
            GameObject none = null;
            string raw = Outcome(() => IgnoredCalls.Raw.SetActiveDelegate(null));
            string hooked = Outcome(() => { Action<bool> a = none.SetActive; return a; });
            Assert.AreEqual(raw, hooked, "creating a delegate over a null receiver");

            // Whatever creation did, invoking must also agree when a delegate exists.
            Delegate rawDelegate = IgnoredCalls.Raw.SetActiveDelegate(_go);
            Action<bool> hookedDelegate = _go.SetActive;
            rawDelegate.DynamicInvoke(true);
            hookedDelegate(true);
            Assert.IsTrue(_go.activeSelf);
        }

        private static string Outcome(Func<object> call)
        {
            try
            {
                return call() == null ? "null" : "created";
            }
            catch (Exception e)
            {
                return e.GetType().Name;
            }
        }
    }
}
#endif
