#if UNITY_EDITOR
using System;
using System.Diagnostics;
using MoodyBlues.Tests.ObjectHooks.Fixtures;
using NUnit.Framework;
using Unity.Profiling;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace MoodyBlues.Tests.ObjectHooks
{
    /// <summary>
    /// The synchronous hooks allocate nothing beyond what the Unity call itself allocates, measured
    /// against the same call made through the unhooked IgnoredCalls.Raw. Timing is logged, not asserted.
    /// </summary>
    public class ObjectHooksPerformanceTests
    {
        private const int Iterations = 2000;

        // GC.GetAllocatedBytesForCurrentThread reports 0 under Unity's Mono; the profiler's per-frame counter
        // works, but counts every thread. The lowest of several runs drops other threads' allocations, while
        // an allocation made by the body itself shows in all of them.
        private static long Allocated(Action body)
        {
            body(); // warm up: JIT, the hooks' scratch lists
            using (ProfilerRecorder recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame"))
            {
                Assert.IsTrue(recorder.Valid, "the GC allocation counter is not available");
                long lowest = long.MaxValue;
                for (int run = 0; run < 5; run++)
                {
                    long before = recorder.CurrentValue;
                    body();
                    lowest = Math.Min(lowest, recorder.CurrentValue - before);
                }

                return lowest;
            }
        }

        private static double Milliseconds(Action body)
        {
            body();
            var watch = Stopwatch.StartNew();
            body();
            return watch.Elapsed.TotalMilliseconds;
        }

        [Test]
        public void HooksAllocateNothingMoreThanTheRawCalls()
        {
            var go = new GameObject("go");
            var parent = new GameObject("parent").transform;
            var kids = new Transform[3];
            for (int i = 0; i < kids.Length; i++) kids[i] = new GameObject("kid" + i).transform;
            var prefab = new GameObject("prefab");

            Action rawActive = () => { for (int i = 0; i < Iterations; i++) IgnoredCalls.Raw.SetActive(go, (i & 1) == 0); };
            Action hookedActive = () => { for (int i = 0; i < Iterations; i++) go.SetActive((i & 1) == 0); };
            Action rawParent = () => { for (int i = 0; i < Iterations; i++) IgnoredCalls.Raw.SetParent(go.transform, (i & 1) == 0 ? parent : null); };
            Action hookedParent = () => { for (int i = 0; i < Iterations; i++) go.transform.SetParent((i & 1) == 0 ? parent : null); };
            Action rawDetach = () =>
            {
                for (int i = 0; i < 200; i++)
                {
                    foreach (Transform k in kids) IgnoredCalls.Raw.SetParent(k, parent);
                    IgnoredCalls.Raw.DetachChildren(parent);
                }
            };
            Action hookedDetach = () =>
            {
                for (int i = 0; i < 200; i++)
                {
                    foreach (Transform k in kids) k.SetParent(parent);
                    parent.DetachChildren();
                }
            };
            Action rawSpawn = () => { for (int i = 0; i < 200; i++) IgnoredCalls.Raw.DestroyImmediate(IgnoredCalls.Raw.Instantiate(prefab)); };
            Action hookedSpawn = () => { for (int i = 0; i < 200; i++) Object.DestroyImmediate(Object.Instantiate((Object)prefab)); };

            foreach ((string name, Action raw, Action hooked) in new[]
            {
                ("SetActive", rawActive, hookedActive),
                ("SetParent", rawParent, hookedParent),
                ("DetachChildren", rawDetach, hookedDetach),
                ("Instantiate + DestroyImmediate", rawSpawn, hookedSpawn),
            })
            {
                long rawBytes = Allocated(raw);
                long hookedBytes = Allocated(hooked);
                Debug.Log($"HOOKS {name}: raw {rawBytes} B, hooked {hookedBytes} B; raw {Milliseconds(raw):F2} ms, hooked {Milliseconds(hooked):F2} ms");
                Assert.LessOrEqual(hookedBytes, rawBytes, name + ": hooks must add no allocation");
            }

            Object.DestroyImmediate(go);
            Object.DestroyImmediate(parent.gameObject);
            Object.DestroyImmediate(prefab);
            foreach (Transform k in kids) Object.DestroyImmediate(k.gameObject);
        }
    }
}
#endif
