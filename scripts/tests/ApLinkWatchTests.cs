using System;
using ArchipelagoIntegration;

// Standalone test executable; compile together with ApLinkWatch.cs.
public static class ApLinkWatchTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL: " + message);
    }

    public static int Main()
    {
        QuietButAlive();
        SilentWhileIdle();
        SilentAfterSend();
        SendWhileWaiting();
        FrozenGame();
        NewSession();
        Console.WriteLine("ApLinkWatchTests passed");
        return 0;
    }

    // Ticks every 100 ms and returns the first action that is not None, or None at the end.
    private static ApLinkAction Run(ApLinkWatch w, ref long now, long until)
    {
        while (now < until)
        {
            now += 100;
            var action = w.Tick(now);
            if (action != ApLinkAction.None) return action;
        }
        return ApLinkAction.None;
    }

    private static void QuietButAlive()
    {
        var w = new ApLinkWatch(1000, 2000);
        long now = 0;
        w.Begin(0);
        for (int i = 0; i < 50; i++)
        {
            long from = now;
            Check(Run(w, ref now, now + 5000) == ApLinkAction.Probe, "a quiet link is asked, not dropped");
            Check(now - from >= 900 && now - from <= 1100, "asked once per quiet period");
            w.Heard(now + 50);
        }
        w.Begin(now);
        for (int i = 0; i < 100; i++)
        {
            now += 100;
            w.Heard(now);
            Check(w.Tick(now) == ApLinkAction.None, "ordinary traffic needs no question");
        }
    }

    private static void SilentWhileIdle()
    {
        var w = new ApLinkWatch(1000, 2000);
        long now = 0;
        w.Begin(0);
        Check(Run(w, ref now, 5000) == ApLinkAction.Probe && now == 1000, "asks after the quiet period");
        Check(Run(w, ref now, 9000) == ApLinkAction.Lost && now == 3000, "lost after the answer time");
    }

    private static void SilentAfterSend()
    {
        var w = new ApLinkWatch(1000, 2000);
        long now = 0;
        w.Begin(0);
        w.Heard(200);
        now = 200;
        w.Sent();
        Check(Run(w, ref now, 5000) == ApLinkAction.Probe && now == 300, "asks right after a send");
        Check(Run(w, ref now, 9000) == ApLinkAction.Lost && now == 2300, "a silent send is noticed");
    }

    private static void SendWhileWaiting()
    {
        var w = new ApLinkWatch(1000, 2000);
        long now = 0;
        w.Begin(0);
        w.Sent();
        Check(Run(w, ref now, 5000) == ApLinkAction.Probe, "first question");
        w.Sent();
        Check(Run(w, ref now, now + 500) == ApLinkAction.None, "one question at a time");
        w.Heard(now);
        Check(Run(w, ref now, now + 200) == ApLinkAction.Probe, "the later send gets its own question");
    }

    private static void FrozenGame()
    {
        var w = new ApLinkWatch(1000, 2000);
        long now = 0;
        w.Begin(0);
        Check(Run(w, ref now, 5000) == ApLinkAction.Probe, "question before the freeze");
        now += 60000;
        Check(w.Tick(now) == ApLinkAction.None, "a frozen game does not drop the link at once");
        w.Heard(now + 20);
        Check(Run(w, ref now, now + 500) == ApLinkAction.None, "the late answer counts");

        w.Begin(now);
        Check(Run(w, ref now, now + 5000) == ApLinkAction.Probe, "question before the second freeze");
        now += 60000;
        Check(w.Tick(now) == ApLinkAction.None, "second freeze");
        Check(Run(w, ref now, now + 9000) == ApLinkAction.Lost, "still lost when no answer comes");
    }

    private static void NewSession()
    {
        var w = new ApLinkWatch(1000, 2000);
        long now = 0;
        w.Begin(0);
        w.Sent();
        Check(Run(w, ref now, 5000) == ApLinkAction.Probe, "old session question");
        now = 2050;
        w.Begin(now);
        Check(Run(w, ref now, now + 900) == ApLinkAction.None, "a new session starts clean");
    }
}
