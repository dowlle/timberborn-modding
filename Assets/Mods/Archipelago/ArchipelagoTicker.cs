using UnityEngine;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Persistent MonoBehaviour that ticks the Archipelago item queue every frame.
    /// Created once in ArchipelagoStarter.StartMod() and kept alive for the full
    /// process lifetime via DontDestroyOnLoad.
    /// </summary>
    internal sealed class ArchipelagoTicker : MonoBehaviour
    {
        private void Update()
        {
            // Always: applies finished logins and socket closes, send completions and retries.
            // It only reads queues and issues async sends, so it never waits on the network.
            ArchipelagoManager.DrainItemQueue();

            // Saved project targets also count stock while the room is offline.
            ApMilestoneTracker.Instance?.CheckMilestones();
            if (ArchipelagoManager.IsConnected)
            {
                ApGoalTracker.Instance?.CheckGoals();
            }

            // Process queued weather traps even when disconnected (trap already received)
            ApEffectHandler.Instance?.ProcessWeatherQueue();

            // Deliver received goods waiting for storage, also while disconnected
            ApEffectHandler.Instance?.ProcessPendingGoods();
        }
    }
}
