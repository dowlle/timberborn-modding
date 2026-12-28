using System;
using System.Collections.Generic;
using Timberborn.BlockSystem;
using Timberborn.EntitySystem;
using Timberborn.Persistence;
using Timberborn.SingletonSystem;
using Timberborn.TemplateSystem;
using Timberborn.Workshops;
using Timberborn.WorldPersistence;
using Timberborn.BaseComponentSystem;
using Timberborn.TemplateInstantiation;
using UnityEngine;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Records, per colony, that a Folktails Mine (template Mine.Folktails) really
    /// finished a ScrapMetal production. It listens to Manufactory.ProductionFinished,
    /// the same pattern the game's ProducePlanksInDay achievement uses, and reads
    /// nothing else from the game. Nothing is ever written to inventories or goods.
    ///
    /// Persisted in its own saveable singleton, like the game achievements, so it
    /// survives save and reload. MineOutputTracker.Verified is false when no tracker
    /// is loaded (after unload), and true only after matching production seen while
    /// a valid projects session was connected, in this colony's slot and seed.
    /// </summary>
    public class MineOutputTracker : ILoadableSingleton, IUnloadableSingleton, ISaveableSingleton
    {
        private static readonly SingletonKey MineOutputKey = new("MineOutputTracker");
        private static readonly PropertyKey<bool> VerifiedKey = new("Verified");
        private static readonly PropertyKey<string> SlotKey = new("Slot");
        private static readonly PropertyKey<string> SeedKey = new("Seed");

        private static MineOutputTracker _instance;

        /// <summary>
        /// True only after a real matching Mine production, kept across reload. False
        /// while no tracker is loaded, so it is false after unload.
        /// </summary>
        internal static bool Verified => _instance != null && _instance.IsVerified;

        private readonly EventBus _eventBus;
        private readonly ISingletonLoader _singletonLoader;
        private readonly EntityComponentRegistry _entityComponentRegistry;
        private readonly ArchipelagoSaveData _saveData;
        private readonly HashSet<Manufactory> _mines = new();

        private bool _verified;
        private string _verifiedSlot = "";
        private string _verifiedSeed = "";

        public MineOutputTracker(EventBus eventBus, ISingletonLoader singletonLoader,
                                 EntityComponentRegistry entityComponentRegistry,
                                 ArchipelagoSaveData saveData)
        {
            _eventBus = eventBus;
            _singletonLoader = singletonLoader;
            _entityComponentRegistry = entityComponentRegistry;
            _saveData = saveData;
        }

        private bool IsVerified =>
            _verified && MineOutputTrackerCore.SavedStillApplies(
                _verified, _verifiedSlot, _verifiedSeed, _saveData.SavedSlot, _saveData.SavedSeed);

        public void Load()
        {
            if (_singletonLoader.TryGetSingleton(MineOutputKey, out var loader) && loader.Has(VerifiedKey))
            {
                _verified = loader.Get(VerifiedKey);
                _verifiedSlot = loader.Has(SlotKey) ? loader.Get(SlotKey) : "";
                _verifiedSeed = loader.Has(SeedKey) ? loader.Get(SeedKey) : "";
            }
            _instance = this;
            _eventBus.Register(this);
            foreach (var manufactory in _entityComponentRegistry.GetEnabled<Manufactory>())
                AddIfMine(manufactory);
        }

        public void Unload()
        {
            try { _eventBus.Unregister(this); }
            catch { /* already torn down */ }
            foreach (var mine in _mines)
                mine.ProductionFinished -= OnProductionFinished;
            _mines.Clear();
            if (ReferenceEquals(_instance, this)) _instance = null;
        }

        public void Save(ISingletonSaver singletonSaver)
        {
            // Only a real verification is written; nothing is saved otherwise.
            if (!_verified) return;
            var saver = singletonSaver.GetSingleton(MineOutputKey);
            saver.Set(VerifiedKey, true);
            saver.Set(SlotKey, _verifiedSlot ?? "");
            saver.Set(SeedKey, _verifiedSeed ?? "");
        }

        [OnEvent]
        public void OnEnteredFinishedState(EnteredFinishedStateEvent e)
        {
            var manufactory = e.BlockObject.GetComponent<Manufactory>();
            if (manufactory != null) AddIfMine(manufactory);
        }

        [OnEvent]
        public void OnExitedFinishedState(ExitedFinishedStateEvent e)
        {
            var manufactory = e.BlockObject.GetComponent<Manufactory>();
            if (manufactory == null) return;
            _mines.Remove(manufactory);
            manufactory.ProductionFinished -= OnProductionFinished;
        }

        private void AddIfMine(Manufactory manufactory)
        {
            var template = manufactory.GetComponent<TemplateSpec>();
            if (template == null || template.TemplateName != MineOutputTrackerCore.TemplateName) return;
            if (_mines.Add(manufactory))
                manufactory.ProductionFinished += OnProductionFinished;
        }

        private void OnProductionFinished(object sender, EventArgs e)
        {
            if (IsVerified) return;
            var manufactory = (Manufactory)sender;
            if (!manufactory.HasCurrentRecipe) return;
            var template = manufactory.GetComponent<TemplateSpec>();
            bool session = MineOutputTrackerCore.SessionValid(
                ArchipelagoManager.IsConnected, _saveData.Projects.Enabled, _saveData.Projects.Invalid);
            bool now = MineOutputTrackerCore.AfterProduction(
                false, session, template?.TemplateName, manufactory.CurrentRecipe.Id);
            if (!now) return;
            _verified = true;
            _verifiedSlot = _saveData.SavedSlot ?? "";
            _verifiedSeed = _saveData.SavedSeed ?? "";
            Debug.Log("[Archipelago] Verified Mine.Folktails ScrapMetal output for this colony");
        }
    }
}
