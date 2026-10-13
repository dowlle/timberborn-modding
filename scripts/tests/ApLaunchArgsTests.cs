using System;
using ArchipelagoIntegration;

// Standalone test executable; compile together with ApLaunchArgs.cs.
public static class ApLaunchArgsTests
{
    private static void Check(bool ok, string what)
    {
        if (!ok) throw new Exception("FAIL: " + what);
    }

    public static int Main()
    {
        // No flags: null, so the panel keeps its normal prefill.
        Check(ApLaunchArgs.Parse(null) == null, "null args");
        Check(ApLaunchArgs.Parse(new string[0]) == null, "empty args");
        Check(ApLaunchArgs.Parse(new[] { "Timberborn.exe", "-screen-fullscreen", "0" }) == null, "unrelated args");
        Check(ApLaunchArgs.Parse(new[] { "--ap-unknown", "x" }) == null, "unknown ap flag");

        // All four flags, separate values.
        var a = ApLaunchArgs.Parse(new[] { "Timberborn.exe", "--ap-host", "archipelago.gg", "--ap-port", "38281",
                                           "--ap-slot", "Appie Beaver", "--ap-password", "s3 cret" });
        Check(a != null, "full args parsed");
        Check(a.Host == "archipelago.gg", "host");
        Check(a.Port == 38281, "port");
        Check(a.Slot == "Appie Beaver", "slot with space");
        Check(a.Password == "s3 cret", "password with space");

        // key=value form.
        var b = ApLaunchArgs.Parse(new[] { "--ap-host=localhost", "--ap-port=1234", "--ap-slot=P1" });
        Check(b != null && b.Host == "localhost" && b.Port == 1234 && b.Slot == "P1", "equals form");
        Check(b.Password == null, "password absent");

        // Password may itself contain '='.
        var c = ApLaunchArgs.Parse(new[] { "--ap-host", "h", "--ap-password=a=b" });
        Check(c.Password == "a=b", "password with equals");

        // Invalid port is ignored, other values survive.
        var d = ApLaunchArgs.Parse(new[] { "--ap-host", "h", "--ap-port", "abc", "--ap-slot", "s" });
        Check(d != null && d.Port == 0 && d.Host == "h" && d.Slot == "s", "invalid port");
        Check(ApLaunchArgs.Parse(new[] { "--ap-port", "70000" }) == null, "out of range port alone");

        // A flag missing its value at the end is skipped.
        var e = ApLaunchArgs.Parse(new[] { "--ap-host", "h", "--ap-slot" });
        Check(e != null && e.Host == "h" && e.Slot == null, "dangling flag");

        // Other game arguments around the ap flags do not interfere.
        var f = ApLaunchArgs.Parse(new[] { "Timberborn.exe", "-batchmode", "--ap-slot", "X", "-logFile", "a.log" });
        Check(f != null && f.Slot == "X" && f.Host == null, "mixed args");

        Console.WriteLine("ApLaunchArgsTests: PASS");
        return 0;
    }
}
