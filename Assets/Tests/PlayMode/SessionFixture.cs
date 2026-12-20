using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>Moves its object in Awake or Start, like a script that randomises a position.</summary>
    public sealed class TestMover : MonoBehaviour
    {
        public bool InAwake = true;
        public Vector3 Target = new Vector3(7.5f, 1.25f, -3f);

        private void Awake()
        {
            if (InAwake) transform.position = Target;
        }

        private void Start()
        {
            if (!InAwake) transform.position = Target;
        }
    }

    /// <summary>Spawns a prefab in Awake the way the hooked Instantiate does.</summary>
    public sealed class TestSpawner : MonoBehaviour
    {
        public GameObject Prefab;

        private void Awake()
        {
            GameObject clone = null;
            ObjectEvents.BeginSpawn();
            try { clone = Instantiate(Prefab); }
            finally { ObjectEvents.EndSpawn(Prefab, clone); }
        }
    }

    /// <summary>Destroys another object in Awake the way the hooked Destroy does.</summary>
    public sealed class TestDestroyer : MonoBehaviour
    {
        public GameObject Victim;

        private void Awake()
        {
            ObjectEvents.Destroying(Victim);
            Destroy(Victim);
        }
    }

    /// <summary>Spawns <see cref="Child"/> under itself in Awake, but only while armed (the prefab source's own Awake must not).</summary>
    public sealed class TestNestedSpawner : MonoBehaviour
    {
        public static bool Armed;
        public static GameObject Child;

        private void Awake()
        {
            if (!Armed) return;
            GameObject clone = null;
            ObjectEvents.BeginSpawn();
            try { clone = Instantiate(Child, transform); }
            finally { ObjectEvents.EndSpawn(Child, clone); }
        }
    }

    /// <summary>Sets its x to the frame number in LateUpdate: an ordinary script at the default order.</summary>
    public sealed class TestLateMover : MonoBehaviour
    {
        private void LateUpdate()
        {
            transform.position = new Vector3(Time.frameCount % 100, 0f, 0f);
        }
    }

    /// <summary>Runs a callback in LateUpdate after everything else, standing in for "end of frame" (WaitForEndOfFrame does not fire in batch mode).</summary>
    [DefaultExecutionOrder(32000)]
    public sealed class TestLastLateUpdate : MonoBehaviour
    {
        public Action Callback;
        private void LateUpdate() => Callback?.Invoke();
    }

    /// <summary>One decoded wire event.</summary>
    public struct WireEvent
    {
        public byte Type;
        public ushort Id;
        public ushort Template; // InstantiateObject
        public ushort Parent;   // InstantiateObject, ReparentObject
        public byte[] Raw;
        public Vector3 Position; // transform events
        public bool IsTransform => Type >= 1 && Type <= 23;
    }

    /// <summary>
    /// Builds a scene in code and runs the real session manager over it, with no connection: events go
    /// to a streamer that was never connected, and its buffer is decoded.
    /// </summary>
    public abstract class SessionFixture
    {
        protected Scene TestScene;
        protected MoodyBluesStreamer Streamer;
        protected MoodyBluesSessionManager Manager;
        private readonly List<Object> _cleanup = new();

        [UnitySetUp]
        public IEnumerator BaseSetUp()
        {
            SceneIdentity.OverrideForTests = "mb-test-scene";
            TestScene = SceneManager.CreateScene("MBTest_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            SceneManager.SetActiveScene(TestScene);
            Streamer = new MoodyBluesStreamer(new Uri("ws://localhost:1/stream"), "token", 40f);
            yield return null;
        }

        [UnityTearDown]
        public IEnumerator BaseTearDown()
        {
            MoodyBluesAudit.Enabled = false;
            SceneIdentity.OverrideForTests = null;
            TestNestedSpawner.Armed = false;

            foreach (GameObject root in TestScene.GetRootGameObjects()) Object.Destroy(root);
            yield return null;

            Streamer?.Dispose();
            foreach (Object o in _cleanup) if (o != null) Object.Destroy(o);
            if (TestScene.IsValid() && TestScene.isLoaded) yield return SceneManager.UnloadSceneAsync(TestScene);
        }

        protected GameObject Inactive(string name, Transform parent = null)
        {
            var go = new GameObject(name);
            if (parent != null) go.transform.SetParent(parent, false);
            go.SetActive(false);
            return go;
        }

        protected GameObject Child(string name, Transform parent, Vector3? position = null)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            if (position.HasValue) go.transform.localPosition = position.Value;
            return go;
        }

        /// <summary>A manager on a child of <paramref name="parent"/> that records in Custom mode, so nothing ever connects.</summary>
        protected MoodyBluesSessionManager AddManager(Transform parent)
        {
            GameObject go = Child("Manager", parent);
            var manager = go.AddComponent<MoodyBluesSessionManager>();

            var config = ScriptableObject.CreateInstance<MoodyBluesClientConfig>();
            SetField(config, "recordingMode", RecordingMode.Custom);
            SetField(manager, "config", config);
            SetField(manager, "captureHz", 120f);
            _cleanup.Add(config);
            Manager = manager;
            return manager;
        }

        protected MoodyBluesRuntimeManager AddRuntimeManager(Transform parent, params GameObject[] prefabs)
        {
            GameObject go = Child("RuntimeManager", parent);
            var runtime = go.AddComponent<MoodyBluesRuntimeManager>();
            var library = ScriptableObject.CreateInstance<MoodyBluesPrefabLibrary>();
            library.SetCollected(prefabs);
            SetField(runtime, "library", library);
            _cleanup.Add(library);
            return runtime;
        }

        protected string WalkHash(MoodyBluesRuntimeManager virtualHost, out int count)
        {
            var nodes = new List<SceneWalk.Node>();
            SceneWalk.Collect(TestScene, nodes, virtualHost != null ? virtualHost.transform : null, virtualHost != null ? virtualHost.Prefabs : null);
            count = nodes.Count;
            return SceneHasher.ComputeStructuralHash(TestScene.name, nodes);
        }

        protected static void SetField(object target, string name, object value)
        {
            for (Type t = target.GetType(); t != null; t = t.BaseType)
            {
                FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (f == null) continue;
                f.SetValue(target, value);
                return;
            }
            throw new MissingFieldException(target.GetType().Name, name);
        }

        // ---- Wire decoding --------------------------------------------------------------------

        private static readonly int[] TransformSizes =
        {
            0,
            Serializer.TruePositionSize, Serializer.TrueRotationSize, Serializer.TrueRotationSingleAxisSize,
            Serializer.TrueScaleSize, Serializer.TrueUniformScaleSize, Serializer.DeltaPositionSize,
            Serializer.DeltaRotationSize, Serializer.DeltaRotationSingleAxisSize, Serializer.DeltaScaleSize,
            Serializer.DeltaUniformScaleSize, Serializer.TrueTransformSize, Serializer.TruePositionRotationSize,
            Serializer.TrueRotationScaleSize, Serializer.TruePositionScaleSize,
            Serializer.TruePositionRotationUniformScaleSize, Serializer.TruePositionRotationSingleAxisSize,
            Serializer.DeltaTransformSize, Serializer.DeltaPositionRotationSize, Serializer.DeltaRotationScaleSize,
            Serializer.DeltaPositionScaleSize, Serializer.DeltaPositionRotationSingleAxisSize,
            Serializer.DeltaPositionUniformScaleSize, Serializer.DeltaRotationUniformScaleSize,
        };

        protected static List<WireEvent> Decode(byte[] bytes)
        {
            var events = new List<WireEvent>();
            int i = 0;
            while (i < bytes.Length)
            {
                byte type = bytes[i];
                var ev = new WireEvent { Type = type };
                int size;
                if (type >= 1 && type <= 23)
                {
                    size = TransformSizes[type];
                    ev.Id = BitConverter.ToUInt16(bytes, i + 1);
                    Serializer.TryApplyTransformEvent(new ReadOnlySpan<byte>(bytes, i, size), Vector3.zero, Quaternion.identity, Vector3.one, out ev.Position, out _, out _);
                }
                else if (type == (byte)Serializer.EventType.TimeStamp) size = Serializer.TimeStampSize;
                else if (type == (byte)Serializer.EventType.ShowObject || type == (byte)Serializer.EventType.HideObject || type == (byte)Serializer.EventType.DeleteObject)
                {
                    size = 3;
                    ev.Id = BitConverter.ToUInt16(bytes, i + 1);
                }
                else if (type == (byte)Serializer.EventType.InstantiateObject)
                {
                    size = Serializer.InstantiateObjectSize;
                    ev.Id = BitConverter.ToUInt16(bytes, i + 1);
                    ev.Template = BitConverter.ToUInt16(bytes, i + 3);
                    ev.Parent = BitConverter.ToUInt16(bytes, i + 5);
                }
                else if (type == (byte)Serializer.EventType.ReparentObject)
                {
                    size = Serializer.ReparentObjectSize;
                    ev.Id = BitConverter.ToUInt16(bytes, i + 1);
                    ev.Parent = BitConverter.ToUInt16(bytes, i + 3);
                }
                else throw new InvalidOperationException($"Unexpected event type {type} at byte {i}");

                ev.Raw = new ArraySegment<byte>(bytes, i, size).ToArray();
                events.Add(ev);
                i += size;
            }
            return events;
        }

        protected List<WireEvent> Buffered() => Decode(Streamer.PeekBufferedForTests());

        protected static int Count(List<WireEvent> events, Serializer.EventType type) =>
            events.FindAll(e => e.Type == (byte)type).Count;

        protected ushort IdOf(Component c)
        {
            Assert.IsTrue(Manager.TryGetIdForTransform(c.transform, out ushort id), $"'{c.name}' is not tracked");
            return id;
        }
    }
}
