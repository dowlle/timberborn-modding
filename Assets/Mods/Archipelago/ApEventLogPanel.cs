using System;
using System.Collections.Generic;
using System.Linq;
using Timberborn.CoreUI;
using Timberborn.SingletonSystem;
using Timberborn.UILayoutSystem;
using UnityEngine;
using UnityEngine.UIElements;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Collapsible AP event log panel on the right side of the screen.
    /// The Log tab displays server messages, item receives, and connection events with
    /// timestamps, colored like the Archipelago text client, with an optional own-feed
    /// filter. The Milestones tab lists the milestones with their progress and marks
    /// the open ones that are in logic.
    /// </summary>
    public class ApEventLogPanel : ILoadableSingleton, IUnloadableSingleton
    {
        private const int MaxMessages = 200;
        private const float BottomTolerance = 4f;
        private const string OwnFeedPrefKey = "Archipelago.EventLog.OwnFeedOnly";
        private const string HiddenPrefKey = "Archipelago.EventLog.Hidden";
        private const string CollapsedClass = "ap-log__wrapper--collapsed";
        private const string ActiveFilterClass = "ap-log__filter--active";
        private const string ActiveTabClass = "ap-log__tab--active";
        private const string MilestonesTabPrefKey = "Archipelago.EventLog.MilestonesTab";
        private const string OpenOnlyPrefKey = "Archipelago.EventLog.OpenMilestonesOnly";
        private const long MilestoneRefreshMs = 2000;

        // Status marks in the milestones tab.
        private const string InLogicColor = "#E8C25A";
        private const string OutOfLogicColor = "#7A7060";
        private const string DoneColor = "#6FAF5F";
        private const string UnknownColor = "#C8BEA0";
        private const string Dot = "\u25CF";

        private static readonly (string Type, string Title)[] MilestoneGroups =
        {
            ("population", "Population"),
            ("wellbeing", "Well-being"),
            ("survival", "Survival"),
            ("wonder", "Wonder"),
            ("resource", "Resources"),
        };

        private readonly UILayout _uiLayout;
        private readonly VisualElementLoader _visualElementLoader;
        private readonly ApMilestoneTracker _milestoneTracker;
        private readonly ArchipelagoSaveData _saveData;
        private readonly List<ApLogEntry> _entries = new();
        private readonly Dictionary<long, Label> _milestoneProgressLabels = new();

        private VisualElement _root;
        private ScrollView _scrollView;
        private Button _toggleButton;
        private Button _filterButton;
        private Button _logTab;
        private Button _milestonesTab;
        private ScrollView _milestoneScrollView;
        private bool _collapsed;
        private bool _ownFeedOnly;
        private bool _showMilestones;
        private bool _openMilestonesOnly;
        private bool _hidden = PlayerPrefs.GetInt(HiddenPrefKey, 0) == 1;
        private bool _stickToBottom = true;
        private string _milestoneLayoutKey;

        /// <summary>
        /// Hides the whole log panel (not just collapsed). Messages keep arriving while hidden,
        /// so showing it again shows recent history. The choice is remembered between sessions.
        /// </summary>
        public bool Hidden
        {
            get => _hidden;
            set
            {
                if (_hidden == value) return;
                _hidden = value;
                PlayerPrefs.SetInt(HiddenPrefKey, _hidden ? 1 : 0);
                PlayerPrefs.Save();
                ApplyHidden();
            }
        }

        public ApEventLogPanel(
            UILayout uiLayout,
            VisualElementLoader visualElementLoader,
            ApMilestoneTracker milestoneTracker,
            ArchipelagoSaveData saveData)
        {
            _uiLayout = uiLayout;
            _visualElementLoader = visualElementLoader;
            _milestoneTracker = milestoneTracker;
            _saveData = saveData;
        }

        public void Load()
        {
            _root = _visualElementLoader.LoadVisualElement("ArchipelagoEventLog");

            // GameUI children render in this order: Top-left, Top-right, Top-bar, Bottom-left,
            // Bottom-right, Bottom-bar, Absolute-items (entity panel, notifications), Panels
            // (menus and dialogs). Making the log the first child of GameUI puts it behind all
            // of them but still over the world. The AP shop sits on the panel root, above GameUI.
            _uiLayout.AddAbsoluteItem(_root);
            var gameUi = _root.parent?.parent;
            if (gameUi != null)
            {
                gameUi.Insert(0, _root);
                Debug.Log($"[Archipelago] Event log placed behind game UI (first child of '{gameUi.name}').");
            }
            else
            {
                _root.SendToBack();
                Debug.LogWarning("[Archipelago] Game UI root not found; event log kept at the back of Absolute-items.");
            }

            _scrollView = _root.Q<ScrollView>("LogScrollView");
            _toggleButton = _root.Q<Button>("LogToggle");
            _filterButton = _root.Q<Button>("LogFilter");

            if (_toggleButton != null)
                _toggleButton.clicked += ToggleCollapse;

            _ownFeedOnly = PlayerPrefs.GetInt(OwnFeedPrefKey, 0) == 1;
            _openMilestonesOnly = PlayerPrefs.GetInt(OpenOnlyPrefKey, 1) == 1;
            if (_filterButton != null)
                _filterButton.clicked += ToggleFilter;

            _milestoneScrollView = _root.Q<ScrollView>("MilestoneScrollView");
            _logTab = _root.Q<Button>("LogTab");
            _milestonesTab = _root.Q<Button>("MilestonesTab");
            if (_logTab != null)
                _logTab.clicked += () => ShowTab(false);
            if (_milestonesTab != null)
                _milestonesTab.clicked += () => ShowTab(true);
            _showMilestones = _milestoneScrollView != null
                && PlayerPrefs.GetInt(MilestonesTabPrefKey, 0) == 1;
            ApplyTab();
            _milestoneScrollView?.schedule.Execute(RefreshMilestones).Every(MilestoneRefreshMs);

            if (_scrollView != null)
            {
                _scrollView.verticalScroller.valueChanged += OnScrollValueChanged;
                _scrollView.contentContainer.RegisterCallback<GeometryChangedEvent>(OnContentGeometryChanged);
            }

            ApplyHidden();

            ArchipelagoManager.OnLogMessage += AddMessage;

            Debug.Log("[Archipelago] Event log panel ready.");
        }

        public void Unload()
        {
            ArchipelagoManager.OnLogMessage -= AddMessage;
            _root?.RemoveFromHierarchy();
        }

        private void AddMessage(ApLogEntry entry)
        {
            if (_scrollView == null || entry == null) return;

            entry.Timestamp = DateTime.Now.ToString("HH:mm");
            _entries.Add(entry);

            // Cap message count
            if (_entries.Count > MaxMessages)
            {
                var removed = _entries[0];
                _entries.RemoveAt(0);
                if (_scrollView.childCount > 0 && _scrollView[0].userData == removed)
                    _scrollView.RemoveAt(0);
            }

            if (ApLogFeedFilter.IsVisible(entry, _ownFeedOnly))
                _scrollView.Add(CreateLabel(entry));
        }

        private static Label CreateLabel(ApLogEntry entry)
        {
            var label = new Label(ApLogColors.ToRichText(entry))
            {
                enableRichText = true,
                userData = entry,
            };
            label.AddToClassList("ap-log__message");
            return label;
        }

        private void Rebuild()
        {
            _scrollView.Clear();
            foreach (var entry in _entries)
            {
                if (ApLogFeedFilter.IsVisible(entry, _ownFeedOnly))
                    _scrollView.Add(CreateLabel(entry));
            }
            _stickToBottom = true;
            ScrollToBottomLater();
        }

        // Auto-scroll: follow new entries while the view is at the bottom. Scrolling up
        // stops following; scrolling back to the bottom resumes it.
        private void OnScrollValueChanged(float value)
        {
            _stickToBottom = value >= _scrollView.verticalScroller.highValue - BottomTolerance;
        }

        private void OnContentGeometryChanged(GeometryChangedEvent evt)
        {
            if (_stickToBottom) ScrollToBottomLater();
        }

        private void ScrollToBottomLater()
        {
            // Wait one tick so the ScrollView has updated its scroller range to the new content.
            _scrollView.schedule.Execute(() =>
            {
                if (!_stickToBottom) return;
                var scroller = _scrollView.verticalScroller;
                scroller.value = scroller.highValue;
            });
        }

        private void ApplyHidden()
        {
            if (_root == null) return;
            _root.style.display = _hidden ? DisplayStyle.None : DisplayStyle.Flex;
            // Showing again refreshes the open tab: scroll the log or rebuild the milestones.
            if (!_hidden) ApplyTab();
        }

        private void ToggleFilter()
        {
            if (_showMilestones)
            {
                _openMilestonesOnly = !_openMilestonesOnly;
                PlayerPrefs.SetInt(OpenOnlyPrefKey, _openMilestonesOnly ? 1 : 0);
                PlayerPrefs.Save();
                UpdateFilterButton();
                _milestoneLayoutKey = null;
                RefreshMilestones();
                return;
            }

            _ownFeedOnly = !_ownFeedOnly;
            PlayerPrefs.SetInt(OwnFeedPrefKey, _ownFeedOnly ? 1 : 0);
            PlayerPrefs.Save();
            UpdateFilterButton();
            Rebuild();
        }

        private void UpdateFilterButton()
        {
            if (_filterButton == null) return;
            bool active = _showMilestones ? _openMilestonesOnly : _ownFeedOnly;
            _filterButton.text = _showMilestones
                ? (_openMilestonesOnly ? "Show: Open" : "Show: All")
                : (_ownFeedOnly ? "Show: Mine" : "Show: All");
            _filterButton.EnableInClassList(ActiveFilterClass, active);
        }

        // =================================================================
        // Tabs
        // =================================================================

        private void ShowTab(bool milestones)
        {
            if (_milestoneScrollView == null) return;
            _showMilestones = milestones;
            PlayerPrefs.SetInt(MilestonesTabPrefKey, milestones ? 1 : 0);
            PlayerPrefs.Save();
            if (_collapsed) ToggleCollapse();
            else ApplyTab();
        }

        private void ApplyTab()
        {
            bool open = !_collapsed;
            if (_scrollView != null)
                _scrollView.style.display = open && !_showMilestones ? DisplayStyle.Flex : DisplayStyle.None;
            if (_milestoneScrollView != null)
                _milestoneScrollView.style.display = open && _showMilestones ? DisplayStyle.Flex : DisplayStyle.None;
            _logTab?.EnableInClassList(ActiveTabClass, !_showMilestones);
            _milestonesTab?.EnableInClassList(ActiveTabClass, _showMilestones);
            UpdateFilterButton();
            if (open && _showMilestones)
            {
                RefreshMilestones();
            }
            else if (open && _scrollView != null)
            {
                _stickToBottom = true;
                ScrollToBottomLater();
            }
        }

        // =================================================================
        // Milestones tab
        // =================================================================

        private enum MilestoneState { InLogic, Unknown, OutOfLogic, Done }

        private void RefreshMilestones()
        {
            if (_milestoneScrollView == null || !_showMilestones || _collapsed || _hidden) return;

            var milestones = _milestoneTracker.Milestones;
            var rows = milestones
                .Select(m => (Milestone: m, State: StateOf(m)))
                .Where(r => !_openMilestonesOnly || r.State != MilestoneState.Done)
                .ToList();

            // Rebuild when the rows or their states change; otherwise only refresh the counts.
            var layoutKey = $"{milestones.Count}:" + string.Join(",",
                rows.Select(r => $"{r.Milestone.LocationId}={(int)r.State}"));
            if (layoutKey != _milestoneLayoutKey)
            {
                _milestoneLayoutKey = layoutKey;
                BuildMilestoneRows(milestones, rows);
            }

            foreach (var (m, state) in rows)
            {
                if (state != MilestoneState.Done
                    && _milestoneProgressLabels.TryGetValue(m.LocationId, out var label))
                    label.text = _milestoneTracker.ProgressText(m);
            }
        }

        private MilestoneState StateOf(MilestoneDefinition m)
        {
            if (_milestoneTracker.IsChecked(m.LocationId)) return MilestoneState.Done;
            return MilestoneLogic.IsInLogic(m.Requires, _saveData.ReceivedItems) switch
            {
                true => MilestoneState.InLogic,
                false => MilestoneState.OutOfLogic,
                _ => MilestoneState.Unknown,
            };
        }

        private void BuildMilestoneRows(IReadOnlyList<MilestoneDefinition> all,
                                        List<(MilestoneDefinition Milestone, MilestoneState State)> rows)
        {
            _milestoneScrollView.Clear();
            _milestoneProgressLabels.Clear();

            if (all.Count == 0)
            {
                _milestoneScrollView.Add(MilestoneLabel("Connect to load the milestones.", "ap-log__message"));
                return;
            }

            _milestoneScrollView.Add(MilestoneLabel(
                $"<color={InLogicColor}>{Dot}</color> in logic   " +
                $"<color={OutOfLogicColor}>{Dot}</color> not yet   " +
                $"<color={DoneColor}>{Dot}</color> done", "ap-log__milestone-legend"));

            foreach (var (type, title) in MilestoneGroups)
            {
                var ofType = all.Where(m => m.Type == type).ToList();
                if (ofType.Count == 0) continue;
                int done = ofType.Count(m => _milestoneTracker.IsChecked(m.LocationId));
                _milestoneScrollView.Add(MilestoneLabel($"{title}  {done} / {ofType.Count}",
                                                        "ap-log__milestone-group"));

                foreach (var (m, state) in rows.Where(r => r.Milestone.Type == type)
                                               .OrderBy(r => r.State))
                    _milestoneScrollView.Add(MilestoneRow(m, state));
            }

            if (_openMilestonesOnly && rows.Count == 0)
                _milestoneScrollView.Add(MilestoneLabel("All milestones are done.", "ap-log__message"));
        }

        private VisualElement MilestoneRow(MilestoneDefinition m, MilestoneState state)
        {
            string color = state switch
            {
                MilestoneState.InLogic => InLogicColor,
                MilestoneState.OutOfLogic => OutOfLogicColor,
                MilestoneState.Done => DoneColor,
                _ => UnknownColor,
            };
            var row = new VisualElement();
            row.AddToClassList("ap-log__milestone");
            if (state == MilestoneState.OutOfLogic || state == MilestoneState.Done)
                row.AddToClassList("ap-log__milestone--dim");

            row.Add(MilestoneLabel($"<color={color}>{Dot}</color> {ShortName(m.Name)}",
                                   "ap-log__milestone-name"));
            var progress = MilestoneLabel(state == MilestoneState.Done ? "" : _milestoneTracker.ProgressText(m),
                                          "ap-log__milestone-progress");
            row.Add(progress);
            if (state != MilestoneState.Done)
                _milestoneProgressLabels[m.LocationId] = progress;
            return row;
        }

        private static Label MilestoneLabel(string text, string cssClass)
        {
            var label = new Label(text) { enableRichText = true };
            label.AddToClassList(cssClass);
            return label;
        }

        // "Resource: Reach 500 Logs" -> "Reach 500 Logs"; the group title names the type.
        private static string ShortName(string name)
        {
            int colon = name.IndexOf(": ", StringComparison.Ordinal);
            return colon >= 0 ? name.Substring(colon + 2) : name;
        }

        private void ToggleCollapse()
        {
            _collapsed = !_collapsed;
            _root.EnableInClassList(CollapsedClass, _collapsed);
            if (_toggleButton != null)
                _toggleButton.text = _collapsed ? "\u25BC" : "\u25B2";
            ApplyTab();
        }
    }
}
