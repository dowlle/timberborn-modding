using System;
using System.Collections.Generic;
using System.Linq;
using ArchipelagoIntegration;

// Standalone test executable; compile together with ColonyProjects.cs only.
public static class ColonyProjectsTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL: " + message);
    }

    private static ProjectSpec Spec(string id, string good, int threshold, long firstLoc, params string[] requires)
    {
        return new ProjectSpec
        {
            Id = id, Path = id.Substring(0, 1), Chapter = int.Parse(id.Substring(1)), GoodId = good,
            Threshold = threshold, LocationIds = Enumerable.Range(0, 5).Select(i => firstLoc + i).ToList(),
            Requires = requires.ToList(),
        };
    }

    private static ProjectsSlotInput Plan()
    {
        var b1 = Spec("B1", "Water", 80, 200, "Forester", "Gear Workshop", "Medium Tank", "Levee", "Floodgate");
        b1.FallbackIds = new List<long> { 11, 21, 31, 41 };
        return new ProjectsSlotInput
        {
            ShopProgressionPresent = true, ShopProgression = 1, Version = 1,
            Projects = new List<ProjectSpec>
            {
                Spec("A1", "TreatedPlank", 12, 100, "Forester", "Gear Workshop", "Tapper's Shack", "Wood Workshop"),
                Spec("A2", "TreatedPlank", 30, 110, "Forester", "Gear Workshop", "Tapper's Shack", "Wood Workshop"),
                b1,
                Spec("B2", "Water", 200, 210, "Forester", "Gear Workshop", "Medium Tank", "Levee", "Floodgate"),
                Spec("C1", "ScrapMetal", 8, 300, "Forester", "Gear Workshop", "Scavenger Flag"),
                Spec("C2", "ScrapMetal", 24, 310, "Forester", "Gear Workshop", "Scavenger Flag"),
            },
        };
    }

    private static HashSet<string> Items(params string[] names) =>
        new HashSet<string>(names.Select(n => ColonyProjects.BlueprintPrefix + n));

    private static readonly HashSet<string> None = new HashSet<string>();
    private static readonly string[] AReq = { "Forester", "Gear Workshop", "Tapper's Shack", "Wood Workshop" };

    private static ColonyProjects Ready()
    {
        var cp = new ColonyProjects();
        Check(cp.Refresh(Plan(), "Slot", "seed1") == "", "valid plan refreshes cleanly");
        return cp;
    }

    private static Func<string, int> Stock(int amount) => _ => amount;

    public static int Main()
    {
        // Classic: no keys, or shop_progression 0, leaves projects off and valid.
        var cp = new ColonyProjects();
        cp.Refresh(new ProjectsSlotInput(), "Slot", "seed1");
        Check(!cp.Enabled && !cp.Invalid, "absent keys are classic");
        var zero = Plan(); zero.ShopProgression = 0;
        cp.Refresh(zero, "Slot", "seed1");
        Check(!cp.Enabled && !cp.Invalid, "shop_progression 0 is classic even with projects present");
        Check(!cp.Allows(100, None, None) && cp.Describe(100, None, None) == "" && cp.Preview("A", None, None) == "",
            "disabled projects allow and describe nothing");

        // Valid plan.
        cp = Ready();
        Check(cp.Enabled && !cp.Invalid && cp.ProjectCount == 6, "valid plan enabled");
        int rev = cp.Revision;
        Check(!cp.Allows(100, Items(AReq), None), "no stock yet, no route");

        // Stock without the unlocks is not recorded.
        cp.Sample(Stock(50), Items("Forester"), 0);
        Check(cp.Revision == rev, "missing unlocks record nothing");
        Check(!cp.Allows(100, Items(AReq), None), "stock before unlocks never counts later");

        // Throttle: a second sample inside the interval is ignored.
        cp = Ready();
        cp.Sample(Stock(5), Items(AReq), 10.0);
        var early = cp.Sample(Stock(99), Items(AReq), 10.5);
        Check(early.Count == 0 && !cp.Allows(100, Items(AReq), None), "throttled sample ignored");
        var done = cp.Sample(Stock(99), Items(AReq), 11.0);
        Check(done.SequenceEqual(new[] { "A1", "A2" }), "completes both A projects once interval passed");
        Check(cp.Allows(100, Items(AReq), None) && cp.Allows(104, Items(AReq), None), "all five A1 locations open");
        Check(!cp.Allows(105, Items(AReq), None), "location outside every project");
        Check(cp.Allows(110, Items(AReq), None), "A2 open too");
        Check(!cp.Allows(300, Items(AReq), None), "C untouched");
        Check(cp.Revision > rev, "revision bumps on progress");

        // Permanent: stock dropping later does not close the route; losing nothing is possible for items.
        int rev2 = cp.Revision;
        cp.Sample(Stock(0), Items(AReq), 20);
        Check(cp.Allows(100, Items(AReq), None) && cp.Revision == rev2, "progress is permanent");
        Check(!cp.Allows(100, Items("Forester"), None), "route also needs every unlock received");

        // Partial progress and display.
        cp = Ready();
        cp.Sample(Stock(5), Items(AReq), 0);
        Check(!cp.Allows(100, Items(AReq), None), "below threshold is closed");
        Check(cp.Describe(100, Items(AReq), None) == "A1: TreatedPlank 5/12", "describe shows best stock: " + cp.Describe(100, Items(AReq), None));
        Check(cp.Describe(100, Items("Forester"), None).Contains("needs Gear Workshop, Tapper's Shack, Wood Workshop"),
            "describe lists missing unlocks");
        cp.Sample(Stock(3), Items(AReq), 5);
        Check(cp.Describe(100, Items(AReq), None).Contains("5/12"), "best stock is kept when stock falls");
        cp.Sample(Stock(12), Items(AReq), 10);
        Check(cp.Describe(100, Items(AReq), None) == "A1: TreatedPlank 12/12 done", "done text");

        // Exactly at threshold completes; one below does not.
        cp = Ready();
        cp.Sample(Stock(11), Items(AReq), 0);
        Check(!cp.Allows(100, Items(AReq), None), "11 of 12 stays closed");
        cp.Sample(Stock(12), Items(AReq), 1);
        Check(cp.Allows(100, Items(AReq), None), "12 of 12 opens");

        // Stock lookup failure never throws and records nothing.
        cp = Ready();
        cp.Sample(_ => throw new InvalidOperationException("unknown good"), Items(AReq), 0);
        Check(!cp.Allows(100, Items(AReq), None), "throwing lookup is skipped");
        cp.Sample(null, Items(AReq), 5);

        // B1 fallback: every T2 id must be checked, only B1.
        cp = Ready();
        var checkedAll = new HashSet<string> { "11", "21", "31", "41" };
        Check(cp.Allows(200, None, checkedAll), "B1 fallback opens with nothing else");
        Check(cp.Allows(204, None, checkedAll), "fallback covers all B1 locations");
        Check(!cp.Allows(210, None, checkedAll), "B2 has no fallback");
        Check(!cp.Allows(100, None, checkedAll), "A1 has no fallback");
        Check(!cp.Allows(200, None, new HashSet<string> { "11", "21", "31" }), "three of four is not enough");
        Check(!cp.Allows(200, None, null), "null checked set is closed");
        Check(cp.Describe(200, None, checkedAll).Contains("fallback 4/4"), "describe shows open fallback");
        Check(!cp.Describe(200, None, None).Contains("fallback"), "compact describe hides closed fallback");
        var preview = cp.Preview("b", None, new HashSet<string> { "11" });
        Check(preview.Split('\n').Length == 2 && preview.Contains("B1:") && preview.Contains("B2:")
              && preview.Contains("fallback 1/4") && preview.Contains("needs Forester"), "preview lists chapters: " + preview);
        Check(cp.Preview("D", None, None) == "" && cp.Preview("", None, None) == "" && cp.Preview(null, None, None) == "",
            "no preview for path D or empty");

        // Revision moves when the plan changes.
        int before = cp.Revision;
        cp.Refresh(Plan(), "Slot", "seed1");
        Check(cp.Revision > before, "refresh bumps revision");

        // Invalid inputs.
        var cases = new Dictionary<string, Action<ProjectsSlotInput>>
        {
            { "unknown version", p => p.Version = 2 },
            { "version zero", p => p.Version = 0 },
            { "missing version", p => p.Version = null },
            { "progression 2", p => p.ShopProgression = 2 },
            { "progression not an integer", p => p.ShopProgression = null },
            { "projects missing", p => p.Projects = null },
            { "five projects", p => p.Projects.RemoveAt(5) },
            { "null project", p => p.Projects[2] = null },
            { "duplicate id", p => p.Projects[1] = Spec("A1", "TreatedPlank", 30, 110, "Forester") },
            { "wrong id for path", p => p.Projects[0].Id = "A2" },
            { "bad path", p => p.Projects[0].Path = "D" },
            { "bad chapter", p => p.Projects[0].Chapter = 3 },
            { "no good", p => p.Projects[0].GoodId = "" },
            { "zero threshold", p => p.Projects[0].Threshold = 0 },
            { "negative threshold", p => p.Projects[0].Threshold = -4 },
            { "no locations", p => p.Projects[0].LocationIds = new List<long>() },
            { "null locations", p => p.Projects[0].LocationIds = null },
            { "shared location", p => p.Projects[1].LocationIds[0] = 100 },
            { "zero location", p => p.Projects[0].LocationIds[0] = 0 },
            { "no requires", p => p.Projects[0].Requires = new List<string>() },
            { "blueprint prefix", p => p.Projects[0].Requires[0] = "Blueprint: Forester" },
            { "blank requires", p => p.Projects[0].Requires[0] = " " },
            { "fallback on A1", p => p.Projects[0].FallbackIds = new List<long> { 5 } },
            { "null fallback", p => p.Projects[2].FallbackIds = null },
            { "bad fallback id", p => p.Projects[2].FallbackIds[0] = -1 },
        };
        foreach (var kv in cases)
        {
            var input = Plan();
            kv.Value(input);
            var bad = new ColonyProjects();
            var why = bad.Refresh(input, "Slot", "seed1");
            Check(why.Length > 0 && bad.Invalid && !bad.Enabled, "invalid case rejected: " + kv.Key);
            Check(!bad.Allows(100, Items(AReq), new HashSet<string> { "11", "21", "31", "41" }), "invalid never allows: " + kv.Key);
        }

        // Invalid refresh keeps earlier progress but disables purchases; a good refresh restores it.
        cp = Ready();
        cp.Sample(Stock(99), Items(AReq), 0);
        var broken = Plan(); broken.Version = 9;
        Check(cp.Refresh(broken, "Slot", "seed1").Length > 0, "unknown version reported");
        Check(cp.Invalid && !cp.Enabled && !cp.Allows(100, Items(AReq), None), "invalid disables");
        cp.Refresh(Plan(), "Slot", "seed1");
        Check(!cp.Invalid && cp.Allows(100, Items(AReq), None), "valid refresh keeps permanent progress");

        // Changed rules reset that project only; other seed or slot resets everything.
        var changed = Plan(); changed.Projects[0].Threshold = 15;
        cp.Refresh(changed, "Slot", "seed1");
        Check(!cp.Allows(100, Items(AReq), None) && cp.Allows(110, Items(AReq), None), "changed threshold resets only that project");
        cp = Ready(); cp.Sample(Stock(99), Items(AReq), 0);
        cp.Refresh(Plan(), "Slot", "seed2");
        Check(!cp.Allows(100, Items(AReq), None), "new seed drops progress");
        cp = Ready(); cp.Sample(Stock(99), Items(AReq), 0);
        cp.Refresh(Plan(), "Other", "seed1");
        Check(!cp.Allows(100, Items(AReq), None), "new slot drops progress");

        // Classic after projects clears the plan.
        cp = Ready(); cp.Refresh(new ProjectsSlotInput(), "Slot", "seed1");
        Check(!cp.Enabled && cp.ProjectCount == 0 && cp.Serialize() == "", "back to classic clears");
        Check(cp.Refresh(null, "Slot", "seed1") == "", "null input is ignored");

        // Save round trip, bound to slot and seed.
        cp = Ready(); cp.Sample(Stock(7), Items(AReq), 0);
        cp.Sample(Stock(99), Items("Forester"), 5);
        var saved = cp.Serialize();
        var back = new ColonyProjects();
        back.Load(saved, "Slot", "seed1");
        Check(back.Enabled && back.Describe(100, Items(AReq), None) == "A1: TreatedPlank 7/12", "round trip keeps progress");
        Check(back.Serialize() == saved, "serialize is stable");
        back.Load(saved, "Slot", "seed2");
        Check(!back.Enabled, "other seed discards");
        back.Load(saved, "Other", "seed1");
        Check(!back.Enabled, "other slot discards");
        back.Load(saved, "", "");
        Check(!back.Enabled, "unbound save discards bound progress");

        // Slot names with separators survive.
        var odd = new ColonyProjects();
        odd.Refresh(Plan(), "a|b\nc;d", "s%e");
        var oddBack = new ColonyProjects();
        oddBack.Load(odd.Serialize(), "a|b\nc;d", "s%e");
        Check(oddBack.Enabled, "escaped binding round trips");

        // Corrupt and legacy save data is dropped safely.
        var junk = new[]
        {
            "", "garbage", "CP2\nSlot\nseed1", "CP1\nSlot\nseed1\nonly|two",
            saved.Replace("|12|", "|x|"),
            saved.Replace("|0\n", "|9\n"),
            saved.Substring(0, saved.Length / 2),
            saved.Replace("|A|", "|Z|"),
        };
        foreach (var j in junk)
        {
            var c = new ColonyProjects();
            c.Load(j, "Slot", "seed1");
            Check(!c.Enabled && c.Serialize() == "", "junk dropped: " + j.Replace("\n", "/"));
        }
        var best = saved.Split('\n');
        best[3] = best[3].Substring(0, best[3].LastIndexOf('|', best[3].LastIndexOf('|') - 1) + 1) + "99|0";
        var overBest = new ColonyProjects();
        overBest.Load(string.Join("\n", best), "Slot", "seed1");
        Check(!overBest.Enabled, "best above threshold dropped");

        Console.WriteLine("ColonyProjectsTests: all checks passed");
        return 0;
    }
}
