using System;
using ArchipelagoIntegration;

// Standalone test executable; compile together with MineOutputTrackerCore.cs only.
public static class MineOutputTrackerTests
{
    private static int _failed;

    private static void Check(bool ok, string name)
    {
        if (!ok) { _failed++; Console.WriteLine("FAIL " + name); }
    }

    public static int Main()
    {
        var T = MineOutputTrackerCore.TemplateName;
        var R = MineOutputTrackerCore.RecipeId;
        Check(T == "Mine.Folktails" && R == "ScrapMetal", "constants");

        Check(MineOutputTrackerCore.IsMatch(T, R), "match");
        Check(!MineOutputTrackerCore.IsMatch("Mine.IronTeeth", R), "other faction mine");
        Check(!MineOutputTrackerCore.IsMatch(T, "Plank"), "other recipe");
        Check(!MineOutputTrackerCore.IsMatch("mine.folktails", R), "case sensitive");
        Check(!MineOutputTrackerCore.IsMatch(null, R) && !MineOutputTrackerCore.IsMatch(T, null), "null");

        Check(MineOutputTrackerCore.SessionValid(true, true, false), "session valid");
        Check(!MineOutputTrackerCore.SessionValid(false, true, false), "not connected");
        Check(!MineOutputTrackerCore.SessionValid(true, false, false), "projects off");
        Check(!MineOutputTrackerCore.SessionValid(true, true, true), "projects invalid");

        Check(MineOutputTrackerCore.AfterProduction(false, true, T, R), "production verifies");
        Check(!MineOutputTrackerCore.AfterProduction(false, false, T, R), "no session, no verify");
        Check(!MineOutputTrackerCore.AfterProduction(false, true, T, "Plank"), "wrong recipe no verify");
        Check(!MineOutputTrackerCore.AfterProduction(false, true, "Mine.IronTeeth", R), "wrong template no verify");
        Check(MineOutputTrackerCore.AfterProduction(true, false, null, null), "stays verified");

        Check(MineOutputTrackerCore.SavedStillApplies(true, "Slot", "seed", "Slot", "seed"), "saved applies");
        Check(!MineOutputTrackerCore.SavedStillApplies(false, "Slot", "seed", "Slot", "seed"), "not saved verified");
        Check(!MineOutputTrackerCore.SavedStillApplies(true, "Slot", "seed", "Other", "seed"), "other slot");
        Check(!MineOutputTrackerCore.SavedStillApplies(true, "Slot", "seed", "Slot", "seed2"), "other seed");
        Check(!MineOutputTrackerCore.SavedStillApplies(true, "", "", "", ""), "empty identity never applies");
        Check(!MineOutputTrackerCore.SavedStillApplies(true, "Slot", "s", "", ""), "unbound save");

        Console.WriteLine(_failed == 0 ? "OK" : _failed + " failed");
        return _failed == 0 ? 0 : 1;
    }
}
