#if UNITY_EDITOR
using System;
using MoodyBlues.Tests.ObjectHooks.Fixtures;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.ObjectHooks
{
    /// <summary>
    /// A hooked call must fail exactly like the raw Unity call: same exception type and message, and no
    /// exception where Unity throws none. The raw side is IgnoredCalls.Raw, an unhooked copy of each call.
    /// </summary>
    public class ObjectHooksExceptionTests
    {
        private GameObject _live;
        private GameObject _gone;

        [SetUp]
        public void SetUp()
        {
            _live = new GameObject("live");
            _gone = new GameObject("gone");
            Object.DestroyImmediate(_gone);
        }

        [TearDown]
        public void TearDown()
        {
            MoodyBluesObjects.Observer = null;
            if (_live) Object.DestroyImmediate(_live);
        }

        private static string Outcome(Action call)
        {
            try
            {
                call();
                return "no exception";
            }
            catch (Exception e)
            {
                return e.GetType().FullName + ": " + e.Message;
            }
        }

        [Test]
        public void SetActiveOnNullAndOnDestroyed()
        {
            GameObject none = null;
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.SetActive(none, true)), Outcome(() => none.SetActive(true)));
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.SetActive(_gone, true)), Outcome(() => _gone.SetActive(true)));
            StringAssert.StartsWith("System.NullReferenceException", Outcome(() => none.SetActive(true)));
            StringAssert.StartsWith("UnityEngine.MissingReferenceException", Outcome(() => _gone.SetActive(true)));
        }

        [Test]
        public void InstantiateOfNullAndOfDestroyed()
        {
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.Instantiate(null)), Outcome(() => Object.Instantiate((Object)null)));
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.Instantiate(_gone)), Outcome(() => Object.Instantiate((Object)_gone)));
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.Instantiate(_gone)), Outcome(() => Object.Instantiate(_gone)));
            StringAssert.StartsWith("System.ArgumentException", Outcome(() => Object.Instantiate((Object)null)));
        }

        [Test]
        public void SetParentOnNullAndOnDestroyed()
        {
            Transform none = null;
            Transform parent = _live.transform;
            GameObject other = new GameObject("other");
            Transform goneTransform = other.transform;
            Object.DestroyImmediate(other);

            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.SetParent(none, parent)), Outcome(() => none.SetParent(parent)));
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.SetParent(goneTransform, parent)), Outcome(() => goneTransform.SetParent(parent)));
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.SetParent(_live.transform, goneTransform)), Outcome(() => _live.transform.SetParent(goneTransform)));
        }

        [Test]
        public void DestroyOfNullAndOfDestroyedThrowsNothing()
        {
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.Destroy(null)), Outcome(() => Object.Destroy(null)));
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.Destroy(_gone)), Outcome(() => Object.Destroy(_gone)));
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.DestroyImmediate(null)), Outcome(() => Object.DestroyImmediate(null)));
            Assert.AreEqual("no exception", Outcome(() => Object.Destroy(null)));
        }

        [Test]
        public void ReturnValuesAreUnityOwn()
        {
            GameObject prefab = _live;
            GameObject clone = Object.Instantiate(prefab, new Vector3(4, 5, 6), Quaternion.Euler(0, 90, 0));
            Assert.AreNotSame(prefab, clone);
            Assert.AreEqual(prefab.name + "(Clone)", clone.name);
            Assert.AreEqual(new Vector3(4, 5, 6), clone.transform.position);
            Assert.AreEqual(90f, clone.transform.eulerAngles.y, 0.01f);
            Object.DestroyImmediate(clone);

            // A Component original returns a Component of the same type.
            var withLight = new GameObject("l", typeof(Light));
            Light copy = Object.Instantiate(withLight.GetComponent<Light>());
            Assert.IsInstanceOf<Light>(copy);
            Object.DestroyImmediate(copy.gameObject);
            Object.DestroyImmediate(withLight);
        }

        [Test]
        public void DelegateOverNullReceiverFailsLikeUnity()
        {
            GameObject none = null;
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.SetActiveDelegate(null)), Outcome(() =>
            {
                Action<bool> a = none.SetActive;
                GC.KeepAlive(a);
            }));
            Transform noTransform = null;
            Assert.AreEqual(Outcome(() => IgnoredCalls.Raw.DetachDelegate(null)), Outcome(() =>
            {
                Action a = noTransform.DetachChildren;
                GC.KeepAlive(a);
            }));
        }
    }
}
#endif
