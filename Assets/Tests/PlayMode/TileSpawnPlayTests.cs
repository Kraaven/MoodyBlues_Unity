using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.PlayMode
{
    /// <summary>Many clones of multi-part tile prefabs spawned during a recording, some then animated into place.</summary>
    [TestFixture]
    public sealed class TileSpawnPlayTests : SessionFixture
    {
        private const int TemplateCount = 15;
        private const int CloneCount = 400;
        private const int PartCount = 5; // the root and its children, one of them nested
        private const float SpawnSeconds = 3f;
        private const float DropHeight = 5f;

        private static GameObject Tile(int index, Transform parent)
        {
            var root = new GameObject("Tile" + index);
            root.transform.SetParent(parent, false);
            for (int i = 0; i < PartCount - 1; i++)
            {
                var part = new GameObject("Part" + i);
                part.transform.SetParent(i == PartCount - 2 ? root.transform.GetChild(0) : root.transform, false);
                part.transform.localPosition = new Vector3(0.2f * i, 0.1f, 0f);
            }
            return root;
        }

        [UnityTest]
        public IEnumerator ManyMultiPartTiles_SpawnedAndAnimated_AreAllRecordedWithTheirPoses()
        {
            GameObject rootObject = Inactive("Root");
            var tiles = new GameObject[TemplateCount];
            for (int i = 0; i < TemplateCount; i++) tiles[i] = Tile(i, rootObject.transform);
            AddRuntimeManager(rootObject.transform, tiles);
            AddManager(rootObject.transform);
            rootObject.SetActive(true);
            yield return null;
            Manager.AttachStreamerForTests(Streamer);

            var clones = new List<GameObject>(CloneCount);
            var targets = new List<Vector3>(CloneCount);
            var instantiate = new Stopwatch();
            var record = new Stopwatch();
            long instantiateBytes = 0, recordBytes = 0;

            using (ProfilerRecorder allocated = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame"))
            {
                double start = Time.realtimeSinceStartupAsDouble;
                while (clones.Count < CloneCount)
                {
                    double elapsed = Time.realtimeSinceStartupAsDouble - start;
                    int due = Mathf.Min(CloneCount, 1 + (int)(elapsed / SpawnSeconds * CloneCount));
                    while (clones.Count < due)
                    {
                        int n = clones.Count;
                        GameObject tile = tiles[n % TemplateCount];
                        var target = new Vector3(n % 20 * 1.5f, 0f, n / 20 * 1.5f);
                        // Every fourth tile starts above its place and is animated down afterwards.
                        Vector3 position = n % 4 == 0 ? target + Vector3.up * DropHeight : target;
                        Quaternion rotation = Quaternion.Euler(0f, n % 4 * 90f, 0f);

                        ObjectEvents.BeginSpawn();
                        long before = allocated.CurrentValue;
                        instantiate.Start();
                        GameObject clone = Object.Instantiate(tile, position, rotation);
                        instantiate.Stop();
                        long between = allocated.CurrentValue;
                        record.Start();
                        ObjectEvents.EndSpawn(tile, clone);
                        record.Stop();
                        recordBytes += allocated.CurrentValue - between;
                        instantiateBytes += between - before;

                        clones.Add(clone);
                        targets.Add(target);
                    }
                    yield return null;
                }
            }

            for (int step = 1; step <= 30; step++)
            {
                for (int n = 0; n < CloneCount; n += 4)
                {
                    clones[n].transform.position = targets[n] + Vector3.up * (DropHeight * (1f - step / 30f));
                }
                Manager.CaptureTickForTests();
                yield return null;
            }

            Debug.Log(
                $"Tile spawns: {CloneCount} x {PartCount} parts. Per spawn: Instantiate " +
                $"{instantiate.Elapsed.TotalMilliseconds / CloneCount:F4} ms, {instantiateBytes / CloneCount} B; recording " +
                $"{record.Elapsed.TotalMilliseconds / CloneCount:F4} ms, {recordBytes / CloneCount} B. " +
                $"Wire: {Streamer.PeekBufferedForTests().Length} B.");

            // Replay: each clone root starts at its spawn pose and follows its transform events.
            var poses = new Dictionary<ushort, (Vector3 position, Quaternion rotation, Vector3 scale)>();
            var spawned = new Dictionary<ushort, ushort>(); // id -> template
            var trueTransform = new byte[Serializer.TrueTransformSize];
            foreach (WireEvent e in Buffered())
            {
                if (e.Type == (byte)Serializer.EventType.InstantiateObject)
                {
                    spawned.Add(e.Id, e.Template);
                    // An InstantiateObject ends with the same 16 pose bytes as a TrueTransform.
                    trueTransform[0] = (byte)Serializer.EventType.TrueTransform;
                    Array.Copy(e.Raw, 1, trueTransform, 1, 2);
                    Array.Copy(e.Raw, e.Raw.Length - 16, trueTransform, trueTransform.Length - 16, 16);
                    Assert.IsTrue(Serializer.TryApplyTransformEvent(trueTransform, Vector3.zero, Quaternion.identity, Vector3.one,
                        out Vector3 p, out Quaternion r, out Vector3 s));
                    poses[e.Id] = (p, r, s);
                }
                else if (e.IsTransform && poses.TryGetValue(e.Id, out var pose))
                {
                    Assert.IsTrue(Serializer.TryApplyTransformEvent(e.Raw, pose.position, pose.rotation, pose.scale,
                        out Vector3 p, out Quaternion r, out Vector3 s));
                    poses[e.Id] = (p, r, s);
                }
            }

            Assert.AreEqual(CloneCount, spawned.Count);
            for (int n = 0; n < CloneCount; n++)
            {
                Transform t = clones[n].transform;
                ushort id = IdOf(t);
                Assert.IsTrue(Manager.TryGetTemplate(tiles[n % TemplateCount], out PrefabTemplate template));
                Assert.AreEqual(template.RootId, spawned[id], "clone " + n);
                Assert.Less(Vector3.Distance(targets[n], poses[id].position), 0.05f, "position of clone " + n);
                Assert.Less(Quaternion.Angle(t.rotation, poses[id].rotation), 1f, "rotation of clone " + n);
                Assert.Less(Vector3.Distance(Vector3.one, poses[id].scale), 0.01f, "scale of clone " + n);
                foreach (Transform part in t.GetComponentsInChildren<Transform>()) IdOf(part);
            }
        }
    }
}
