using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace MoodyBlues.EditorTools.RuntimeProfiler
{
    /// <summary>
    /// MoodyBlues > Runtime Profiler. Shows what the recording does not capture while the game
    /// runs (see <see cref="RuntimeAuditor"/>). The window is only a view: the audit and the log
    /// live in <see cref="RuntimeProfiler"/> and keep running when the window is closed.
    /// </summary>
    internal sealed class RuntimeProfilerWindow : EditorWindow
    {
        private static readonly ProfilerCategory[] Categories = (ProfilerCategory[])Enum.GetValues(typeof(ProfilerCategory));
        private static readonly AuditSeverity[] Severities = { AuditSeverity.Error, AuditSeverity.Warning, AuditSeverity.Info };

        private ProfilerLog Log => RuntimeProfiler.Log;

        private ToolbarToggle _auditing;
        private ToolbarToggle _clearOnPlay;
        private ToolbarToggle _pauseOnError;
        private readonly Dictionary<AuditSeverity, ToolbarToggle> _severityToggles = new();
        private ToolbarMenu _categories;
        private Label _statsLine;
        private Label _costLine;
        private HelpBox _errorBanner;
        private HelpBox _stateBanner;
        private HelpBox _capBanner;
        private Foldout _assemblies;
        private Label _assembliesList;
        private MultiColumnListView _list;
        private Label _empty;
        private Label _detailTitle;
        private Label _detailMeta;
        private Label _detailMessage;
        private Label _detailFix;
        private Button _ping;

        private int _shownVersion = -1;
        private LogEntry _selected;

        [MenuItem(MoodyBluesMenu.Root + "Runtime Profiler", priority = 45)]
        internal static void Open()
        {
            var window = GetWindow<RuntimeProfilerWindow>();
            window.titleContent = new GUIContent("MoodyBlues Profiler");
            window.minSize = new Vector2(380, 280);
            window.Show();
        }

        private void CreateGUI()
        {
            VisualElement root = rootVisualElement;
            root.style.flexDirection = FlexDirection.Column;

            root.Add(BuildToolbar());
            root.Add(BuildFilterBar());
            root.Add(BuildStats());

            _errorBanner = new HelpBox(string.Empty, HelpBoxMessageType.Error);
            _stateBanner = new HelpBox(string.Empty, HelpBoxMessageType.Info);
            _capBanner = new HelpBox(string.Empty, HelpBoxMessageType.Warning);
            root.Add(_errorBanner);
            root.Add(_stateBanner);
            root.Add(_capBanner);

            _assemblies = new Foldout { text = "Assemblies not hooked", value = false };
            _assemblies.style.marginLeft = 4;
            _assembliesList = new Label { enableRichText = false };
            _assembliesList.style.whiteSpace = WhiteSpace.Normal;
            _assembliesList.style.marginLeft = 12;
            _assemblies.Add(_assembliesList);
            root.Add(_assemblies);

            var split = new TwoPaneSplitView(1, 120, TwoPaneSplitViewOrientation.Vertical);
            split.style.flexGrow = 1;
            split.Add(BuildList());
            split.Add(BuildDetails());
            root.Add(split);

            root.schedule.Execute(Refresh).Every(250); // about 4 Hz
            Refresh();
        }

        // ---- Layout ---------------------------------------------------------------------------

        // Row one: switches and actions, none of which may shrink or clip.
        private VisualElement BuildToolbar()
        {
            var bar = new Toolbar();

            _auditing = new ToolbarToggle { text = "Auditing", tooltip = "Audit play sessions. Off: nothing is polled and the recorder's audit hooks are inert." };
            _auditing.RegisterValueChangedCallback(e => { RuntimeProfiler.Auditing = e.newValue; Refresh(); });
            bar.Add(NoShrink(_auditing));

            bar.Add(NoShrink(new ToolbarButton(() => { Log.Clear(); _selected = null; Refresh(); }) { text = "Clear" }));

            _clearOnPlay = new ToolbarToggle { text = "Clear on Play" };
            _clearOnPlay.RegisterValueChangedCallback(e => RuntimeProfiler.ClearOnPlay = e.newValue);
            bar.Add(NoShrink(_clearOnPlay));

            _pauseOnError = new ToolbarToggle { text = "Pause on Error", tooltip = "Pause the game when a new error row appears." };
            _pauseOnError.RegisterValueChangedCallback(e => RuntimeProfiler.PauseOnError = e.newValue);
            bar.Add(NoShrink(_pauseOnError));

            var spacer = new ToolbarSpacer();
            spacer.style.flexGrow = 1;
            spacer.style.flexShrink = 1;
            bar.Add(spacer);

            var export = new ToolbarMenu { text = "Export" };
            export.menu.AppendAction("Copy to clipboard", _ => GUIUtility.systemCopyBuffer = ExportText());
            export.menu.AppendAction("Save as text file...", _ => SaveText());
            bar.Add(NoShrink(export));
            return bar;
        }

        // Row two: severity toggles (console icons with counts), a Categories menu, and the search
        // field, which is the one thing that gives way when the window is narrow.
        private VisualElement BuildFilterBar()
        {
            var bar = new Toolbar();

            foreach (AuditSeverity severity in Severities)
            {
                AuditSeverity captured = severity;
                var toggle = new ToolbarToggle { value = true, tooltip = $"Show {severity.ToString().ToLowerInvariant()} rows" };
                toggle.style.flexDirection = FlexDirection.Row;
                toggle.style.alignItems = Align.Center;
                var icon = new Image { image = SeverityIcon(severity), scaleMode = ScaleMode.ScaleToFit, pickingMode = PickingMode.Ignore };
                icon.style.width = 16;
                icon.style.height = 16;
                toggle.Insert(0, icon);
                toggle.RegisterValueChangedCallback(e => { Log.SetSeverityVisible(captured, e.newValue); Refresh(); });
                _severityToggles[severity] = toggle;
                bar.Add(NoShrink(toggle));
            }

            _categories = new ToolbarMenu { text = "Categories", tooltip = "Choose which kinds of problem are listed" };
            bar.Add(NoShrink(_categories));

            var search = new ToolbarSearchField();
            search.style.flexGrow = 1;
            search.style.flexShrink = 1;
            search.style.minWidth = 60;
            search.style.width = StyleKeyword.Auto;
            search.RegisterValueChangedCallback(e => { Log.Search = e.newValue; Refresh(); });
            bar.Add(search);
            return bar;
        }

        private static T NoShrink<T>(T element) where T : VisualElement
        {
            element.style.flexShrink = 0;
            return element;
        }

        private VisualElement BuildStats()
        {
            var box = new VisualElement();
            box.style.paddingLeft = 6;
            box.style.paddingTop = 2;
            box.style.paddingBottom = 2;
            _statsLine = new Label { style = { whiteSpace = WhiteSpace.Normal } };
            _costLine = new Label { style = { whiteSpace = WhiteSpace.Normal, opacity = 0.75f } };
            box.Add(_statsLine);
            box.Add(_costLine);
            return box;
        }

        private VisualElement BuildList()
        {
            var holder = new VisualElement { style = { flexGrow = 1, minHeight = 60 } };

            _list = new MultiColumnListView
            {
                fixedItemHeight = 20,
                selectionType = SelectionType.Single,
                showAlternatingRowBackgrounds = AlternatingRowBackground.ContentOnly,
                sortingMode = ColumnSortingMode.None,
                horizontalScrollingEnabled = true,
            };
            _list.style.flexGrow = 1;

            _list.columns.stretchMode = Columns.StretchMode.GrowAndFill;
            _list.columns.Add(TextColumn("time", "Time", 62, e => e.LastTime));
            _list.columns.Add(SeverityColumn());
            _list.columns.Add(TextColumn("category", "Category", 78, e => e.Category.ToString()));
            _list.columns.Add(TextColumn("object", "Object", 130, e => string.IsNullOrEmpty(e.ObjectPath) ? "-" : e.ObjectPath));
            Column message = TextColumn("message", "Message", 200, e => e.Title + ": " + e.Message);
            message.stretchable = true;
            _list.columns.Add(message);
            _list.columns.Add(TextColumn("count", "Count", 48, e => e.Count.ToString()));
            _list.selectionChanged += OnSelectionChanged;
            holder.Add(_list);

            _empty = new Label { pickingMode = PickingMode.Ignore };
            _empty.style.position = Position.Absolute;
            _empty.style.left = 0;
            _empty.style.right = 0;
            _empty.style.top = 40;
            _empty.style.unityTextAlign = TextAnchor.MiddleCenter;
            _empty.style.whiteSpace = WhiteSpace.Normal;
            _empty.style.opacity = 0.7f;
            holder.Add(_empty);
            return holder;
        }

        private static Column TextColumn(string name, string title, float width, Func<LogEntry, string> text)
        {
            return new Column
            {
                name = name,
                title = title,
                width = width,
                minWidth = 36,
                resizable = true,
                makeCell = () =>
                {
                    var label = new Label();
                    label.style.unityTextAlign = TextAnchor.MiddleLeft;
                    label.style.overflow = Overflow.Hidden;
                    label.style.textOverflow = TextOverflow.Ellipsis;
                    label.style.whiteSpace = WhiteSpace.NoWrap;
                    return label;
                },
                bindCell = (element, index) =>
                {
                    List<LogEntry> rows = RuntimeProfiler.Log.Filtered;
                    if (index < 0 || index >= rows.Count) return;
                    LogEntry entry = rows[index];
                    var label = (Label)element;
                    label.text = text(entry);
                    label.tooltip = entry.Message;
                },
            };
        }

        private static Column SeverityColumn()
        {
            return new Column
            {
                name = "severity",
                title = string.Empty,
                width = 26,
                minWidth = 26,
                maxWidth = 26,
                resizable = false,
                makeCell = () => new Image { scaleMode = ScaleMode.ScaleToFit, style = { alignSelf = Align.Center, width = 16, height = 16 } },
                bindCell = (element, index) =>
                {
                    List<LogEntry> rows = RuntimeProfiler.Log.Filtered;
                    if (index < 0 || index >= rows.Count) return;
                    ((Image)element).image = SeverityIcon(rows[index].Severity);
                },
            };
        }

        private VisualElement BuildDetails()
        {
            var scroll = new ScrollView { style = { minHeight = 50 } };
            scroll.style.paddingLeft = 6;
            scroll.style.paddingRight = 6;

            _detailTitle = new Label { style = { unityFontStyleAndWeight = FontStyle.Bold, marginTop = 4 } };
            _detailMeta = new Label { style = { opacity = 0.7f, whiteSpace = WhiteSpace.Normal } };
            _detailMessage = new Label { style = { whiteSpace = WhiteSpace.Normal, marginTop = 4 }, selection = { isSelectable = true } };
            _detailFix = new Label { style = { whiteSpace = WhiteSpace.Normal, marginTop = 4 }, selection = { isSelectable = true } };
            _ping = new Button(PingSelected) { text = "Ping object" };
            _ping.style.alignSelf = Align.FlexStart;
            _ping.style.marginTop = 4;

            scroll.Add(_detailTitle);
            scroll.Add(_detailMeta);
            scroll.Add(_detailMessage);
            scroll.Add(_detailFix);
            scroll.Add(_ping);
            ShowDetails(null);
            return scroll;
        }

        // ---- Refresh --------------------------------------------------------------------------

        private void Refresh()
        {
            if (_list == null) return;

            bool auditing = RuntimeProfiler.Auditing;
            _auditing.SetValueWithoutNotify(auditing);
            _clearOnPlay.SetValueWithoutNotify(RuntimeProfiler.ClearOnPlay);
            _pauseOnError.SetValueWithoutNotify(RuntimeProfiler.PauseOnError);

            RefreshFilterLabels();
            RefreshBanners(auditing);
            RefreshStats();
            RefreshList();
        }

        private void RefreshFilterLabels()
        {
            foreach (AuditSeverity severity in Severities)
            {
                ToolbarToggle toggle = _severityToggles[severity];
                toggle.text = Log.CountOf(severity).ToString();
                toggle.SetValueWithoutNotify(Log.IsSeverityVisible(severity));
            }

            int hidden = 0;
            foreach (ProfilerCategory category in Categories) if (!Log.IsCategoryVisible(category)) hidden++;
            _categories.text = hidden == 0 ? "Categories" : $"Categories ({Categories.Length - hidden}/{Categories.Length})";

            // Rebuilt every refresh so the checkmarks and the counts are current when it opens.
            _categories.menu.MenuItems().Clear();
            _categories.menu.AppendAction("All", _ => SetAllCategories(true), hidden == 0 ? DropdownMenuAction.Status.Checked : DropdownMenuAction.Status.Normal);
            _categories.menu.AppendSeparator();
            foreach (ProfilerCategory category in Categories)
            {
                ProfilerCategory captured = category;
                int count = Log.CountOf(category);
                _categories.menu.AppendAction(count > 0 ? $"{category} ({count})" : category.ToString(),
                    _ => { Log.SetCategoryVisible(captured, !Log.IsCategoryVisible(captured)); Refresh(); },
                    Log.IsCategoryVisible(category) ? DropdownMenuAction.Status.Checked : DropdownMenuAction.Status.Normal);
            }
        }

        private void SetAllCategories(bool visible)
        {
            foreach (ProfilerCategory category in Categories) Log.SetCategoryVisible(category, visible);
            Refresh();
        }

        private void RefreshBanners(bool auditing)
        {
            int prefabErrors = 0;
            foreach (LogEntry e in Log.Entries)
            {
                if (e.Severity == AuditSeverity.Error && e.Key.StartsWith("created:prefab:", StringComparison.Ordinal)) prefabErrors++;
            }

            int errors = Log.CountOf(AuditSeverity.Error);
            _errorBanner.style.display = errors > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            if (errors > 0)
            {
                _errorBanner.text = prefabErrors > 0
                    ? $"{errors} error row(s), {prefabErrors} of them prefab(s) spawned without being in the prefab library: those spawns are missing from the replay."
                    : $"{errors} error row(s): the replay will be wrong for these.";
            }

            // One short sentence while playing; the rest is in the tooltip. Nothing when there is nothing to say.
            string state = null;
            string detail = null;
            if (auditing && EditorApplication.isPlaying)
            {
                ProfilerStats stats = RuntimeProfiler.GetStats();
                if (!stats.HasRecorder)
                {
                    state = "No active recorder in this scene: nothing to audit.";
                    detail = "Add a MoodyBluesSessionManager to the scene, or check that recording is enabled for it.";
                }
                else if (RuntimeProfiler.Auditor != null && RuntimeProfiler.Auditor.StartedMidPlay)
                {
                    state = "Auditing started mid-play: what happened before is the baseline.";
                    detail = "Anything changed before Auditing was switched on is not reported. The profiler only reports; nothing is repaired, so the Editor recording keeps what the game really did.";
                }
                else
                {
                    state = "Auditing since the scene started.";
                    detail = "The baseline is the recorder's own scene walk, before any other script runs. The profiler only reports; nothing is repaired, so the Editor recording keeps what the game really did.";
                }
            }

            _stateBanner.style.display = state != null ? DisplayStyle.Flex : DisplayStyle.None;
            if (state != null)
            {
                _stateBanner.text = state;
                _stateBanner.tooltip = detail;
            }

            _capBanner.style.display = Log.EvictedRows > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            if (Log.EvictedRows > 0) _capBanner.text = $"The log is capped at {Log.Cap} rows: {Log.EvictedRows} older, less severe row(s) were dropped. Clear it to start over.";

            IReadOnlyList<string> unhooked = RuntimeProfiler.UnhookedAssemblies;
            _assemblies.style.display = unhooked.Count > 0 ? DisplayStyle.Flex : DisplayStyle.None;
            _assemblies.text = $"Assemblies not hooked ({unhooked.Count})";
            _assembliesList.text = string.Join("\n", unhooked);
        }

        private void RefreshStats()
        {
            ProfilerStats s = RuntimeProfiler.GetStats();
            if (!s.HasRecorder)
            {
                _statsLine.text = "No active recorder.";
                _costLine.text = string.Empty;
                return;
            }

            string recording = s.Recording ? $"Recording ({s.RecordingState})" : "Not recording (registrations are still audited)";
            _statsLine.text =
                $"{recording}   Tracked {s.Tracked}   IDs {s.IdsUsed}/{ushort.MaxValue}   {s.EventsPerSecond:0} events/s   {FormatBytes(s.BytesPerSecond)}/s   Capture tick {s.CaptureTickMs:0.00} ms";
            _costLine.text =
                $"Profiler cost {s.Cost.TotalMs:0.000} ms/frame: hierarchy {s.Cost.HierarchyMs:0.000}, active {s.Cost.ActiveMs:0.000}, movement {s.Cost.MovementMs:0.000}   ({s.WatchedRoots} scene roots watched)";
        }

        private static string FormatBytes(double bytes) => bytes >= 1024 ? $"{bytes / 1024:0.0} KB" : $"{bytes:0} B";

        private void RefreshList()
        {
            List<LogEntry> rows = Log.Filtered;
            if (_shownVersion != Log.Version || !ReferenceEquals(_list.itemsSource, rows))
            {
                _shownVersion = Log.Version;
                _list.itemsSource = rows;
                _list.RefreshItems();

                if (_selected != null)
                {
                    int index = rows.IndexOf(_selected);
                    if (index >= 0) _list.SetSelectionWithoutNotify(new[] { index });
                    else { _selected = null; ShowDetails(null); }
                }
                else if (_list.selectedIndex >= 0)
                {
                    _list.ClearSelection();
                }

                if (_selected != null) ShowDetails(_selected);
            }

            if (rows.Count > 0) _empty.text = string.Empty;
            else if (!RuntimeProfiler.Auditing) _empty.text = "Auditing is off";
            else if (Log.Entries.Count == 0) _empty.text = EditorApplication.isPlaying ? "No problems found" : "Enter Play mode to audit";
            else _empty.text = "No rows match the filters";
        }

        // ---- Selection and details ------------------------------------------------------------

        private void OnSelectionChanged(IEnumerable<object> selection)
        {
            _selected = null;
            foreach (object o in selection) _selected = o as LogEntry;
            ShowDetails(_selected);
            PingSelected();
        }

        private void ShowDetails(LogEntry e)
        {
            if (e == null)
            {
                _detailTitle.text = "Select a row for details";
                _detailMeta.text = string.Empty;
                _detailMessage.text = string.Empty;
                _detailFix.text = string.Empty;
                _ping.style.display = DisplayStyle.None;
                return;
            }

            _detailTitle.text = $"{e.Severity.ToString().ToUpperInvariant()}: {e.Title}";
            _detailMeta.text = $"{e.Category}   x{e.Count}   first {e.FirstTime}, last {e.LastTime}   frame {e.Frame}   " +
                               (e.Recording ? "recording" : "not recording") +
                               (e.ObjectId != 0 ? $"   ObjectID {e.ObjectId}" : string.Empty) +
                               (string.IsNullOrEmpty(e.ObjectPath) ? string.Empty : $"\n{e.ObjectPath}");
            _detailMessage.text = e.Message;

            string fix = ProfilerAdvice.FixFor(e);
            _detailFix.text = string.IsNullOrEmpty(fix) ? string.Empty : "Suggested fix: " + fix;
            _ping.style.display = e.Target != null ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void PingSelected()
        {
            if (_selected == null || _selected.Target == null) return;
            EditorGUIUtility.PingObject(_selected.Target);
        }

        // ---- Export ---------------------------------------------------------------------------

        private string ExportText() => Log.Export(Log.Filtered, ProfilerAdvice.FixFor);

        private void SaveText()
        {
            string path = EditorUtility.SaveFilePanel("Save profiler log", string.Empty, "moodyblues-profiler.txt", "txt");
            if (!string.IsNullOrEmpty(path)) File.WriteAllText(path, ExportText());
        }

        private static Texture SeverityIcon(AuditSeverity severity)
        {
            string name = severity switch
            {
                AuditSeverity.Error => "console.erroricon.sml",
                AuditSeverity.Warning => "console.warnicon.sml",
                _ => "console.infoicon.sml",
            };
            return EditorGUIUtility.IconContent(name).image;
        }
    }
}
