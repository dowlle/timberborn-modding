namespace ArchipelagoIntegration
{
    /// <summary>
    /// Rules for the "Unlock: 30x Speed" useful item. Pure logic without Unity types so
    /// it can be contract-tested; ApSpeedButton applies the result to the UI.
    ///
    /// The unlock lives in ArchipelagoSaveData.ReceivedItems (already persisted), so a
    /// reload restores it and a disconnect never takes it away: the item was received
    /// and is part of the save.
    /// </summary>
    public static class ApSpeedUnlock
    {
        public const string ItemName = "Unlock: 30x Speed";
        public const float Speed = 30f;

        public static bool IsSpeedUnlockItem(string itemName)
        {
            return itemName == ItemName;
        }

        /// <summary>The button exists only once the item has been received.</summary>
        public static bool IsVisible(bool unlocked)
        {
            return unlocked;
        }

        /// <summary>
        /// Disabled while another system holds the speed lock (SpeedLockChangedEvent),
        /// matching the vanilla speed buttons. While paused the button stays enabled and
        /// resumes at 30x, like the vanilla speed buttons.
        /// </summary>
        public static bool IsEnabled(bool unlocked, bool speedLocked)
        {
            return unlocked && !speedLocked;
        }

        public static bool IsHighlighted(bool unlocked, float currentSpeed)
        {
            return unlocked && currentSpeed == Speed;
        }
    }
}
