#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.ObjectHooks
{
    /// <summary>
    /// Plain C# calls to every callable overload, compiled in this opted-in assembly and rewritten by
    /// the post-processor. Each must enter exactly one hook, and it must be the hook for that overload.
    /// The expected text is written here by hand, independently of the hooks' own strings.
    /// </summary>
    public class ObjectHooksOverloadTests
    {
        private GameObject _prefab;
        private GameObject _target;
        private Transform _parent;
        private readonly List<Object> _cleanup = new List<Object>();

        private sealed class Case
        {
            public string Signature;
            public Action Act;
        }

        [SetUp]
        public void SetUp()
        {
            _prefab = new GameObject("prefab");
            _target = new GameObject("target");
            _parent = new GameObject("parent").transform;
        }

        [TearDown]
        public void TearDown()
        {
            MoodyBluesObjects.Observer = null;
            foreach (Object o in _cleanup) if (o) Object.DestroyImmediate(o);
            _cleanup.Clear();
            if (_prefab) Object.DestroyImmediate(_prefab);
            if (_target) Object.DestroyImmediate(_target);
            if (_parent) Object.DestroyImmediate(_parent.gameObject);
            foreach (GameObject root in SceneManager.GetActiveScene().GetRootGameObjects())
            {
                if (root.name.StartsWith("Primitive") || root.name == "New Game Object" || root.name == "prefab(Clone)" || root.name == "x" || root.name == "") Object.DestroyImmediate(root);
            }
        }

        private T Keep<T>(T o) where T : Object
        {
            _cleanup.Add(o);
            return o;
        }

        private IEnumerable<Case> Cases()
        {
            GameObject prefab = _prefab;
            Transform parent = _parent;
            GameObject target = _target;
            Scene scene = SceneManager.GetActiveScene();
            var parameters = default(InstantiateParameters);
            Vector3 v = Vector3.zero;
            Quaternion q = Quaternion.identity;

            // Object.Instantiate, six non-generic overloads (the argument is typed Object to select them).
            Object original = prefab;
            yield return new Case { Signature = "Object.Instantiate(Object)", Act = () => Keep(Object.Instantiate(original)) };
            yield return new Case { Signature = "Object.Instantiate(Object,Scene)", Act = () => Keep(Object.Instantiate(original, scene)) };
            yield return new Case { Signature = "Object.Instantiate(Object,Transform)", Act = () => Keep(Object.Instantiate(original, parent)) };
            yield return new Case { Signature = "Object.Instantiate(Object,Transform,Boolean)", Act = () => Keep(Object.Instantiate(original, parent, false)) };
            yield return new Case { Signature = "Object.Instantiate(Object,Vector3,Quaternion)", Act = () => Keep(Object.Instantiate(original, v, q)) };
            yield return new Case { Signature = "Object.Instantiate(Object,Vector3,Quaternion,Transform)", Act = () => Keep(Object.Instantiate(original, v, q, parent)) };

            // Seven generic overloads.
            yield return new Case { Signature = "Object.Instantiate<T>(T)", Act = () => Keep(Object.Instantiate(prefab)) };
            yield return new Case { Signature = "Object.Instantiate<T>(T,InstantiateParameters)", Act = () => Keep(Object.Instantiate(prefab, parameters)) };
            yield return new Case { Signature = "Object.Instantiate<T>(T,Transform)", Act = () => Keep(Object.Instantiate(prefab, parent)) };
            yield return new Case { Signature = "Object.Instantiate<T>(T,Transform,Boolean)", Act = () => Keep(Object.Instantiate(prefab, parent, false)) };
            yield return new Case { Signature = "Object.Instantiate<T>(T,Vector3,Quaternion)", Act = () => Keep(Object.Instantiate(prefab, v, q)) };
            yield return new Case { Signature = "Object.Instantiate<T>(T,Vector3,Quaternion,InstantiateParameters)", Act = () => Keep(Object.Instantiate(prefab, v, q, parameters)) };
            yield return new Case { Signature = "Object.Instantiate<T>(T,Vector3,Quaternion,Transform)", Act = () => Keep(Object.Instantiate(prefab, v, q, parent)) };

            // Seventeen InstantiateAsync overloads. The operations are cancelled: only the call matters here.
            foreach (Case c in AsyncCases(prefab, parent, parameters)) yield return c;

            // Destroy family. The victims are made here, before the case runs, so constructing them is not counted.
            GameObject victim1 = Keep(new GameObject("victim"));
            GameObject victim2 = Keep(new GameObject("victim"));
            GameObject victim3 = Keep(new GameObject("victim"));
            GameObject victim4 = Keep(new GameObject("victim"));
            GameObject victim5 = Keep(new GameObject("victim"));
            GameObject victim6 = Keep(new GameObject("victim"));
            yield return new Case { Signature = "Object.Destroy(Object)", Act = () => Object.Destroy(victim1) };
            yield return new Case { Signature = "Object.Destroy(Object,Single)", Act = () => Object.Destroy(victim2, 5f) };
            yield return new Case { Signature = "Object.DestroyImmediate(Object)", Act = () => Object.DestroyImmediate(victim3) };
            yield return new Case { Signature = "Object.DestroyImmediate(Object,Boolean)", Act = () => Object.DestroyImmediate(victim4, false) };
#pragma warning disable CS0618
            yield return new Case { Signature = "Object.DestroyObject(Object)", Act = () => Object.DestroyObject(victim5) };
            yield return new Case { Signature = "Object.DestroyObject(Object,Single)", Act = () => Object.DestroyObject(victim6, 5f) };
#pragma warning restore CS0618

            // Activation. SetActiveRecursively, the active setter and the int-based bulk calls are
            // compile errors in this Unity version, so no source can reach them (see the coverage test).
            yield return new Case { Signature = "GameObject.SetActive(Boolean)", Act = () => target.SetActive(false) };
            yield return new Case
            {
                Signature = "GameObject.SetGameObjectsActive(ReadOnlySpan<EntityId>,Boolean)",
                Act = () =>
                {
                    ReadOnlySpan<EntityId> ids = new[] { target.GetEntityId() };
                    GameObject.SetGameObjectsActive(ids, false);
                },
            };
            yield return new Case
            {
                Signature = "GameObject.SetGameObjectsActive(NativeArray<EntityId>,Boolean)",
                Act = () =>
                {
                    var ids = new NativeArray<EntityId>(1, Allocator.Temp);
                    ids[0] = target.GetEntityId();
                    GameObject.SetGameObjectsActive(ids, false);
                    ids.Dispose();
                },
            };

            // Parenting.
            yield return new Case { Signature = "Transform.SetParent(Transform)", Act = () => target.transform.SetParent(parent) };
            yield return new Case { Signature = "Transform.SetParent(Transform,Boolean)", Act = () => target.transform.SetParent(parent, true) };
            yield return new Case { Signature = "Transform.set_parent(Transform)", Act = () => target.transform.parent = parent };
            yield return new Case { Signature = "Transform.DetachChildren()", Act = () => parent.DetachChildren() };

            // TransformHandle (audited only).
            yield return new Case { Signature = "TransformHandle.SetParent(TransformHandle)", Act = () => { var h = target.transformHandle; h.SetParent(parent.transformHandle); } };
            yield return new Case { Signature = "TransformHandle.SetParent(TransformHandle,Boolean)", Act = () => { var h = target.transformHandle; h.SetParent(parent.transformHandle, true); } };
            yield return new Case { Signature = "TransformHandle.set_parent(TransformHandle)", Act = () => { var h = target.transformHandle; h.parent = parent.transformHandle; } };
            yield return new Case { Signature = "TransformHandle.DetachChildren()", Act = () => { var h = parent.transformHandle; h.DetachChildren(); } };

            // Construction.
            yield return new Case { Signature = "GameObject..ctor()", Act = () => Keep(new GameObject()) };
            yield return new Case { Signature = "GameObject..ctor(String)", Act = () => Keep(new GameObject("x")) };
            yield return new Case { Signature = "GameObject..ctor(String,Type[])", Act = () => Keep(new GameObject("x", typeof(BoxCollider), typeof(Rigidbody))) };
            yield return new Case { Signature = "GameObject.CreatePrimitive(PrimitiveType)", Act = () => Keep(GameObject.CreatePrimitive(PrimitiveType.Cube)) };
            yield return new Case
            {
                Signature = "GameObject.InstantiateGameObjects(EntityId,Int32,NativeArray<EntityId>,NativeArray<EntityId>,Scene)",
                Act = () =>
                {
                    var ids = new NativeArray<EntityId>(1, Allocator.Temp);
                    var transformIds = new NativeArray<EntityId>(1, Allocator.Temp);
                    GameObject.InstantiateGameObjects(prefab.GetEntityId(), 1, ids, transformIds, scene);
                    if (Resources.EntityIdToObject(ids[0]) is GameObject made) Keep(made);
                    ids.Dispose();
                    transformIds.Dispose();
                },
            };
        }

        private IEnumerable<Case> AsyncCases(GameObject prefab, Transform parent, InstantiateParameters parameters)
        {
            Vector3 v = Vector3.zero;
            Quaternion q = Quaternion.identity;
            CancellationToken token = default;
            var positions = new[] { Vector3.zero };
            var rotations = new[] { Quaternion.identity };

            Case Async(string signature, Func<AsyncInstantiateOperation<GameObject>> call) => new Case
            {
                Signature = "Object.InstantiateAsync<T>" + signature,
                Act = () => call().Cancel(),
            };

            yield return Async("(T)", () => Object.InstantiateAsync(prefab));
            yield return Async("(T,Int32)", () => Object.InstantiateAsync(prefab, 1));
            yield return Async("(T,Int32,ReadOnlySpan<Vector3>,ReadOnlySpan<Quaternion>)", () => Object.InstantiateAsync(prefab, 1, positions, rotations));
            yield return Async("(T,Int32,ReadOnlySpan<Vector3>,ReadOnlySpan<Quaternion>,InstantiateParameters,CancellationToken)", () => Object.InstantiateAsync(prefab, 1, positions, rotations, parameters, token));
            yield return Async("(T,Int32,InstantiateParameters,CancellationToken)", () => Object.InstantiateAsync(prefab, 1, parameters, token));
            yield return Async("(T,Int32,Transform)", () => Object.InstantiateAsync(prefab, 1, parent));
            yield return Async("(T,Int32,Transform,ReadOnlySpan<Vector3>,ReadOnlySpan<Quaternion>)", () => Object.InstantiateAsync(prefab, 1, parent, positions, rotations));
            yield return Async("(T,Int32,Transform,ReadOnlySpan<Vector3>,ReadOnlySpan<Quaternion>,CancellationToken)", () => Object.InstantiateAsync(prefab, 1, parent, positions, rotations, token));
            yield return Async("(T,Int32,Transform,Vector3,Quaternion)", () => Object.InstantiateAsync(prefab, 1, parent, v, q));
            yield return Async("(T,Int32,Transform,Vector3,Quaternion,CancellationToken)", () => Object.InstantiateAsync(prefab, 1, parent, v, q, token));
            yield return Async("(T,Int32,Vector3,Quaternion)", () => Object.InstantiateAsync(prefab, 1, v, q));
            yield return Async("(T,Int32,Vector3,Quaternion,InstantiateParameters,CancellationToken)", () => Object.InstantiateAsync(prefab, 1, v, q, parameters, token));
            yield return Async("(T,InstantiateParameters,CancellationToken)", () => Object.InstantiateAsync(prefab, parameters, token));
            yield return Async("(T,Transform)", () => Object.InstantiateAsync(prefab, parent));
            yield return Async("(T,Transform,Vector3,Quaternion)", () => Object.InstantiateAsync(prefab, parent, v, q));
            yield return Async("(T,Vector3,Quaternion)", () => Object.InstantiateAsync(prefab, v, q));
            yield return Async("(T,Vector3,Quaternion,InstantiateParameters,CancellationToken)", () => Object.InstantiateAsync(prefab, v, q, parameters, token));
        }

        [Test]
        public void EveryCallableOverloadEntersExactlyItsOwnHook()
        {
            var wrong = new List<string>();
            var seen = new HashSet<string>();
            int index = 0;
            foreach (Case c in Cases())
            {
                using (var log = new HookLog())
                {
                    c.Act();
                    string[] hits = log.Hits;
                    if (hits.Length != 1 || hits[0] != c.Signature)
                        wrong.Add($"#{index} expected exactly [{c.Signature}] but got [{string.Join(" | ", hits)}]");
                }

                Assert.IsTrue(seen.Add(c.Signature), "duplicate case " + c.Signature);
                index++;
            }

            Assert.IsEmpty(wrong, string.Join("\n", wrong));

            // The 56 cases are the callable overloads: all the coverage test says exist, minus the ones no source can call.
            Assert.AreEqual(ObjectHooksSignatures.Hooks(), seen.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
                "the hand-written cases and the hooks cover different overload sets");
        }
    }
}
#endif
