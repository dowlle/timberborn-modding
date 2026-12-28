using System;
using System.Collections.Generic;
using System.Linq;
using ArchipelagoIntegration;

// Standalone test executable; compile together with ApSendTracker.cs.
public static class ApSendTrackerTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL: " + message);
    }

    public static int Main()
    {
        Batching();
        FailureBackoff();
        TimeoutNeverLocksOut();
        StaleSessionIsolation();
        GoalSend();
        ClearAndMismatch();
        Reconciler();
        Console.WriteLine("ApSendTrackerTests passed");
        return 0;
    }

    private static void Batching()
    {
        var t = new ApSendTracker(1000);
        t.BeginSession();
        for (long i = 0; i < 120; i++) t.EnqueueLocation(9500000 + i);
        t.EnqueueLocation(9500000); // duplicate
        Check(t.PendingLocationCount == 120, "duplicates are ignored");

        Check(t.TryBegin(0, out var first), "first batch starts");
        Check(first.Kind == ApSendKind.Locations && first.Locations.Length == ApSendTracker.MaxBatchSize, "batch is bounded");
        Check(!t.TryBegin(0, out _), "only one location batch is outstanding");
        Check(t.InFlightLocationCount == 50 && t.PendingLocationCount == 70, "counts while in flight");

        t.EnqueueLocation(first.Locations[0]);
        Check(t.PendingLocationCount == 70, "an id already in flight is not queued again");

        Check(t.Complete(first, true, 10), "completion applies");
        Check(t.TryBegin(10, out var second) && second.Locations.Length == 50, "next batch starts after success");
        Check(second.Locations.Intersect(first.Locations).Count() == 0, "batches do not overlap");
        Check(t.Complete(second, true, 20), "second completes");
        Check(t.TryBegin(20, out var third) && third.Locations.Length == 20, "remainder batch");
        Check(t.Complete(third, true, 30) && !t.HasOutstandingWork, "all work done");
    }

    private static void FailureBackoff()
    {
        var t = new ApSendTracker(1000);
        t.BeginSession();
        t.EnqueueLocation(1);
        Check(t.TryBegin(0, out var a), "starts");
        Check(t.Complete(a, false, 100), "failure applies");
        Check(t.PendingLocationCount == 1 && t.InFlightLocationCount == 0, "failed work returns to pending");
        Check(!t.TryBegin(100 + ApSendTracker.BaseBackoffMs - 1, out _), "backs off after a failure");
        Check(t.TryBegin(100 + ApSendTracker.BaseBackoffMs, out var b), "retries after the backoff");
        Check(t.Complete(b, false, 2000), "second failure");
        Check(!t.TryBegin(2000 + ApSendTracker.BaseBackoffMs, out _), "backoff doubles");
        Check(t.TryBegin(2000 + 2 * ApSendTracker.BaseBackoffMs, out var c), "retries after doubled backoff");

        // Backoff is capped.
        long now = 10000;
        for (int i = 0; i < 20; i++)
        {
            Check(t.Complete(c, false, now), "failure " + i);
            now += ApSendTracker.MaxBackoffMs;
            Check(t.TryBegin(now, out c), "backoff never exceeds the cap");
        }
        Check(t.Complete(c, true, now), "success");
        t.EnqueueLocation(2);
        Check(t.TryBegin(now, out _), "success resets the backoff");
    }

    private static void TimeoutNeverLocksOut()
    {
        var t = new ApSendTracker(1000);
        t.BeginSession();
        t.EnqueueLocation(7);
        Check(t.TryBegin(0, out var hung), "send starts");
        // The send task never completes.
        t.Expire(999);
        Check(t.InFlightLocationCount == 1, "not expired before the deadline");
        t.Expire(1000);
        Check(t.InFlightLocationCount == 0 && t.PendingLocationCount == 1, "expired work returns to pending");
        Check(!t.TryBegin(1000, out _), "expiry counts as a failure and backs off");
        Check(t.TryBegin(1000 + ApSendTracker.BaseBackoffMs, out var retry), "sends again after expiry");
        Check(retry.Locations.Single() == 7, "same location is retried");

        Check(!t.Complete(hung, true, 5000), "late completion of the expired attempt is ignored");
        Check(t.InFlightLocationCount == 1, "retry stays outstanding");
        Check(t.Complete(retry, true, 5000) && !t.HasOutstandingWork, "retry completes");

        // New work after many hung attempts still gets through.
        var u = new ApSendTracker(100);
        u.BeginSession();
        u.EnqueueLocation(1);
        long now = 0;
        for (int i = 0; i < 10; i++)
        {
            now += ApSendTracker.MaxBackoffMs + 200;
            u.Expire(now);
            Check(u.TryBegin(now, out _), "attempt " + i + " can start");
            now += 100;
            u.Expire(now);
        }
        Check(u.PendingLocationCount == 1, "work is never lost");
    }

    private static void StaleSessionIsolation()
    {
        var t = new ApSendTracker(1000);
        int g1 = t.BeginSession();
        t.EnqueueLocation(1);
        t.EnqueueLocation(2);
        Check(t.TryBegin(0, out var old), "send in session 1");
        Check(old.Generation == g1, "ticket carries the session generation");

        t.EndSession();
        Check(t.PendingLocationCount == 2 && t.InFlightLocationCount == 0, "unconfirmed work survives the session");
        Check(!t.Complete(old, true, 10), "completion from the dead session is ignored");
        Check(t.PendingLocationCount == 2, "ignored completion changes nothing");

        int g2 = t.BeginSession();
        Check(g2 != g1, "new session has a new generation");
        Check(t.TryBegin(10, out var fresh) && fresh.Locations.Length == 2, "work is sent again in the next session");
        Check(!t.Complete(old, true, 11), "old ticket is still ignored");
        Check(t.Complete(fresh, true, 12) && !t.HasOutstandingWork, "current ticket completes");

        // A new session also restarts the backoff.
        t.EnqueueLocation(3);
        Check(t.TryBegin(12, out var f2), "starts");
        t.Complete(f2, false, 13);
        t.BeginSession();
        Check(t.TryBegin(13, out _), "new session ignores the old backoff");
    }

    private static void GoalSend()
    {
        var t = new ApSendTracker(1000);
        t.BeginSession();
        t.EnqueueGoal();
        t.EnqueueLocation(5);
        Check(t.TryBegin(0, out var loc) && loc.Kind == ApSendKind.Locations, "locations go first");
        Check(t.TryBegin(0, out var goal) && goal.Kind == ApSendKind.Goal, "goal is a separate outstanding send");
        Check(!t.TryBegin(0, out _), "nothing else is due");
        Check(t.GoalInFlight && !t.GoalPending, "goal state in flight");
        Check(t.Complete(loc, true, 1) && t.Complete(goal, true, 1), "both complete");
        Check(!t.GoalPending && !t.GoalInFlight && !t.HasOutstandingWork, "goal done");

        t.EnqueueGoal();
        Check(t.TryBegin(1, out var g2), "goal starts");
        Check(t.Complete(g2, false, 2) && t.GoalPending, "failed goal is queued again");
        Check(t.TryBegin(2 + ApSendTracker.BaseBackoffMs, out var g3), "goal retried");
        t.Expire(2 + ApSendTracker.BaseBackoffMs + 1000);
        Check(t.GoalPending && !t.GoalInFlight, "hung goal send times out");
        Check(!t.Complete(g3, true, 99999), "late goal completion ignored");
        t.EndSession();
        Check(t.GoalPending, "goal survives a disconnect");
    }

    private static void ClearAndMismatch()
    {
        var t = new ApSendTracker(1000);
        t.BeginSession();
        t.EnqueueLocation(1);
        t.EnqueueLocation(2);
        t.RemoveConfirmed(new long[]{2});
        Check(t.PendingLocationCount==1, "server-confirmed checks are removed before retry");
        t.EnqueueGoal();
        Check(t.TryBegin(0, out var a), "starts");
        Check(!t.HasExpired(999) && t.HasExpired(1000), "retire the stalled socket at the deadline");
        t.ClearLocations();
        t.ClearGoal();
        Check(!t.HasOutstandingWork, "mismatch clears queued work");
        Check(!t.Complete(a, true, 1), "cleared ticket is ignored");

        t.EnqueueLocation(2);
        t.EnqueueGoal();
        t.Clear();
        Check(!t.HasOutstandingWork, "Clear drops everything");
    }

    private static void Reconciler()
    {
        Check(ApCheckReconciler.IdentityMatches(null, null, "A", "s1"), "unbound save matches any room");
        Check(ApCheckReconciler.IdentityMatches("A", "s1", "A", "s1"), "same slot and seed match");
        Check(!ApCheckReconciler.IdentityMatches("A", "s1", "B", "s1"), "other slot does not match");
        Check(!ApCheckReconciler.IdentityMatches("A", "s1", "A", "s2"), "other seed does not match");
        Check(ApCheckReconciler.IdentityMatches("A", null, "A", "s2"), "legacy save without seed matches by slot");

        Check(ApCheckReconciler.IsValidated("A", "s1", "A", "s1"), "validated needs bound slot and seed");
        Check(!ApCheckReconciler.IsValidated(null, null, "A", "s1"), "unbound is not validated");
        Check(!ApCheckReconciler.IsValidated("A", null, "A", "s1"), "legacy save without seed is not validated");
        Check(!ApCheckReconciler.IsValidated("A", "s1", "A", "s2"), "seed mismatch is not validated");
        Check(!ApCheckReconciler.IsValidated("A", "s1", null, null), "no live connection is not validated");

        var missing = ApCheckReconciler.MissingOnServer(
            new long[] { 3, 1, 2, 2, 99 },
            new long[] { 1, 2, 3, 4 },
            new HashSet<long> { 2 });
        Check(missing.SequenceEqual(new long[] { 1, 3 }), "missing = local, known to this slot, not on server, sorted");
        Check(ApCheckReconciler.MissingOnServer(new long[] { 1 }, new long[] { 1 }, new HashSet<long> { 1 }).Length == 0, "nothing missing");
        Check(ApCheckReconciler.MissingOnServer(null, null, null).Length == 0, "null inputs are empty");
    }
}
