using Bindito.Core;
using Timberborn.BottomBarSystem;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Bindito configurator for the Game scene context.
    /// Registers all Archipelago singletons that need access to in-game services.
    /// </summary>
    [Context("Game")]
    public class ArchipelagoConfigurator : Configurator
    {
        protected override void Configure()
        {
            Bind<ApItemReceiver>().AsSingleton();
            Bind<BuildingUnlockToolRefresher>().AsSingleton();
            Bind<VanillaUnlockBlocker>().AsSingleton();
            // AP logo instead of the blocked "2147M" unlock cost (#21)
            Bind<ApUnlockCostDisplay>().AsSingleton();
            Bind<ArchipelagoConnectPanel>().AsSingleton();
            Bind<ArchipelagoSaveData>().AsSingleton();
            Bind<ApEventLogPanel>().AsSingleton();

            // Survived droughts and badtides, counted when each hazard ends
            Bind<HazardSurvivalTracker>().AsSingleton();

            // Verified local Folktails Mine ScrapMetal output, per colony (colony projects)
            Bind<MineOutputTracker>().AsSingleton();

            // Milestone tracking (population, wellbeing, survival, wonder)
            Bind<ApMilestoneTracker>().AsSingleton();

            // Goal tracking (modular victory conditions)
            Bind<ApGoalCelebration>().AsSingleton();
            Bind<ApGoalTracker>().AsSingleton();

            // 30x speed button, unlocked by the "Unlock: 30x Speed" item
            Bind<ApSpeedButton>().AsSingleton();

            // Effect handling (filler, traps, boosts)
            Bind<ApEffectHandler>().AsSingleton();

            // Cycle observability — logs CycleStarted/Ended/DayStarted with
            // weather + history snapshots. Critical for catching post-trap
            // state regressions (e.g., the post-v0.0.4 water-spawn issue).
            Bind<CycleEventObserver>().AsSingleton();

            // AP Shop (tiered location check panel)
            Bind<ApShopPanel>().AsSingleton();
            Bind<ApShopTool>().AsSingleton();
            Bind<ApShopButton>().AsSingleton();
            MultiBind<BottomBarModule>().ToProvider<ApBottomBarModuleProvider>().AsSingleton();
        }

        private class ApBottomBarModuleProvider : IProvider<BottomBarModule>
        {
            private readonly ApShopButton _apShopButton;

            public ApBottomBarModuleProvider(ApShopButton apShopButton)
            {
                _apShopButton = apShopButton;
            }

            public BottomBarModule Get()
            {
                var builder = new BottomBarModule.Builder();
                builder.AddLeftSectionElement(_apShopButton, 100);
                return builder.Build();
            }
        }
    }
}
