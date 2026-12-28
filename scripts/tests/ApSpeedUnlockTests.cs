using System;
using ArchipelagoIntegration;

// Standalone test executable; compile together with ApSpeedUnlock.cs and ItemReplayTracker.cs.
public static class ApSpeedUnlockTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL: " + message);
    }

    public static int Main()
    {
        Check(ApSpeedUnlock.ItemName == "Unlock: 30x Speed", "exact item name");
        Check(ApSpeedUnlock.IsSpeedUnlockItem("Unlock: 30x Speed"), "item recognised");
        Check(!ApSpeedUnlock.IsSpeedUnlockItem("Unlock: 30x speed"), "name is case sensitive");
        Check(!ApSpeedUnlock.IsSpeedUnlockItem("Blueprint: Forester"), "other items ignored");
        Check(!ApSpeedUnlock.IsSpeedUnlockItem(null), "null ignored");

        // Reload restores the unlock from ReceivedItems: visible and enabled again.
        Check(!ApSpeedUnlock.IsVisible(false) && ApSpeedUnlock.IsVisible(true), "visible only when unlocked");
        Check(!ApSpeedUnlock.IsEnabled(false, false), "locked item: disabled");
        Check(ApSpeedUnlock.IsEnabled(true, false), "unlocked: enabled");
        Check(!ApSpeedUnlock.IsEnabled(true, true), "speed lock disables the button");

        // Highlight follows the current speed; pause (0) and other speeds are not 30x.
        Check(ApSpeedUnlock.IsHighlighted(true, 30f), "highlighted at 30x");
        Check(!ApSpeedUnlock.IsHighlighted(true, 0f), "not highlighted while paused");
        Check(!ApSpeedUnlock.IsHighlighted(true, 3f), "not highlighted at 3x");
        Check(!ApSpeedUnlock.IsHighlighted(false, 30f), "not highlighted when locked");

        // Replay (new colony) applies the unlock; it is neither a trap nor a Skip.
        Check(!ItemReplayTracker.SkipsOnReplay(ApSpeedUnlock.ItemName), "applied on replay");
        Check(!ItemReplayTracker.SkipsAfterGoal(ApSpeedUnlock.ItemName), "still arrives after goal");

        Console.WriteLine("ApSpeedUnlockTests passed");
        return 0;
    }
}
