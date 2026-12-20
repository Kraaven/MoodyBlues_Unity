using System;
using System.Collections.Generic;
using System.Text;

namespace MoodyBlues.EditorTools.RuntimeProfiler
{
    /// <summary>What kind of problem a profiler row is about. Drives the category filters.</summary>
    internal enum ProfilerCategory
    {
        Created,
        Destroyed,

        /// <summary>The Transform died but the GameObject lives (adding a UI component swaps it for a RectTransform).</summary>
        Replaced,
        Parent,
        Active,
        Movement,

        /// <summary>The recorder's own bookkeeping: clamps, promotions, ID exhaustion, structure mismatches.</summary>
        Tracking,

        /// <summary>Project setup: assemblies the hooks do not reach.</summary>
        Setup,
    }

    /// <summary>One thing the auditor found, before the log groups it.</summary>
    internal struct Finding
    {
        public ProfilerCategory Category;
        public AuditSeverity Severity;

        /// <summary>Groups repeats of one cause. Rows are keyed by category + key.</summary>
        public string Key;

        public string Title;
        public string Message;
        public string ObjectPath;
        public UnityEngine.Object Target;
        public ushort ObjectId;
        public int Frame;

        /// <summary>True if a streamer was attached when it was found, i.e. the data is going to a recording.</summary>
        public bool Recording;
    }

    /// <summary>One row of the profiler: a cause, with how often it repeated.</summary>
    [Serializable]
    internal sealed class LogEntry
    {
        public ProfilerCategory Category;
        public AuditSeverity Severity;
        public string Key;
        public string Title;
        public string Message;
        public string ObjectPath;
        public ushort ObjectId;
        public int Count;
        public long FirstTicks;
        public long LastTicks;
        public int Frame;
        public bool Recording;

        /// <summary>The latest object this row was reported for. Not kept across a domain reload.</summary>
        [NonSerialized] public UnityEngine.Object Target;

        public string FirstTime => new DateTime(FirstTicks, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss");
        public string LastTime => new DateTime(LastTicks, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss");
    }

    /// <summary>
    /// The profiler's rows: groups repeats of one cause into one row (count and last time), caps
    /// the number of rows, filters and searches them, and exports them as text. No Unity editor
    /// state in here, so it is unit tested directly.
    /// </summary>
    internal sealed class ProfilerLog
    {
        public const int DefaultCap = 2000;

        private readonly List<LogEntry> _entries = new();
        private readonly Dictionary<string, LogEntry> _byGroup = new();
        private readonly List<LogEntry> _filtered = new();
        private readonly int[] _categoryCounts = new int[Enum.GetValues(typeof(ProfilerCategory)).Length];
        private readonly int[] _severityCounts = new int[3];

        private int _filteredVersion = -1;
        private int _filteredFilterVersion = -1;
        private int _filterVersion;
        private uint _categoryMask = ~0u;
        private uint _severityMask = ~0u;
        private string _search = string.Empty;

        public ProfilerLog(int cap = DefaultCap) => Cap = Math.Max(1, cap);

        public int Cap { get; }

        /// <summary>Rows thrown away to stay under the cap since the last Clear.</summary>
        public int EvictedRows { get; private set; }

        /// <summary>Changes whenever a row is added, changed or removed.</summary>
        public int Version { get; private set; }

        public IReadOnlyList<LogEntry> Entries => _entries;

        public int CountOf(ProfilerCategory category) => _categoryCounts[(int)category];
        public int CountOf(AuditSeverity severity) => _severityCounts[(int)severity];

        /// <summary>Total occurrences, repeats included.</summary>
        public int Occurrences
        {
            get
            {
                int sum = 0;
                foreach (LogEntry e in _entries) sum += e.Count;
                return sum;
            }
        }

        public static string GroupOf(ProfilerCategory category, string key) => $"{(int)category}|{key}";

        /// <summary>
        /// Adds one occurrence. An existing row for the same cause only gets its count, last time and
        /// latest object updated (and its severity raised if this one is worse); nothing new is added.
        /// </summary>
        public LogEntry Add(in Finding finding, long utcTicks)
        {
            string group = GroupOf(finding.Category, finding.Key);
            if (_byGroup.TryGetValue(group, out LogEntry existing))
            {
                existing.Count++;
                existing.LastTicks = utcTicks;
                existing.Frame = finding.Frame;
                if (finding.Target != null) existing.Target = finding.Target;
                if (finding.Severity > existing.Severity)
                {
                    _severityCounts[(int)existing.Severity]--;
                    existing.Severity = finding.Severity;
                    _severityCounts[(int)existing.Severity]++;
                }

                Version++;
                return existing;
            }

            if (_entries.Count >= Cap) EvictOne();

            var entry = new LogEntry
            {
                Category = finding.Category,
                Severity = finding.Severity,
                Key = finding.Key,
                Title = finding.Title,
                Message = finding.Message,
                ObjectPath = finding.ObjectPath ?? string.Empty,
                ObjectId = finding.ObjectId,
                Count = 1,
                FirstTicks = utcTicks,
                LastTicks = utcTicks,
                Frame = finding.Frame,
                Recording = finding.Recording,
                Target = finding.Target,
            };
            _entries.Add(entry);
            _byGroup[group] = entry;
            _categoryCounts[(int)entry.Category]++;
            _severityCounts[(int)entry.Severity]++;
            Version++;
            return entry;
        }

        /// <summary>Like <see cref="Add"/>, but a cause that already has a row is left alone. For facts that do not repeat (setup notes).</summary>
        public bool AddOnce(in Finding finding, long utcTicks)
        {
            if (_byGroup.ContainsKey(GroupOf(finding.Category, finding.Key))) return false;
            Add(finding, utcTicks);
            return true;
        }

        // Drops the least important row: the lowest severity, oldest first, so a flood of Info rows
        // can never push out an Error.
        private void EvictOne()
        {
            int victim = 0;
            for (int i = 1; i < _entries.Count; i++)
            {
                if (_entries[i].Severity < _entries[victim].Severity) victim = i;
            }

            LogEntry removed = _entries[victim];
            _entries.RemoveAt(victim);
            _byGroup.Remove(GroupOf(removed.Category, removed.Key));
            _categoryCounts[(int)removed.Category]--;
            _severityCounts[(int)removed.Severity]--;
            EvictedRows++;
        }

        public void Clear()
        {
            _entries.Clear();
            _byGroup.Clear();
            Array.Clear(_categoryCounts, 0, _categoryCounts.Length);
            Array.Clear(_severityCounts, 0, _severityCounts.Length);
            EvictedRows = 0;
            Version++;
        }

        // ---- Filtering ------------------------------------------------------------------------

        public bool IsCategoryVisible(ProfilerCategory category) => (_categoryMask & (1u << (int)category)) != 0;
        public bool IsSeverityVisible(AuditSeverity severity) => (_severityMask & (1u << (int)severity)) != 0;

        public void SetCategoryVisible(ProfilerCategory category, bool visible)
        {
            _categoryMask = visible ? _categoryMask | (1u << (int)category) : _categoryMask & ~(1u << (int)category);
            _filterVersion++;
        }

        public void SetSeverityVisible(AuditSeverity severity, bool visible)
        {
            _severityMask = visible ? _severityMask | (1u << (int)severity) : _severityMask & ~(1u << (int)severity);
            _filterVersion++;
        }

        public string Search
        {
            get => _search;
            set
            {
                value ??= string.Empty;
                if (value == _search) return;
                _search = value;
                _filterVersion++;
            }
        }

        /// <summary>The rows that pass the filters and the search, newest first.</summary>
        public List<LogEntry> Filtered
        {
            get
            {
                if (Version == _filteredVersion && _filterVersion == _filteredFilterVersion) return _filtered;
                _filteredVersion = Version;
                _filteredFilterVersion = _filterVersion;

                _filtered.Clear();
                for (int i = _entries.Count - 1; i >= 0; i--)
                {
                    LogEntry e = _entries[i];
                    if (IsCategoryVisible(e.Category) && IsSeverityVisible(e.Severity) && Matches(e)) _filtered.Add(e);
                }

                // Worst first, then most recent: an Error never hides below a pile of Info rows.
                _filtered.Sort((a, b) =>
                {
                    int bySeverity = b.Severity.CompareTo(a.Severity);
                    return bySeverity != 0 ? bySeverity : b.LastTicks.CompareTo(a.LastTicks);
                });
                return _filtered;
            }
        }

        private bool Matches(LogEntry e)
        {
            if (_search.Length == 0) return true;
            return Contains(e.Message) || Contains(e.ObjectPath) || Contains(e.Title) || Contains(e.Key) || Contains(e.Category.ToString());

            bool Contains(string text) => text != null && text.IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ---- Export ---------------------------------------------------------------------------

        public string Export(IReadOnlyList<LogEntry> rows, Func<LogEntry, string> fix = null)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"MoodyBlues runtime profiler: {rows.Count} row(s)" +
                          (EvictedRows > 0 ? $", {EvictedRows} older row(s) were dropped at the {Cap}-row cap" : string.Empty));
            foreach (LogEntry e in rows)
            {
                sb.Append('[').Append(e.Severity.ToString().ToUpperInvariant()).Append("] ")
                  .Append(e.Category).Append(" - ").Append(e.Title)
                  .Append("  x").Append(e.Count)
                  .Append("  first ").Append(e.FirstTime).Append(", last ").Append(e.LastTime)
                  .Append(", frame ").Append(e.Frame).Append(e.Recording ? ", recording" : ", not recording").AppendLine();
                if (!string.IsNullOrEmpty(e.ObjectPath)) sb.Append("    object: ").Append(e.ObjectPath).AppendLine();
                if (e.ObjectId != 0) sb.Append("    ObjectID: ").Append(e.ObjectId).AppendLine();
                sb.Append("    ").AppendLine(e.Message);
                string suggestion = fix?.Invoke(e);
                if (!string.IsNullOrEmpty(suggestion)) sb.Append("    fix: ").AppendLine(suggestion);
            }

            return sb.ToString();
        }

        // ---- Persistence (domain reload) --------------------------------------------------------

        [Serializable]
        private sealed class Stored
        {
            public List<LogEntry> Entries = new();
            public int Evicted;
        }

        public string ToJson() => UnityEngine.JsonUtility.ToJson(new Stored { Entries = _entries, Evicted = EvictedRows });

        public void LoadJson(string json)
        {
            Clear();
            if (string.IsNullOrEmpty(json)) return;

            Stored stored;
            try { stored = UnityEngine.JsonUtility.FromJson<Stored>(json); }
            catch (Exception) { return; }

            if (stored?.Entries == null) return;
            foreach (LogEntry e in stored.Entries)
            {
                if (e == null || e.Key == null || _byGroup.ContainsKey(GroupOf(e.Category, e.Key))) continue;
                _entries.Add(e);
                _byGroup[GroupOf(e.Category, e.Key)] = e;
                _categoryCounts[(int)e.Category]++;
                _severityCounts[(int)e.Severity]++;
            }

            EvictedRows = stored.Evicted;
            Version++;
        }
    }
}
