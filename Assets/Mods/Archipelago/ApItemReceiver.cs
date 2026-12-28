using System;
using System.Collections.Generic;
using Timberborn.Buildings;
using Timberborn.ScienceSystem;
using Timberborn.SingletonSystem;
using Timberborn.TemplateSystem;
using UnityEngine;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Receives items from the Archipelago server and unlocks the corresponding
    /// buildings in-game via BuildingUnlockingService.
    /// BuildingUnlockToolRefresher handles the toolbar UI refresh reactively
    /// via the BuildingUnlockedEvent → TryToUnlock event bridge.
    /// </summary>
    public class ApItemReceiver : ILoadableSingleton, IUnloadableSingleton
    {
        private readonly BuildingUnlockingService _buildingUnlockingService;
        private readonly TemplateNameMapper _templateNameMapper;
        private readonly ArchipelagoSaveData _saveData;

        // AP item name → BuildingSpec for fast lookup on each received item
        private readonly Dictionary<string, BuildingSpec> _itemNameToSpec = new();

        // Tracks specs currently being AP-unlocked so other hooks can skip them
        private static readonly HashSet<BuildingSpec> _apUnlocking = new();
        public static bool IsApUnlock(BuildingSpec spec) => _apUnlocking.Contains(spec);

        public ApItemReceiver(
            BuildingUnlockingService buildingUnlockingService,
            TemplateNameMapper templateNameMapper,
            ArchipelagoSaveData saveData)
        {
            _buildingUnlockingService = buildingUnlockingService;
            _templateNameMapper = templateNameMapper;
            _saveData = saveData;
        }

        public void Load()
        {
            string faction = ApBuildingLocations.GetFaction();
            foreach (var entry in ApBuildingLocations.GetEntries(faction))
            {
                var templateName = entry.Key;
                var buildingName = entry.Value;
                var itemName = $"Blueprint: {buildingName}";

                if (!_templateNameMapper.TryGetTemplate(templateName, out var template))
                {
                    Debug.LogWarning($"[Archipelago] Template not found for item receiver: {templateName}");
                    continue;
                }

                var spec = template.GetSpec<BuildingSpec>();
                if (spec == null)
                {
                    Debug.LogWarning($"[Archipelago] No BuildingSpec on template: {templateName}");
                    continue;
                }

                _itemNameToSpec[itemName] = spec;
            }

            Debug.Log($"[Archipelago] Item receiver ready — {_itemNameToSpec.Count} {faction} buildings mapped.");
            ArchipelagoManager.OnItemReceived += HandleItem;
        }

        public void Unload()
        {
            ArchipelagoManager.OnItemReceived -= HandleItem;
        }

        private void HandleItem(ApItem item)
        {
            // Track all received items for tier gate evaluation and save persistence
            _saveData.ReceivedItems.Add(item.ItemName);

            // Handle Scout items — idempotent (set-based), safe to replay.
            // A scouted path reveals and hints only its next unbought slot; the shop
            // hints each following slot when the path advances to it.
            if (item.ItemName.StartsWith("Scout: Path "))
            {
                var pathLetter = item.ItemName.Substring("Scout: Path ".Length);
                bool alreadyScouted = _saveData.ScoutedPaths.Contains(pathLetter);
                _saveData.ScoutedPaths.Add(pathLetter);

                if (!item.IsReplay && !alreadyScouted)
                {
                    Debug.Log($"[Archipelago] Path {pathLetter} scouted (from {item.SenderName})");
                    ArchipelagoManager.PostLogMessage($"Path {pathLetter} scouted: next unlock revealed.");
                }

                // Hints at most one location per scouted path, each location once per
                // save, so replays and repeats never announce the whole path.
                _saveData.HintScoutedNextSlots();
                return;
            }

            // Handle Skip items — lost on restart (not idempotent)
            if (item.ItemName == "Skip")
            {
                if (item.IsReplay && ItemReplayTracker.SkipsOnReplay(item.ItemName))
                {
                    Debug.Log($"[Archipelago] Skipping replay Skip item (index {item.ItemIndex})");
                    return;
                }
                _saveData.SkipsAvailable++;
                Debug.Log($"[Archipelago] Received Skip item (total: {_saveData.SkipsAvailable}) from {item.SenderName}");
                ArchipelagoManager.PostReceivedItem(item, "Skip", $" (total: {_saveData.SkipsAvailable})");
                return;
            }

            // Handle progressive items — resolve to the next building in the chain
            if (_saveData.ProgressiveChains.TryGetValue(item.ItemName, out var chain))
            {
                if (!_saveData.ProgressiveCounters.ContainsKey(item.ItemName))
                    _saveData.ProgressiveCounters[item.ItemName] = 0;

                int idx = _saveData.ProgressiveCounters[item.ItemName];
                _saveData.ProgressiveCounters[item.ItemName]++;

                if (idx < chain.Count)
                {
                    var buildingName = chain[idx];
                    var blueprintName = $"Blueprint: {buildingName}";
                    // Also track the resolved blueprint name for any code checking specific buildings
                    _saveData.ReceivedItems.Add(blueprintName);

                    if (_itemNameToSpec.TryGetValue(blueprintName, out var progSpec))
                    {
                        _apUnlocking.Add(progSpec);
                        try
                        {
                            _buildingUnlockingService.UnlockIgnoringCost(progSpec);
                            Debug.Log($"[Archipelago] Progressive unlock: {item.ItemName} → {buildingName} (from {item.SenderName})");
                            ArchipelagoManager.PostReceivedItem(item, $"{item.ItemName} ({buildingName})");
                        }
                        catch (Exception ex)
                        {
                            Debug.LogError($"[Archipelago] Unlock THREW for {item.ItemName} → {buildingName}: {ex}");
                        }
                        finally
                        {
                            _apUnlocking.Remove(progSpec);
                        }
                    }
                    else
                    {
                        Debug.LogWarning($"[Archipelago] Progressive chain building not found: {blueprintName}");
                    }
                }
                else
                {
                    Debug.LogWarning($"[Archipelago] Progressive item {item.ItemName} received beyond chain length ({idx} >= {chain.Count})");
                }
                return;
            }

            if (_itemNameToSpec.TryGetValue(item.ItemName, out var spec))
            {
                _apUnlocking.Add(spec);
                try
                {
                    _buildingUnlockingService.UnlockIgnoringCost(spec);
                    Debug.Log($"[Archipelago] Unlocked building: {item.ItemName} (from {item.SenderName})");
                    ArchipelagoManager.PostReceivedItem(item, item.ItemName);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[Archipelago] Unlock THREW for {item.ItemName}: {ex}");
                }
                finally
                {
                    _apUnlocking.Remove(spec);
                }
            }
            else
            {
                // During replay, skip traps (unfair on a fresh start). Filler replays
                // into the pending-goods ledger: ProcessedItemIndex already stops items
                // this save has handled from reaching here, so a new game gets every
                // received resource back and a reload never adds the same item twice.
                // Boosts are handled idempotently by ApEffectHandler via ActiveBoosts check
                if (item.IsReplay && ItemReplayTracker.SkipsOnReplay(item.ItemName))
                {
                    Debug.Log($"[Archipelago] Skipping replay {item.ItemName} (index {item.ItemIndex})");
                    return;
                }

                // The 30x speed unlock is a save-persisted flag (ReceivedItems, added above).
                // ApSpeedButton reads it on the main thread; idempotent, so safe to replay.
                if (ApSpeedUnlock.IsSpeedUnlockItem(item.ItemName))
                {
                    Debug.Log($"[Archipelago] 30x speed unlocked (from {item.SenderName})");
                    ArchipelagoManager.PostReceivedItem(item, item.ItemName);
                    return;
                }

                // Once the goal is sent, traps no longer land: a won colony should not
                // die from the items the server collects or releases afterwards.
                if (_saveData.GoalAchieved && ItemReplayTracker.SkipsAfterGoal(item.ItemName))
                {
                    Debug.Log($"[Archipelago] Ignoring {item.ItemName} after goal (index {item.ItemIndex})");
                    ArchipelagoManager.PostReceivedItem(item, item.ItemName, " (ignored, goal complete)");
                    return;
                }

                // Route non-blueprint items (filler, traps, boosts) to effect handler
                if (ApEffectHandler.Instance != null)
                {
                    ApEffectHandler.Instance.HandleEffect(item);
                }
                else
                {
                    Debug.Log($"[Archipelago] Received non-blueprint item: {item.ItemName} (from {item.SenderName})");
                    ArchipelagoManager.PostReceivedItem(item, item.ItemName);
                }
            }
        }

    }
}
