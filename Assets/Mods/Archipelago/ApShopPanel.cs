using System.Collections.Generic;
using System.Linq;
using Timberborn.CoreUI;
using Timberborn.InputSystem;
using Timberborn.ScienceSystem;
using Timberborn.SingletonSystem;
using Timberborn.UILayoutSystem;
using UnityEngine;
using UnityEngine.UIElements;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// The AP Shop panel — 4 abstract paths (A/B/C/D) displayed as compact cards.
    /// Each card shows only the next purchasable item; when purchased the card
    /// advances to the next slot.  Completed paths show a "Complete" indicator.
    /// UI is built when shop layout becomes available (from save or slot_data).
    /// </summary>
    public class ApShopPanel : ILoadableSingleton, IUnloadableSingleton
    {
        private readonly UILayout _uiLayout;
        private readonly VisualElementLoader _visualElementLoader;
        private readonly ScienceService _scienceService;
        private readonly ArchipelagoSaveData _saveData;
        private readonly ApTextInputGuard _textInputGuard;
        private readonly ApEventLogPanel _eventLogPanel;

        private VisualElement _root;
        private Label _scienceLabel;
        private Label _statusLabel;
        private Label _skipsLabel;
        private Label _pendingGoodsLabel;
        private Button _logVisibilityButton;
        private Label _placeholder;
        private Label _projectsNoticeLabel;
        private int _lastProjectsRevision = -1;
        private bool _lastMineVerified;

        private VisualElement _branchContainer;
        private readonly Dictionary<string, List<BranchSlotEntry>> _pathSlots = new();
        private readonly Dictionary<string, PathCard> _pathCards = new();

        // Connection fields (integrated into shop panel)
        private TextField _hostField;
        private TextField _portField;
        private TextField _slotField;
        private TextField _passwordField;
        private Button _connectButton;
        private Button _disconnectButton;
        private Label _connectionStatusLabel;

        public ApShopPanel(
            UILayout uiLayout,
            VisualElementLoader visualElementLoader,
            ScienceService scienceService,
            ArchipelagoSaveData saveData,
            InputBlocker inputBlocker,
            InputService inputService,
            ApEventLogPanel eventLogPanel)
        {
            _eventLogPanel = eventLogPanel;
            _uiLayout = uiLayout;
            _visualElementLoader = visualElementLoader;
            _scienceService = scienceService;
            _saveData = saveData;
            _textInputGuard = new ApTextInputGuard(inputBlocker, inputService);
        }

        public void Load()
        {
            _root = _visualElementLoader.LoadVisualElement("ArchipelagoShop");

            // Add to UILayout first to get into the visual tree, then reparent
            // to the root so absolute positioning is relative to the full screen.
            _uiLayout.AddBottomRight(_root, 11);
            var panelRoot = _root.panel?.visualTree;
            if (panelRoot != null)
            {
                panelRoot.Add(_root);
                Debug.Log("[Archipelago] Shop reparented to panel root for full-screen positioning.");
            }
            else
            {
                Debug.LogWarning("[Archipelago] Could not find panel root — shop may be mispositioned.");
            }

            _scienceLabel = _root.Q<Label>("ScienceLabel");
            _statusLabel = _root.Q<Label>("ShopStatus");
            _skipsLabel = _root.Q<Label>("SkipsLabel");

            // Received goods still waiting for finished storage, below the status bar
            _pendingGoodsLabel = new Label();
            _pendingGoodsLabel.AddToClassList("ap-connect__status");
            _pendingGoodsLabel.style.marginTop = 4;
            var statusParent = _statusLabel.parent;
            statusParent.Insert(statusParent.IndexOf(_statusLabel) + 1, _pendingGoodsLabel);
            UpdatePendingGoodsLabel();

            // Show/hide switch for the whole AP log panel, below the status lines
            _logVisibilityButton = new Button(ToggleLogVisibility);
            _logVisibilityButton.AddToClassList("ap-connect__button");
            _logVisibilityButton.AddToClassList("ap-connect__button--secondary");
            _logVisibilityButton.style.marginTop = 4;
            statusParent.Insert(statusParent.IndexOf(_pendingGoodsLabel) + 1, _logVisibilityButton);
            UpdateLogVisibilityButton();

            _branchContainer = _root.Q<VisualElement>("BranchContainer");
            _branchContainer.style.display = DisplayStyle.None;

            // Notice for unsupported or malformed colony project data
            _projectsNoticeLabel = new Label();
            _projectsNoticeLabel.AddToClassList("ap-connect__status");
            _projectsNoticeLabel.style.whiteSpace = WhiteSpace.Normal;
            _projectsNoticeLabel.style.marginTop = 4;
            _projectsNoticeLabel.style.display = DisplayStyle.None;
            statusParent.Insert(statusParent.IndexOf(_logVisibilityButton) + 1, _projectsNoticeLabel);

            // Colony project progress changes without any shop event: poll its revision
            _root.schedule.Execute(PollProjects).Every(500);

            // Show placeholder until layout is available
            _placeholder = new Label("Connect to AP server to load shop...");
            _placeholder.AddToClassList("ap-shop__placeholder");
            _root.Q<VisualElement>("ShopBody").Add(_placeholder);

            // If save already has layout, build immediately
            if (_saveData.ShopLayout != null && _saveData.ShopLayout.Count > 0)
                OnShopLayoutAvailable();

            // Connection fields (integrated into shop panel)
            _hostField = _root.Q<TextField>("HostField");
            _portField = _root.Q<TextField>("PortField");
            _slotField = _root.Q<TextField>("SlotField");
            _passwordField = _root.Q<TextField>("PasswordField");
            _connectButton = _root.Q<Button>("ConnectButton");
            _disconnectButton = _root.Q<Button>("DisconnectButton");
            _connectionStatusLabel = _root.Q<Label>("ConnectionStatus");

            // Typing in these fields must not trigger the game's hotkeys (#12)
            _textInputGuard.Attach(_hostField);
            _textInputGuard.Attach(_portField);
            _textInputGuard.Attach(_slotField);
            _textInputGuard.Attach(_passwordField);

            // Prefer the save's bound AP identity over PlayerPrefs. PlayerPrefs is
            // a per-Timberborn-process global, so loading a different save and
            // falling back to PlayerPrefs would surface the WRONG slot from a
            // previous manual connect (this was the AppieTimberIT vs AppieTimberFT
            // confusion in 2026-05-01 testing). Save data is per-save and
            // authoritative — only fall back to PlayerPrefs when this save has no
            // binding yet (truly fresh save, no AP data ever).
            //
            // Special case: if the save has a Host but no Slot (corruption pattern
            // from the pre-fix Save bug), populate Host/Port from the save and
            // leave Slot empty — forcing the user to type the correct slot rather
            // than auto-filling a wrong one from PlayerPrefs.
            bool saveHasHost = !string.IsNullOrEmpty(_saveData.SavedHost);
            bool saveHasSlot = !string.IsNullOrEmpty(_saveData.SavedSlot);

            if (saveHasHost)
            {
                _hostField.value = _saveData.SavedHost;
                _portField.value = _saveData.SavedPort > 0
                    ? _saveData.SavedPort.ToString()
                    : PlayerPrefs.GetString("AP_Port", "38281");
                _slotField.value = saveHasSlot ? _saveData.SavedSlot : "";
                if (!saveHasSlot)
                {
                    Debug.LogWarning("[Archipelago] This save has Host but no Slot — slot identity is incomplete (likely from the pre-fix Save bug). Enter the correct slot name to rebind.");
                }
            }
            else
            {
                _hostField.value = PlayerPrefs.GetString("AP_Host", "localhost");
                _portField.value = PlayerPrefs.GetString("AP_Port", "38281");
                _slotField.value = PlayerPrefs.GetString("AP_Slot", "");
            }

            ApplyLaunchArgs();

            _connectButton.RegisterCallback<ClickEvent>(_ => OnConnectClicked());
            _disconnectButton.RegisterCallback<ClickEvent>(_ => OnDisconnectClicked());

            ArchipelagoSaveData.OnShopLayoutAvailable += OnShopLayoutAvailable;
            ArchipelagoManager.OnItemReceived += OnItemReceived;
            ArchipelagoManager.OnConnectionChanged += OnConnectionChanged;
            _saveData.PendingGoods.Changed += UpdatePendingGoodsLabel;

            UpdateConnectionButtons();
            Debug.Log("[Archipelago] AP Shop ready — waiting for layout.");
        }

        public void Unload()
        {
            ArchipelagoSaveData.OnShopLayoutAvailable -= OnShopLayoutAvailable;
            ArchipelagoManager.OnItemReceived -= OnItemReceived;
            ArchipelagoManager.OnConnectionChanged -= OnConnectionChanged;
            _saveData.PendingGoods.Changed -= UpdatePendingGoodsLabel;
            _textInputGuard.ReleaseAll();
            // The panel root outlives the colony. Left attached, the shop would keep the
            // whole unloaded colony in memory and make every next load slower.
            _root?.RemoveFromHierarchy();
        }

        /// <summary>Root of the game's UI tree (the shop is reparented there in Load).</summary>
        internal VisualElement VisualTreeRoot => _root?.panel?.visualTree;

        public void Show()
        {
            _root.style.display = DisplayStyle.Flex;
            RefreshAll();
        }

        public void Hide()
        {
            // A hidden field keeps its focus; release it so the hotkeys come back (#12)
            _textInputGuard.BlurWithin(_root);
            _textInputGuard.ReleaseAll();
            _root.style.display = DisplayStyle.None;
        }

        // =================================================================
        // Layout available handler
        // =================================================================

        private void OnShopLayoutAvailable()
        {
            Debug.Log($"[Archipelago] ApShopPanel.OnShopLayoutAvailable fired, existing paths={_pathSlots.Count}");

            // Guard against double-build
            if (_pathSlots.Count > 0) return;

            _placeholder.style.display = DisplayStyle.None;
            _branchContainer.style.display = DisplayStyle.Flex;
            BuildBranchingUI();

            if (_root.style.display == DisplayStyle.Flex)
                RefreshAll();
        }

        // =================================================================
        // CARD-BASED UI (one item per path)
        // =================================================================

        private void BuildBranchingUI()
        {
            var grouped = _saveData.ShopLayout
                .GroupBy(s => s.Path)
                .OrderBy(g => g.Key)
                .ToDictionary(g => g.Key, g => g.OrderBy(s => s.Level).ToList());

            foreach (var (path, slots) in grouped)
            {
                // Build the full slot list for logic tracking
                var slotEntries = new List<BranchSlotEntry>();
                for (int i = 0; i < slots.Count; i++)
                {
                    slotEntries.Add(new BranchSlotEntry
                    {
                        Slot = slots[i],
                        Index = i,
                        Path = path,
                    });
                }
                _pathSlots[path] = slotEntries;

                // Build the visual card for this path
                var card = CreatePathCard(path, slots.Count);
                _branchContainer.Add(card.Container);
                _pathCards[path] = card;
            }

            Debug.Log($"[Archipelago] Branching shop built: {_saveData.ShopLayout.Count} slots across {grouped.Count} paths (card view).");
        }

        private PathCard CreatePathCard(string path, int totalSlots)
        {
            var card = new PathCard { Path = path, TotalSlots = totalSlots };

            card.Container = new VisualElement();
            card.Container.AddToClassList("ap-shop__path-card");

            // Header: path name
            var header = new Label($"Path {path}");
            header.AddToClassList("ap-shop__path-header");
            card.Container.Add(header);

            // Progress: "3 / 31"
            card.ProgressLabel = new Label("0 / " + totalSlots);
            card.ProgressLabel.AddToClassList("ap-shop__card-progress");
            card.Container.Add(card.ProgressLabel);

            // Building name (scouted or hidden)
            card.BuildingNameLabel = new Label("???");
            card.BuildingNameLabel.AddToClassList("ap-shop__card-building");
            card.Container.Add(card.BuildingNameLabel);

            // Price: "150 SC"
            card.PriceLabel = new Label("");
            card.PriceLabel.AddToClassList("ap-shop__card-price");
            card.Container.Add(card.PriceLabel);

            // Tier: "T1"
            card.TierLabel = new Label("");
            card.TierLabel.AddToClassList("ap-shop__card-tier");
            card.Container.Add(card.TierLabel);

            // Status message (tier requirement or "Complete!")
            card.StatusLabel = new Label("");
            card.StatusLabel.AddToClassList("ap-shop__card-status");
            card.StatusLabel.style.display = DisplayStyle.None;
            card.Container.Add(card.StatusLabel);

            // Colony project progress line (only when a project covers the next slot)
            card.ProjectLabel = new Label("");
            card.ProjectLabel.AddToClassList("ap-shop__card-status");
            card.ProjectLabel.style.whiteSpace = WhiteSpace.Normal;
            card.ProjectLabel.style.width = Length.Percent(100);
            card.ProjectLabel.style.display = DisplayStyle.None;
            card.Container.Add(card.ProjectLabel);

            // Expandable preview of both chapters (Colony Projects, paths A-C)
            card.DetailButton = new Button(() => OnDetailToggled(path)) { text = "Projects +" };
            card.DetailButton.AddToClassList("ap-connect__button");
            card.DetailButton.AddToClassList("ap-connect__button--secondary");
            card.DetailButton.style.display = DisplayStyle.None;
            card.Container.Add(card.DetailButton);

            card.DetailLabel = new Label("");
            card.DetailLabel.AddToClassList("ap-shop__card-status");
            card.DetailLabel.style.whiteSpace = WhiteSpace.Normal;
            card.DetailLabel.style.display = DisplayStyle.None;
            // Both chapters share the full width under the cards.
            _root.Q<VisualElement>("ShopBody").Add(card.DetailLabel);

            // Buy button
            card.BuyButton = new Button(() => OnCardBuyClicked(path)) { text = "Buy" };
            card.BuyButton.AddToClassList("ap-shop__card-buy");
            card.Container.Add(card.BuyButton);

            // Skip button
            card.SkipButton = new Button(() => OnCardSkipClicked(path)) { text = "Skip" };
            card.SkipButton.AddToClassList("ap-shop__card-skip");
            card.Container.Add(card.SkipButton);

            return card;
        }

        // =================================================================
        // Slot helpers
        // =================================================================

        private BranchSlotEntry GetNextEntry(string path)
        {
            if (!_pathSlots.TryGetValue(path, out var entries)) return null;
            return entries.FirstOrDefault(e => !IsBranchSlotChecked(e));
        }

        private int GetCheckedCount(string path)
        {
            if (!_pathSlots.TryGetValue(path, out var entries)) return 0;
            return entries.Count(e => IsBranchSlotChecked(e));
        }

        private bool IsBranchSlotChecked(BranchSlotEntry entry)
        {
            return _saveData.CheckedLocations.Contains(entry.Slot.LocationId.ToString());
        }

        /// <summary>
        /// Open through classic access OR a colony project route (or the B1 fallback).
        /// Unsupported or malformed project data blocks every purchase and skip.
        /// Both routes keep the sequential rule: the previous slot must be checked.
        /// </summary>
        private bool IsBranchSlotAvailable(BranchSlotEntry entry)
        {
            if (_saveData.Projects.Invalid) return false;
            if (entry.Index > 0 && (!_saveData.ReceivedItems.Contains("Blueprint: Forester")
                || !IsBranchSlotChecked(_pathSlots[entry.Path][entry.Index - 1])))
                return false;
            return IsClassicAccess(entry) || IsProjectAccess(entry);
        }

        private bool IsClassicAccess(BranchSlotEntry entry)
        {
            string faction = ApBuildingLocations.GetFaction();
            var capabilities = _saveData.ShopCapabilities;
            if (!ApBuildingLocations.IsTierUnlocked(entry.Slot.Tier, capabilities, faction))
                return false;
            if (!ApBuildingLocations.HasBuildingPrerequisites(entry.Slot.BuildingName, capabilities, faction))
                return false;

            return true;
        }

        private bool IsProjectAccess(BranchSlotEntry entry)
        {
            var projects = _saveData.Projects;
            return projects.Enabled
                && projects.Allows(entry.Slot.LocationId, _saveData.ShopCapabilities, _saveData.CheckedLocations);
        }

        private bool CanPurchaseBranchSlot(BranchSlotEntry entry)
        {
            if (!ArchipelagoManager.IsConnected) return false;
            if (IsBranchSlotChecked(entry)) return false;
            if (!IsBranchSlotAvailable(entry)) return false;
            if (_scienceService.SciencePoints < entry.Slot.Price) return false;
            return true;
        }

        /// <summary>What the slot still needs; never reveals the item it holds.</summary>
        private string GetLockReason(BranchSlotEntry entry)
        {
            bool previousChecked = entry.Index == 0
                || IsBranchSlotChecked(_pathSlots[entry.Path][entry.Index - 1]);
            return ApBuildingLocations.DescribeShopLock(
                entry.Slot.Tier, entry.Slot.BuildingName, entry.Index == 0, previousChecked,
                entry.Slot.Price, _scienceService.SciencePoints, _saveData.ShopCapabilities,
                ApBuildingLocations.GetFaction());
        }

        // =================================================================
        // Actions
        // =================================================================

        private void OnCardBuyClicked(string path)
        {
            var entry = GetNextEntry(path);
            if (entry == null || !CanPurchaseBranchSlot(entry)) return;

            _scienceService.SubtractPoints(entry.Slot.Price);
            ArchipelagoManager.SendLocationCheck(entry.Slot.LocationId);
            _saveData.CheckedLocations.Add(entry.Slot.LocationId.ToString());
            _saveData.HintScoutedNextSlots();

            Debug.Log($"[Archipelago] Shop buy: {entry.Path}-{entry.Index + 1} " +
                      $"(loc={entry.Slot.LocationId}, cost={entry.Slot.Price})");
            RefreshAll();
        }

        private void OnCardSkipClicked(string path)
        {
            if (!ArchipelagoManager.IsConnected) return;
            var entry = GetNextEntry(path);
            if (entry == null) return;
            if (_saveData.SkipsAvailable <= 0) return;
            if (!IsBranchSlotAvailable(entry)) return;

            _saveData.SkipsAvailable--;
            ArchipelagoManager.SendLocationCheck(entry.Slot.LocationId);
            _saveData.CheckedLocations.Add(entry.Slot.LocationId.ToString());
            _saveData.HintScoutedNextSlots();

            Debug.Log($"[Archipelago] Shop skip: {entry.Path}-{entry.Index + 1} " +
                      $"(loc={entry.Slot.LocationId}, skips remaining={_saveData.SkipsAvailable})");
            RefreshAll();
        }

        private void OnDetailToggled(string path)
        {
            if (!_pathCards.TryGetValue(path, out var card)) return;
            foreach (var other in _pathCards.Values)
                if (other != card) other.DetailOpen = false;
            card.DetailOpen = !card.DetailOpen;
            RefreshAll();
        }

        /// <summary>Good ids in project text become the in-game names.</summary>
        private static string ThemeProjectText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            foreach (var id in new[] { "TreatedPlank", "PineResin", "ScrapMetal", "Water" })
                text = System.Text.RegularExpressions.Regex.Replace(
                    text, $@"\b{id}\b", ApEffectHandler.GoodDisplayName(id));
            return text;
        }

        private void PollProjects()
        {
            int revision = _saveData.Projects.Revision;
            if (revision == _lastProjectsRevision && _lastMineVerified == MineOutputTracker.Verified) return;
            _lastMineVerified = MineOutputTracker.Verified;
            _lastProjectsRevision = revision;
            if (_root.style.display == DisplayStyle.Flex)
                RefreshAll();
        }

        private void ToggleLogVisibility()
        {
            _eventLogPanel.Hidden = !_eventLogPanel.Hidden;
            UpdateLogVisibilityButton();
        }

        private void UpdateLogVisibilityButton()
        {
            _logVisibilityButton.text = _eventLogPanel.Hidden ? "AP log: Hidden" : "AP log: Shown";
        }

        // =================================================================
        // Refresh
        // =================================================================

        private void RefreshAll()
        {
            _scienceLabel.text = $"Science: {_scienceService.SciencePoints}";
            _statusLabel.text = ArchipelagoManager.IsConnected
                ? $"Connected as {ArchipelagoManager.CurrentSlot}"
                : "Not connected";
            UpdatePendingGoodsLabel();
            _lastProjectsRevision = _saveData.Projects.Revision;

            if (_pathCards.Count == 0) return;

            var projects = _saveData.Projects;
            if (projects.Invalid)
            {
                _projectsNoticeLabel.text = "Colony projects data is unsupported or malformed. Buying and skipping are off until the seed is updated.";
                _projectsNoticeLabel.style.display = DisplayStyle.Flex;
            }
            else
            {
                _projectsNoticeLabel.style.display = DisplayStyle.None;
            }

            if (_skipsLabel != null)
                _skipsLabel.text = $"Skips: {_saveData.SkipsAvailable}";

            bool connected = ArchipelagoManager.IsConnected;

            foreach (var (path, card) in _pathCards)
            {
                int checkedCount = GetCheckedCount(path);
                card.ProgressLabel.text = $"{checkedCount} / {card.TotalSlots}";

                var next = GetNextEntry(path);

                // Colony project progress for the next slot, and the two-chapter preview.
                string projectLine = "";
                string preview = "";
                if (projects.Enabled)
                {
                    if (next != null)
                        projectLine = ThemeProjectText(projects.Describe(
                            next.Slot.LocationId, _saveData.ShopCapabilities, _saveData.CheckedLocations));
                    preview = ThemeProjectText(projects.Preview(
                        path, _saveData.ShopCapabilities, _saveData.CheckedLocations));
                    if (preview.Length > 0)
                    {
                        string title = path == "A" ? "Wood processing" : path == "B" ? "Water management" : "Scrap collection";
                        preview = title + "   |   Best stock after unlocks. Each project opens five purchases.\n" + preview;
                        if (path == "C" && ApBuildingLocations.GetFaction() == "Folktails")
                            preview += _saveData.ShopCapabilities != _saveData.ReceivedItems
                                ? "\nMine production verified. It counts as a scrap source in this shop."
                                : "\nA working Mine can replace the Flag here. Produce scrap while connected with the Mine and wood chain unlocked.";
                    }
                }
                card.ProjectLabel.text = projectLine.Split('|')[0].Trim();
                card.ProjectLabel.style.display = projectLine.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
                bool hasPreview = preview.Length > 0;
                card.DetailButton.text = card.DetailOpen ? "Projects -" : "Projects +";
                card.DetailButton.style.display = hasPreview ? DisplayStyle.Flex : DisplayStyle.None;
                card.DetailLabel.text = preview;
                card.DetailLabel.style.display = hasPreview && card.DetailOpen ? DisplayStyle.Flex : DisplayStyle.None;

                if (next == null)
                {
                    // Path complete
                    card.ProjectLabel.style.display = DisplayStyle.None;
                    card.BuildingNameLabel.style.display = DisplayStyle.None;
                    card.PriceLabel.style.display = DisplayStyle.None;
                    card.TierLabel.style.display = DisplayStyle.None;
                    card.BuyButton.style.display = DisplayStyle.None;
                    card.SkipButton.style.display = DisplayStyle.None;
                    card.StatusLabel.text = "Complete!";
                    card.StatusLabel.style.display = DisplayStyle.Flex;
                    card.Container.RemoveFromClassList("ap-shop__path-card--available");
                    card.Container.RemoveFromClassList("ap-shop__path-card--locked");
                    card.Container.AddToClassList("ap-shop__path-card--complete");
                }
                else if (!IsBranchSlotAvailable(next))
                {
                    // Tier locked
                    bool scouted = _saveData.ScoutedPaths.Contains(path);
                    card.BuildingNameLabel.text = scouted ? GetScoutedName(next.Slot) : "???";
                    card.BuildingNameLabel.style.display = DisplayStyle.Flex;
                    card.PriceLabel.text = $"{next.Slot.Price} SC";
                    card.PriceLabel.style.display = DisplayStyle.Flex;
                    card.TierLabel.text = $"T{next.Slot.Tier}";
                    card.TierLabel.style.display = DisplayStyle.Flex;
                    card.BuyButton.style.display = DisplayStyle.Flex;
                    card.BuyButton.SetEnabled(false);
                    card.SkipButton.style.display = DisplayStyle.None;
                    card.StatusLabel.text = projects.Invalid
                        ? "Unsupported colony project data"
                        : (projectLine.Length > 0 ? "Classic route: " : "") + GetLockReason(next);
                    card.StatusLabel.style.whiteSpace = WhiteSpace.Normal;
                    card.StatusLabel.style.display = DisplayStyle.Flex;
                    card.Container.RemoveFromClassList("ap-shop__path-card--available");
                    card.Container.RemoveFromClassList("ap-shop__path-card--complete");
                    card.Container.AddToClassList("ap-shop__path-card--locked");
                }
                else
                {
                    // Available
                    bool scouted = _saveData.ScoutedPaths.Contains(path);
                    card.BuildingNameLabel.text = scouted ? GetScoutedName(next.Slot) : "???";
                    card.BuildingNameLabel.style.display = DisplayStyle.Flex;
                    bool canAfford = _scienceService.SciencePoints >= next.Slot.Price;
                    card.PriceLabel.text = $"{next.Slot.Price} SC";
                    card.PriceLabel.style.display = DisplayStyle.Flex;
                    card.TierLabel.text = $"T{next.Slot.Tier}";
                    card.TierLabel.style.display = DisplayStyle.Flex;
                    card.BuyButton.style.display = DisplayStyle.Flex;
                    card.BuyButton.SetEnabled(canAfford && connected);
                    card.SkipButton.style.display = (_saveData.SkipsAvailable > 0)
                        ? DisplayStyle.Flex : DisplayStyle.None;
                    card.SkipButton.SetEnabled(connected);
                    // Only science can be missing here: "Needs: 120 science".
                    card.StatusLabel.text = canAfford ? "" : $"Needs {next.Slot.Price} science";
                    card.StatusLabel.style.display = canAfford ? DisplayStyle.None : DisplayStyle.Flex;
                    card.Container.RemoveFromClassList("ap-shop__path-card--locked");
                    card.Container.RemoveFromClassList("ap-shop__path-card--complete");
                    card.Container.AddToClassList("ap-shop__path-card--available");
                }
            }
        }

        // =================================================================
        // Scout name resolution
        // =================================================================

        /// <summary>
        /// Returns the display name for a scouted shop slot.
        /// Prefers the actual AP item name from ShopPlacements (v0.0.6+), which
        /// reflects what the multiworld placed at the location after fill.
        /// Falls back to ShopSlot.BuildingName for seeds generated with v0.0.5.x
        /// slot_data that lacks the shop_placements field.
        /// Strips the "Blueprint: " prefix for cleaner display.
        /// </summary>
        private string GetScoutedName(ShopSlot slot)
        {
            var locIdStr = slot.LocationId.ToString();
            if (_saveData.ShopPlacements.TryGetValue(locIdStr, out var apName) &&
                !string.IsNullOrEmpty(apName))
            {
                // Strip "Blueprint: " prefix — players see building names, not AP item names.
                // Non-blueprint items (Boost, Skip, Filler) display their full AP name.
                return apName.StartsWith("Blueprint: ")
                    ? apName.Substring("Blueprint: ".Length)
                    : apName;
            }
            // Backward-compat: v0.0.5.x slot_data, no shop_placements
            return slot.BuildingName;
        }

        // =================================================================
        // Event handlers
        // =================================================================

        private void UpdatePendingGoodsLabel()
        {
            if (_pendingGoodsLabel == null) return;
            var pending = _saveData.PendingGoods;
            _pendingGoodsLabel.text = pending.IsEmpty
                ? ""
                : $"Waiting for storage: {pending.Describe(ApEffectHandler.GoodDisplayName)}";
            _pendingGoodsLabel.style.display = pending.IsEmpty ? DisplayStyle.None : DisplayStyle.Flex;
        }

        private void OnItemReceived(ApItem item)
        {
            _saveData.ReceivedItems.Add(item.ItemName);
            if (_root.style.display == DisplayStyle.Flex)
                RefreshAll();
        }

        private void OnConnectionChanged(bool connected, string message)
        {
            Debug.Log($"[Archipelago] ShopPanel.OnConnectionChanged: connected={connected}, message={message}");
            if (_connectionStatusLabel != null)
                _connectionStatusLabel.text = message;
            UpdateConnectionButtons();
            if (_root.style.display == DisplayStyle.Flex)
                RefreshAll();
        }

        // =================================================================
        // Connection logic (merged from ArchipelagoConnectPanel)
        // =================================================================

        // Set once per game process: the launch arguments describe the session the
        // player just started, not every save they load afterwards.
        private static bool _launchArgsConsumed;

        /// <summary>
        /// Prefills the connect fields from the launcher's --ap-* arguments, over the
        /// save binding and PlayerPrefs. It never connects: the player still presses
        /// Connect, so launching cannot switch a save to another slot on its own.
        /// If the save is bound to a different slot, the fields still show the launch
        /// values but the status line names the bound slot so the mismatch is visible.
        /// </summary>
        private void ApplyLaunchArgs()
        {
            if (_launchArgsConsumed) return;
            _launchArgsConsumed = true;

            var launch = ApLaunchArgs.Current;
            if (launch == null) return;

            if (!string.IsNullOrEmpty(launch.Host)) _hostField.value = launch.Host;
            if (launch.Port > 0) _portField.value = launch.Port.ToString();
            if (!string.IsNullOrEmpty(launch.Slot)) _slotField.value = launch.Slot;
            // The launcher never passes a password. Clear the field so a value left from
            // an earlier session or autofill cannot be sent to the launched room.
            _passwordField.value = string.Empty;
            Debug.Log($"[Archipelago] Connect fields prefilled from launch arguments (host={launch.Host}, port={launch.Port}, slot={launch.Slot}).");

            bool boundToOther = !string.IsNullOrEmpty(_saveData.SavedSlot)
                && !string.IsNullOrEmpty(launch.Slot)
                && !string.Equals(_saveData.SavedSlot, launch.Slot, System.StringComparison.Ordinal);
            if (_connectionStatusLabel != null)
            {
                _connectionStatusLabel.text = boundToOther
                    ? $"Launch slot '{launch.Slot}' differs from this save's slot '{_saveData.SavedSlot}'. Load a matching save or start a new colony."
                    : "Connection details filled in from the launcher. Type the room password if it has one, then press Connect.";
            }
        }

        private void OnConnectClicked()
        {
            var host = _hostField.value.Trim();
            if (!int.TryParse(_portField.value.Trim(), out var port))
            {
                _connectionStatusLabel.text = "Invalid port number";
                return;
            }
            var slot = _slotField.value.Trim();
            var password = _passwordField.value;

            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(slot))
            {
                _connectionStatusLabel.text = "Host and slot are required";
                return;
            }

            PlayerPrefs.SetString("AP_Host", host);
            PlayerPrefs.SetString("AP_Port", port.ToString());
            PlayerPrefs.SetString("AP_Slot", slot);
            PlayerPrefs.Save();

            _connectionStatusLabel.text = "Connecting...";
            // Returns at once; the result arrives through OnConnectionChanged.
            ArchipelagoManager.Connect(host, port, slot, password);
            UpdateConnectionButtons();
        }

        private void OnDisconnectClicked()
        {
            ArchipelagoManager.Disconnect();
        }

        private void UpdateConnectionButtons()
        {
            var connected = ArchipelagoManager.IsConnected;
            var connecting = ArchipelagoManager.IsConnecting;
            _connectButton?.SetEnabled(!connected && !connecting);
            // Disconnect also cancels a connect that is still waiting for the server.
            _disconnectButton?.SetEnabled(connected || connecting);
        }

        // =================================================================
        // Data models
        // =================================================================

        private class BranchSlotEntry
        {
            public ShopSlot Slot;
            public int Index;
            public string Path;
        }

        private class PathCard
        {
            public string Path;
            public int TotalSlots;
            public VisualElement Container;
            public Label ProgressLabel;
            public Label BuildingNameLabel;
            public Label PriceLabel;
            public Label TierLabel;
            public Label StatusLabel;
            public Label ProjectLabel;
            public Button DetailButton;
            public Label DetailLabel;
            public bool DetailOpen;
            public Button BuyButton;
            public Button SkipButton;
        }
    }
}
