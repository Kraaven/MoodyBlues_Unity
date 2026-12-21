#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MoodyBlues.Tests.ObjectHooks.Fixtures;
using NUnit.Framework;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.ObjectHooks
{
    /// <summary>
    /// What each hook tells the recorder: the Destroy rule table, spawn bracketing, async spawns and
    /// "only when it really changed". Plain calls here are rewritten like any game code.
    /// </summary>
    public class ObjectHooksRuleTests
    {
        private const string PrefabAssetPath = "Assets/ObjectHooksTemp.prefab";
        private readonly List<Object> _cleanup = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            MoodyBluesObjects.Observer = null;
            SpawnsInAwake.Armed = false;
            FlipsBackOnEnable.Armed = false;
            LogAssert.ignoreFailingMessages = false;
            foreach (Object o in _cleanup) if (o) Object.DestroyImmediate(o);
            _cleanup.Clear();
            AssetDatabase.DeleteAsset(PrefabAssetPath);
        }

        private T Keep<T>(T o) where T : Object
        {
            _cleanup.Add(o);
            return o;
        }

        // ---------------------------------------------------------------- Destroy rule table

        [UnityTest]
        public IEnumerator OnlyASceneGameObjectCountsAsDestroyed()
        {
            // Unity complains about destroying a Transform or an asset; that is the point of those rows.
            LogAssert.ignoreFailingMessages = true;

            GameObject scene1 = Keep(new GameObject("scene1"));
            GameObject scene2 = Keep(new GameObject("scene2"));
            GameObject scene3 = Keep(new GameObject("scene3"));
            GameObject scene4 = Keep(new GameObject("scene4"));
            GameObject scene5 = Keep(new GameObject("scene5"));
            GameObject scene6 = Keep(new GameObject("scene6", typeof(Light)));
            GameObject persistent = Keep(new GameObject("persistent"));
            Object.DontDestroyOnLoad(persistent);
            GameObject destroyed = new GameObject("destroyed");
            Object.DestroyImmediate(destroyed);
            GameObject sourceForAsset = Keep(new GameObject("asset source"));
            GameObject prefabAsset = PrefabUtility.SaveAsPrefabAsset(sourceForAsset, PrefabAssetPath);
            Material material = Keep(new Material(Shader.Find("Sprites/Default")));
            ScriptableObject scriptable = Keep(ScriptableObject.CreateInstance<ScriptableObject>());
            Light light = scene6.GetComponent<Light>();

            var rows = new List<(string Name, Action Act, string[] Expect)>
            {
                ("Destroy(go)", () => Object.Destroy(scene1), new[] { "@Destroying" }),
                ("Destroy(go, 0)", () => Object.Destroy(scene2, 0f), new[] { "@Destroying" }),
                ("Destroy(go, negative)", () => Object.Destroy(scene3, -1f), new[] { "@Destroying" }),
                ("Destroy(go, 2)", () => Object.Destroy(scene4, 2f), new[] { "@DestroyScheduled" }),
                ("DestroyImmediate(go)", () => Object.DestroyImmediate(scene5), new[] { "@Destroying" }),
                ("Destroy(DontDestroyOnLoad go)", () => Object.Destroy(persistent), new[] { "@Destroying" }),
                ("Destroy(component)", () => Object.Destroy(light), Array.Empty<string>()),
                ("Destroy(transform)", () => Object.Destroy(scene6.transform), Array.Empty<string>()),
                ("Destroy(null)", () => Object.Destroy(null), Array.Empty<string>()),
                ("Destroy(already destroyed)", () => Object.Destroy(destroyed), Array.Empty<string>()),
                ("Destroy(prefab asset)", () => Object.Destroy(prefabAsset), Array.Empty<string>()),
                ("Destroy(material)", () => Object.Destroy(material), Array.Empty<string>()),
                ("Destroy(ScriptableObject)", () => Object.Destroy(scriptable), Array.Empty<string>()),
            };

            foreach (var row in rows)
            {
                using (var log = new HookLog())
                {
                    row.Act();
                    Assert.AreEqual(row.Expect, log.Notes, row.Name);
                    Assert.AreEqual(1, log.Hits.Length, row.Name + ": still exactly one hook");
                }
            }

            yield return null;
            Assert.IsTrue(prefabAsset != null, "the asset must survive: the hook never turns an asset into a destroy");
            Assert.IsTrue(scene1 == null, "Destroy still destroyed the object");
            Assert.IsTrue(scene4 != null, "a scheduled destroy has not happened yet");
        }

        [Test]
        public void DestroyEventNamesTheGameObjectNotItsComponent()
        {
            GameObject go = Keep(new GameObject("target", typeof(Light)));
            using (var log = new HookLog())
            {
                Object.DestroyImmediate(go);
                Assert.AreSame(go, log.Events.Single(e => e.Kind == "@Destroying").First);
            }
        }

        // ---------------------------------------------------------------- Instantiate

        [Test]
        public void SpawnIsBracketedAndNamesOriginalAndClone()
        {
            GameObject prefab = Keep(new GameObject("prefab", typeof(Light)));
            using (var log = new HookLog())
            {
                GameObject clone = Object.Instantiate(prefab);
                Keep(clone);
                Assert.AreEqual(new[] { "@BeginSpawn", "@EndSpawn" }, log.Notes);
                HookEvent end = log.Events.Single(e => e.Kind == "@EndSpawn");
                Assert.AreSame(prefab, end.First);
                Assert.AreSame(clone, end.Second);
            }
        }

        [Test]
        public void SpawnOfAScriptableObjectOrMaterialReportsNothing()
        {
            var scriptable = ScriptableObject.CreateInstance<ScriptableObject>();
            Keep(scriptable);
            using (var log = new HookLog())
            {
                Keep(Object.Instantiate(scriptable));
                Assert.AreEqual(1, log.Hits.Length);
                Assert.IsEmpty(log.Notes);
            }
        }

        [Test]
        public void SpawnOfNullOrDestroyedFailsLikeUnityAndReportsNothing()
        {
            GameObject destroyed = new GameObject("destroyed");
            Object.DestroyImmediate(destroyed);
            using (var log = new HookLog())
            {
                Assert.Throws<ArgumentException>(() => Object.Instantiate((Object)null));
                Assert.Throws<MissingReferenceException>(() => Object.Instantiate(destroyed));
                Assert.IsEmpty(log.Notes, "no Begin without an End, and no half spawn");
            }
        }

        [Test]
        public void ASpawnInsideASpawnIsBracketedInsideIt()
        {
            GameObject child = Keep(new GameObject("child"));
            GameObject prefab = Keep(new GameObject("prefab"));
            SpawnsInAwake spawner = prefab.AddComponent<SpawnsInAwake>();
            spawner.Child = child;
            SpawnsInAwake.Armed = true;
            using (var log = new HookLog())
            {
                GameObject clone = Keep(Object.Instantiate(prefab));
                Assert.AreEqual(new[] { "@BeginSpawn", "@BeginSpawn", "@EndSpawn", "@EndSpawn" }, log.Notes);
                List<HookEvent> ends = log.Events.Where(e => e.Kind == "@EndSpawn").ToList();
                Assert.AreSame(child, ends[0].First, "the inner spawn closes first");
                Assert.AreSame(prefab, ends[1].First);
                Assert.AreSame(clone, ends[1].Second);
                foreach (SpawnsInAwake s in Object.FindObjectsByType<SpawnsInAwake>(FindObjectsInactive.Include)) Keep(s.gameObject);
            }
        }

        [Test]
        public void SpawnStaysBalancedWhenUnityThrowsAfterBeginning()
        {
            GameObject prefab = Keep(new GameObject("prefab"));
            using (var log = new HookLog())
            {
                // Unity refuses Instantiate off the main thread, after the hook has already begun the spawn.
                Exception thrown = null;
                Task.Run(() =>
                {
                    try
                    {
                        Object.Instantiate(prefab);
                    }
                    catch (Exception e)
                    {
                        thrown = e;
                    }
                }).Wait();

                Assert.IsInstanceOf<UnityException>(thrown);
                Assert.AreEqual(new[] { "@BeginSpawn", "@EndSpawn" }, log.Notes, "Begin must always be closed by an End");
                HookEvent end = log.Events.Single(e => e.Kind == "@EndSpawn");
                Assert.AreSame(prefab, end.First);
                Assert.IsNull(end.Second, "no clone when Unity threw");
            }
        }

        [UnityTest]
        public IEnumerator AsyncSpawnIsReportedWhenItCompletes()
        {
            GameObject prefab = Keep(new GameObject("prefab", typeof(Light)));
            Light component = prefab.GetComponent<Light>();
            using (var log = new HookLog())
            {
                AsyncInstantiateOperation<GameObject> op = Object.InstantiateAsync(prefab, 3);
                Assert.IsEmpty(log.Notes, "nothing is known until the operation finishes");
                yield return op;
                // The completed event is raised a frame after the operation reports done.
                yield return null;
                foreach (GameObject made in op.Result) Keep(made);

                string[] spawned = log.Notes;
                Assert.AreEqual(Enumerable.Repeat("@Spawned", 3), spawned);
                Assert.IsTrue(log.Events.Where(e => e.Kind == "@Spawned").All(e => e.First == prefab));
                CollectionAssert.AreEquivalent(op.Result, log.Events.Where(e => e.Kind == "@Spawned").Select(e => e.Second).ToArray());

                // A Component original resolves to its GameObject, for the original and the clones alike.
                log.Clear();
                AsyncInstantiateOperation<Light> lights = Object.InstantiateAsync(component);
                yield return lights;
                yield return null;
                foreach (Light l in lights.Result) Keep(l.gameObject);
                HookEvent one = log.Events.Single(e => e.Kind == "@Spawned");
                Assert.AreSame(prefab, one.First);
                Assert.AreSame(lights.Result[0].gameObject, one.Second);
            }
        }

        [UnityTest]
        public IEnumerator CancelledAsyncSpawnReportsOnlyWhatWasMade()
        {
            GameObject prefab = Keep(new GameObject("prefab"));
            using (var log = new HookLog())
            {
                AsyncInstantiateOperation<GameObject> op = Object.InstantiateAsync(prefab, 50);
                op.Cancel();
                yield return op;
                yield return null;
                yield return null;

                GameObject[] result = op.Result ?? Array.Empty<GameObject>();
                foreach (GameObject made in result) if (made) Keep(made);
                Assert.AreEqual(result.Count(r => r), log.Notes.Count(n => n == "@Spawned"),
                    "one Spawned per clone that exists, none for the ones cancelled");
            }
        }

        // ---------------------------------------------------------------- Changed only

        [Test]
        public void ActivityIsReportedOnlyWhenItChanges()
        {
            GameObject go = Keep(new GameObject("go"));
            using (var log = new HookLog())
            {
                go.SetActive(true);
                Assert.IsEmpty(log.Notes, "already active");
                go.SetActive(false);
                Assert.AreEqual(new[] { "@ActiveChanged" }, log.Notes);
                log.Clear();
                go.SetActive(false);
                Assert.IsEmpty(log.Notes, "already inactive");
            }
        }

        [Test]
        public void ActivityIsJudgedByTheStateTheCallEndedIn()
        {
            GameObject go = Keep(new GameObject("go"));
            go.SetActive(false);
            go.AddComponent<FlipsBackOnEnable>();
            FlipsBackOnEnable.Armed = true;
            using (var log = new HookLog())
            {
                go.SetActive(true);
                Assert.IsFalse(go.activeSelf, "OnEnable switched it off again");
                Assert.AreEqual(new[] { "GameObject.SetActive(Boolean)", "GameObject.SetActive(Boolean)" }, log.Hits);
                Assert.AreEqual(new[] { "@ActiveChanged" }, log.Notes, "only the inner change is real; the outer ended where it began");
            }
        }

        [Test]
        public void BulkActivityReportsEachObjectThatChanged()
        {
            GameObject on = Keep(new GameObject("on"));
            GameObject off = Keep(new GameObject("off"));
            off.SetActive(false);
            using (var log = new HookLog())
            {
                ReadOnlySpan<EntityId> ids = new[] { on.GetEntityId(), off.GetEntityId() };
                GameObject.SetGameObjectsActive(ids, true);
                Assert.AreEqual(new[] { "@ActiveChanged" }, log.Notes);
                Assert.AreSame(off, log.Events.Single(e => e.Kind == "@ActiveChanged").First);

                log.Clear();
                var native = new NativeArray<EntityId>(2, Allocator.Temp);
                native[0] = on.GetEntityId();
                native[1] = off.GetEntityId();
                GameObject.SetGameObjectsActive(native, false);
                native.Dispose();
                Assert.AreEqual(new[] { "@ActiveChanged", "@ActiveChanged" }, log.Notes);
            }
        }

        [Test]
        public void ParentIsReportedOnlyWhenItChanges()
        {
            Transform a = Keep(new GameObject("a")).transform;
            Transform b = Keep(new GameObject("b")).transform;
            using (var log = new HookLog())
            {
                a.SetParent(null);
                Assert.IsEmpty(log.Notes, "already a root");
                a.SetParent(b);
                Assert.AreEqual(new[] { "@ParentChanged" }, log.Notes);
                log.Clear();
                a.SetParent(b, false);
                a.parent = b;
                Assert.IsEmpty(log.Notes, "same parent again");
                a.parent = null;
                Assert.AreEqual(new[] { "@ParentChanged" }, log.Notes);
                Assert.AreSame(a, log.Events.Single(e => e.Kind == "@ParentChanged").First);
            }
        }

        [Test]
        public void DetachChildrenReportsEveryChildAndNothingWhenThereAreNone()
        {
            Transform parent = Keep(new GameObject("parent")).transform;
            Transform[] kids = Enumerable.Range(0, 3).Select(i => Keep(new GameObject("kid" + i)).transform).ToArray();
            foreach (Transform k in kids) k.SetParent(parent);
            using (var log = new HookLog())
            {
                parent.DetachChildren();
                Assert.AreEqual(3, log.Notes.Count(n => n == "@ParentChanged"));
                CollectionAssert.AreEquivalent(kids, log.Events.Where(e => e.Kind == "@ParentChanged").Select(e => e.First).ToArray());

                log.Clear();
                parent.DetachChildren();
                Assert.IsEmpty(log.Notes);
            }
        }

        // ---------------------------------------------------------------- Audited only

        [Test]
        public void ConstructionIsBracketedAsASpawnAndInstantiateGameObjectsIsAuditedOnly()
        {
            GameObject prefab = Keep(new GameObject("prefab"));
            using (var log = new HookLog())
            {
                GameObject a = Keep(new GameObject());
                GameObject b = Keep(new GameObject("b"));
                GameObject c = Keep(new GameObject("c", typeof(Light)));
                GameObject d = Keep(GameObject.CreatePrimitive(PrimitiveType.Cube));
                Assert.AreEqual(Enumerable.Repeat(new[] { "@BeginSpawn", "@EndCreate" }, 4).SelectMany(n => n), log.Notes);
                CollectionAssert.AreEqual(new Object[] { a, b, c, d }, log.Events.Where(e => e.Kind == "@EndCreate").Select(e => e.First).ToArray());

                log.Clear();
                var ids = new NativeArray<EntityId>(2, Allocator.Temp);
                var transformIds = new NativeArray<EntityId>(2, Allocator.Temp);
                GameObject.InstantiateGameObjects(prefab.GetEntityId(), 2, ids, transformIds, SceneManager.GetActiveScene());
                foreach (EntityId id in ids) if (Resources.EntityIdToObject(id) is GameObject made) Keep(made);
                Assert.AreEqual(2, log.Notes.Count(n => n == "@CreatedUnsupported"));
                ids.Dispose();
                transformIds.Dispose();
            }
        }

        [Test]
        public void TransformHandleCallsAreHookedButReportNothing()
        {
            Transform parent = Keep(new GameObject("parent")).transform;
            Transform child = Keep(new GameObject("child")).transform;
            using (var log = new HookLog())
            {
                TransformHandle handle = child.transformHandle;
                handle.SetParent(parent.transformHandle);
                Assert.AreEqual(new[] { "TransformHandle.SetParent(TransformHandle)" }, log.Hits);
                Assert.IsEmpty(log.Notes, "a handle has no Transform to name");
                Assert.AreSame(parent, child.parent, "the real call still happened");
            }
        }
    }
}
#endif
