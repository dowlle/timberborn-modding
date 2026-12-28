using System;
using ArchipelagoIntegration;

// Standalone test executable; compile together with BoostApplicationTracker.cs.
public static class BoostApplicationTrackerTests
{
    private static int _failures;

    private static void Check(bool ok, string label)
    {
        if (ok) return;
        _failures++;
        Console.WriteLine("FAIL: " + label);
    }

    // Stand-in for a BonusManager: counts stacked bonus on one entity.
    private sealed class FakeManager { public float Speed = 1f; }

    private static bool Apply(BoostApplicationTracker tracker, FakeManager m, string boost, float delta)
    {
        if (!tracker.TryMark(m, boost)) return false;
        m.Speed += delta;
        return true;
    }

    public static int Main()
    {
        var tracker = new BoostApplicationTracker();
        var beaver = new FakeManager();

        Check(Apply(tracker, beaver, "Faster Working Speed", 0.25f), "first apply goes through");
        Check(!Apply(tracker, beaver, "Faster Working Speed", 0.25f), "second apply is skipped");
        Check(Math.Abs(beaver.Speed - 1.25f) < 1e-6f, "bonus not stacked: " + beaver.Speed);

        // Load order: creation event, PostLoad re-apply, reconnect replay, all hit the same beaver.
        for (int i = 0; i < 3; i++) Apply(tracker, beaver, "Faster Working Speed", 0.25f);
        Check(Math.Abs(beaver.Speed - 1.25f) < 1e-6f, "repeated passes stay at one stack");

        // A different boost on the same beaver still applies once.
        Check(Apply(tracker, beaver, "Faster Movement Speed", 0.25f), "other boost applies");
        Check(!Apply(tracker, beaver, "Faster Movement Speed", 0.25f), "other boost not repeated");
        Check(Math.Abs(beaver.Speed - 1.50f) < 1e-6f, "two distinct boosts stack: " + beaver.Speed);

        // A new beaver or adult replacement is a new object and gets the boost once.
        var replacement = new FakeManager();
        Check(Apply(tracker, replacement, "Faster Working Speed", 0.25f), "new beaver gets boost");
        Check(!Apply(tracker, replacement, "Faster Working Speed", 0.25f), "new beaver not double boosted");
        Check(Math.Abs(replacement.Speed - 1.25f) < 1e-6f, "new beaver value: " + replacement.Speed);
        Check(Math.Abs(beaver.Speed - 1.50f) < 1e-6f, "existing beaver unaffected by new one");

        // Two equal-looking managers are still distinct entities.
        var a = new FakeManager(); var b = new FakeManager();
        Check(Apply(tracker, a, "X", 1f) && Apply(tracker, b, "X", 1f), "identity, not equality");

        // Failed apply can be retried after Unmark.
        var flaky = new FakeManager();
        Check(tracker.TryMark(flaky, "Y"), "mark before failing apply");
        tracker.Unmark(flaky, "Y");
        Check(!tracker.IsApplied(flaky, "Y") && Apply(tracker, flaky, "Y", 0.5f), "retry after unmark");

        // Bad input.
        Check(!tracker.TryMark(null, "Y") && !tracker.TryMark(flaky, "") && !tracker.TryMark(flaky, null), "null/empty rejected");

        // Clear (new session) allows a fresh pass.
        tracker.Clear();
        Check(Apply(tracker, beaver, "Faster Working Speed", 0.25f), "apply after clear");

        if (_failures > 0) { Console.WriteLine(_failures + " failure(s)"); return 1; }
        Console.WriteLine("PASS: no stacking, distinct boosts, new beaver, identity, retry, bad input, clear");
        return 0;
    }
}
