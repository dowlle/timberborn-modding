using System;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Connection details passed on the Timberborn command line by the Archipelago
    /// launcher: --ap-host, --ap-port and --ap-slot. Both
    /// "--ap-host value" and "--ap-host=value" are accepted. Unity-free so it can
    /// be tested standalone.
    ///
    /// There is deliberately no password argument: a password on the command line
    /// is readable by other programs. --ap-password is ignored if present, and the
    /// player types the password in the connect panel.
    ///
    /// The values only prefill the connect fields. They never connect on their own,
    /// so a save bound to another slot cannot be switched without the player
    /// pressing Connect.
    /// </summary>
    public sealed class ApLaunchArgs
    {
        public string Host { get; private set; }
        /// <summary>0 when no valid port was given.</summary>
        public int Port { get; private set; }
        public string Slot { get; private set; }

        private static bool _read;
        private static ApLaunchArgs _current;

        /// <summary>The process command line, parsed once.</summary>
        public static ApLaunchArgs Current
        {
            get
            {
                if (!_read)
                {
                    _read = true;
                    try { _current = Parse(Environment.GetCommandLineArgs()); }
                    catch (Exception) { _current = null; }
                }
                return _current;
            }
        }

        private static bool IsSafeValue(string value)
        {
            if (value == null || value.Length > 255) return false;
            foreach (var c in value)
                if (char.IsControl(c) || c == '"' || c == '\\') return false;
            return true;
        }

        private static bool IsSafeHost(string value)
        {
            if (string.IsNullOrEmpty(value) || value[0] == '-') return false;
            foreach (var c in value)
                if (!(char.IsLetterOrDigit(c) && c < 128) && c != '.' && c != '-' && c != '_' && c != ':') return false;
            return true;
        }

        /// <summary>Returns null when none of the --ap-* flags is present.</summary>
        public static ApLaunchArgs Parse(string[] args)
        {
            if (args == null) return null;

            var result = new ApLaunchArgs();
            bool found = false;

            for (int i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (string.IsNullOrEmpty(arg) || !arg.StartsWith("--ap-", StringComparison.Ordinal))
                    continue;

                string name = arg;
                string value = null;
                int eq = arg.IndexOf('=');
                if (eq >= 0)
                {
                    name = arg.Substring(0, eq);
                    value = arg.Substring(eq + 1);
                }

                if (name != "--ap-host" && name != "--ap-port" && name != "--ap-slot")
                    continue;

                if (value == null)
                {
                    if (i + 1 >= args.Length) continue;
                    // A following option is not a value: leave it for the next iteration.
                    if (args[i + 1] != null && args[i + 1].StartsWith("-", StringComparison.Ordinal)) continue;
                    value = args[++i];
                }

                if (!IsSafeValue(value)) continue;

                switch (name)
                {
                    case "--ap-host": if (IsSafeHost(value)) { result.Host = value; found = true; } break;
                    case "--ap-slot": if (!value.StartsWith("-", StringComparison.Ordinal)) { result.Slot = value; found = true; } break;
                    case "--ap-port":
                        if (int.TryParse(value, out var port) && port > 0 && port <= 65535)
                        {
                            result.Port = port;
                            found = true;
                        }
                        break;
                }
            }

            return found ? result : null;
        }
    }
}
