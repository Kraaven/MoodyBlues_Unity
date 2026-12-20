using System;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;
using MoodyBlues.EditorTools.RuntimeProfiler;

namespace MoodyBlues.Tests
{
    /// <summary>The window builds and refreshes without throwing, with and without rows.</summary>
    [TestFixture]
    public sealed class RuntimeProfilerWindowTests
    {
        [Test]
        public void TheWindow_BuildsRefreshesAndShowsRows()
        {
            RuntimeProfiler.Log.Clear();
            var window = ScriptableObject.CreateInstance<RuntimeProfilerWindow>();
            try
            {
                Invoke(window, "CreateGUI");
                Invoke(window, "Refresh"); // empty

                RuntimeProfiler.Log.Add(new Finding { Category = ProfilerCategory.Created, Severity = AuditSeverity.Error, Key = "created:prefab:Ball", Title = "t", Message = "m", ObjectPath = "A/B" }, DateTime.UtcNow.Ticks);
                RuntimeProfiler.Log.Add(new Finding { Category = ProfilerCategory.Setup, Severity = AuditSeverity.Info, Key = "setup:assembly:X", Title = "t", Message = "m" }, DateTime.UtcNow.Ticks);
                Invoke(window, "Refresh");

                RuntimeProfiler.Log.Search = "ball";
                Invoke(window, "Refresh");
                Assert.AreEqual(1, RuntimeProfiler.Log.Filtered.Count);
            }
            finally
            {
                RuntimeProfiler.Log.Search = string.Empty;
                RuntimeProfiler.Log.Clear();
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        private static void Invoke(object target, string method) =>
            target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Invoke(target, null);
    }
}
