using System.Linq;
using NUnit.Framework;
using MoodyBlues.EditorTools.RuntimeProfiler;

namespace MoodyBlues.Tests
{
    /// <summary>The runtime profiler's log model: grouping, cap, filters, export, persistence.</summary>
    [TestFixture]
    public sealed class ProfilerLogTests
    {
        private static Finding F(ProfilerCategory category, AuditSeverity severity, string key, string message = "m", string path = "A/B")
        {
            return new Finding { Category = category, Severity = severity, Key = key, Title = "t", Message = message, ObjectPath = path, Frame = 3 };
        }

        [Test]
        public void Repeats_GroupIntoOneRow_WithCountAndLastTime()
        {
            var log = new ProfilerLog();
            Finding f = F(ProfilerCategory.Created, AuditSeverity.Error, "created:prefab:Ball");

            log.Add(f, 100);
            log.Add(f, 200);
            log.Add(f, 300);

            Assert.AreEqual(1, log.Entries.Count);
            Assert.AreEqual(3, log.Entries[0].Count);
            Assert.AreEqual(100, log.Entries[0].FirstTicks);
            Assert.AreEqual(300, log.Entries[0].LastTicks);
            Assert.AreEqual(1, log.CountOf(ProfilerCategory.Created));
            Assert.AreEqual(1, log.CountOf(AuditSeverity.Error));
            Assert.AreEqual(3, log.Occurrences);
        }

        [Test]
        public void SameKeyInAnotherCategory_IsAnotherRow()
        {
            var log = new ProfilerLog();
            log.Add(F(ProfilerCategory.Created, AuditSeverity.Warning, "k"), 1);
            log.Add(F(ProfilerCategory.Parent, AuditSeverity.Warning, "k"), 2);
            Assert.AreEqual(2, log.Entries.Count);
        }

        [Test]
        public void ARepeatWithHigherSeverity_RaisesTheRow_AndTheCounts()
        {
            var log = new ProfilerLog();
            log.Add(F(ProfilerCategory.Active, AuditSeverity.Warning, "k"), 1);
            log.Add(F(ProfilerCategory.Active, AuditSeverity.Error, "k"), 2);
            log.Add(F(ProfilerCategory.Active, AuditSeverity.Info, "k"), 3);

            Assert.AreEqual(AuditSeverity.Error, log.Entries[0].Severity, "never lowered");
            Assert.AreEqual(0, log.CountOf(AuditSeverity.Warning));
            Assert.AreEqual(1, log.CountOf(AuditSeverity.Error));
        }

        [Test]
        public void TheCap_DropsTheLeastSevereOldestRow_AndSaysSo()
        {
            var log = new ProfilerLog(3);
            log.Add(F(ProfilerCategory.Setup, AuditSeverity.Info, "i1"), 1);
            log.Add(F(ProfilerCategory.Created, AuditSeverity.Error, "e1"), 2);
            log.Add(F(ProfilerCategory.Setup, AuditSeverity.Info, "i2"), 3);
            log.Add(F(ProfilerCategory.Parent, AuditSeverity.Warning, "w1"), 4);

            Assert.AreEqual(3, log.Entries.Count);
            Assert.AreEqual(1, log.EvictedRows);
            Assert.IsFalse(log.Entries.Any(e => e.Key == "i1"), "the oldest Info row goes first");
            Assert.IsTrue(log.Entries.Any(e => e.Key == "e1"), "an Error is never pushed out by Info rows");

            log.Add(F(ProfilerCategory.Setup, AuditSeverity.Info, "i3"), 5);
            log.Add(F(ProfilerCategory.Setup, AuditSeverity.Info, "i4"), 6);
            Assert.IsTrue(log.Entries.Any(e => e.Key == "e1"));
            Assert.AreEqual(3, log.Entries.Count);
            Assert.AreEqual(3, log.EvictedRows);
            Assert.AreEqual(1, log.CountOf(AuditSeverity.Error), "counts follow the evictions");
            Assert.AreEqual(1, log.CountOf(ProfilerCategory.Created));

            log.Clear();
            Assert.AreEqual(0, log.EvictedRows);
            Assert.AreEqual(0, log.Entries.Count);
        }

        [Test]
        public void AddOnce_NeverRepeats()
        {
            var log = new ProfilerLog();
            Assert.IsTrue(log.AddOnce(F(ProfilerCategory.Setup, AuditSeverity.Info, "setup:assembly:X"), 1));
            Assert.IsFalse(log.AddOnce(F(ProfilerCategory.Setup, AuditSeverity.Info, "setup:assembly:X"), 2));
            Assert.AreEqual(1, log.Entries[0].Count);
        }

        [Test]
        public void Filters_BySeverityCategoryAndSearch()
        {
            var log = new ProfilerLog();
            log.Add(F(ProfilerCategory.Created, AuditSeverity.Error, "a", "ball spawned", "Root/Ball"), 1);
            log.Add(F(ProfilerCategory.Parent, AuditSeverity.Warning, "b", "moved", "Root/Door"), 2);
            log.Add(F(ProfilerCategory.Setup, AuditSeverity.Info, "c", "assembly", "Game.Core"), 3);

            Assert.AreEqual(3, log.Filtered.Count);

            log.SetSeverityVisible(AuditSeverity.Info, false);
            Assert.AreEqual(2, log.Filtered.Count);

            log.SetCategoryVisible(ProfilerCategory.Parent, false);
            Assert.AreEqual(1, log.Filtered.Count);
            Assert.AreEqual("a", log.Filtered[0].Key);

            log.SetSeverityVisible(AuditSeverity.Info, true);
            log.SetCategoryVisible(ProfilerCategory.Parent, true);
            log.Search = "DOOR";
            Assert.AreEqual(1, log.Filtered.Count);
            Assert.AreEqual("b", log.Filtered[0].Key, "search is case-insensitive over the path");

            log.Search = "nothing matches this";
            Assert.AreEqual(0, log.Filtered.Count);
        }

        [Test]
        public void Filtered_PutsErrorsFirst_ThenTheMostRecent()
        {
            var log = new ProfilerLog();
            log.Add(F(ProfilerCategory.Setup, AuditSeverity.Info, "i"), 10);
            log.Add(F(ProfilerCategory.Parent, AuditSeverity.Warning, "w-old"), 20);
            log.Add(F(ProfilerCategory.Parent, AuditSeverity.Warning, "w-new"), 30);
            log.Add(F(ProfilerCategory.Created, AuditSeverity.Error, "e"), 5);

            Assert.AreEqual("e", log.Filtered[0].Key);
            Assert.AreEqual("w-new", log.Filtered[1].Key);
            Assert.AreEqual("w-old", log.Filtered[2].Key);
            Assert.AreEqual("i", log.Filtered[3].Key);
        }

        [Test]
        public void Filtered_FollowsNewRows()
        {
            var log = new ProfilerLog();
            Assert.AreEqual(0, log.Filtered.Count);
            log.Add(F(ProfilerCategory.Created, AuditSeverity.Error, "a"), 1);
            Assert.AreEqual(1, log.Filtered.Count);
        }

        [Test]
        public void Export_ListsEveryRow_WithFixAndTheCapNote()
        {
            var log = new ProfilerLog(1);
            log.Add(F(ProfilerCategory.Setup, AuditSeverity.Info, "x"), 1);
            log.Add(F(ProfilerCategory.Created, AuditSeverity.Error, "created:prefab:Ball", "not in the library", "Root/Ball"), 2);
            log.Add(F(ProfilerCategory.Created, AuditSeverity.Error, "created:prefab:Ball"), 3);

            string text = log.Export(log.Filtered, ProfilerAdvice.FixFor);
            StringAssert.Contains("[ERROR]", text);
            StringAssert.Contains("x2", text);
            StringAssert.Contains("Root/Ball", text);
            StringAssert.Contains("not in the library", text);
            StringAssert.Contains("fix:", text);
            StringAssert.Contains("dropped at the 1-row cap", text);
        }

        [Test]
        public void ARoundTripThroughJson_KeepsRowsAndCounts()
        {
            var log = new ProfilerLog();
            log.Add(F(ProfilerCategory.Created, AuditSeverity.Error, "a", "msg"), 111);
            log.Add(F(ProfilerCategory.Created, AuditSeverity.Error, "a", "msg"), 222);
            log.Add(F(ProfilerCategory.Parent, AuditSeverity.Warning, "b"), 333);

            var copy = new ProfilerLog();
            copy.LoadJson(log.ToJson());

            Assert.AreEqual(2, copy.Entries.Count);
            Assert.AreEqual(2, copy.Entries[0].Count);
            Assert.AreEqual(222, copy.Entries[0].LastTicks);
            Assert.AreEqual(1, copy.CountOf(AuditSeverity.Error));
            Assert.AreEqual(1, copy.CountOf(AuditSeverity.Warning));

            copy.LoadJson("not json");
            Assert.AreEqual(0, copy.Entries.Count, "garbage loads as an empty log instead of throwing");
        }

        [Test]
        public void Advice_CoversEveryKeyTheAuditorEmits()
        {
            string[] keys =
            {
                "created:prefab:X", "created:clone:X", "created:untracked:X", "created:extra:X", "created:new GameObject",
                "tracking:structure:X", "tracking:ids", "tracking:clamp", "tracking:promotion", "parent:untracked",
                "destroyed:unhooked", "destroyed:poll:3", "replaced:3", "parent:poll:3", "active:poll:3",
                "move:drift:3", "move:range:3", "move:untracked:X", "setup:assembly:X", "connection:open", "connection:closed",
            };
            foreach (string key in keys)
            {
                Assert.IsNotEmpty(ProfilerAdvice.FixFor(new LogEntry { Key = key }), key);
            }
        }
    }
}
