using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ArchipelagoIntegration
{
    /// <summary>One project from slot_data shop_projects, after JSON extraction. No Unity or JSON types.</summary>
    public sealed class ProjectSpec
    {
        public string Id;
        public string Path;
        public int Chapter;
        public List<long> LocationIds = new();
        public List<string> Requires = new();
        public string GoodId;
        public int Threshold;
        public List<long> FallbackIds = new();
    }

    /// <summary>
    /// What slot_data said about colony projects. Built by the JSON reader in
    /// ArchipelagoSaveData; the fields hold only what could be read safely.
    /// </summary>
    public sealed class ProjectsSlotInput
    {
        /// <summary>False when the shop_progression key is absent (classic seed).</summary>
        public bool ShopProgressionPresent;
        /// <summary>Null when the value is not an integer.</summary>
        public long? ShopProgression;
        /// <summary>Null when absent or not an integer.</summary>
        public long? Version;
        /// <summary>Null when shop_projects is absent or not an array. A null entry is a malformed object.</summary>
        public List<ProjectSpec> Projects;
    }

    /// <summary>
    /// Colony Projects shop progression: an extra route to the tier 3 shop slots,
    /// earned by holding stock of a good while the listed buildings are unlocked.
    /// Pure logic with no game or JSON dependencies, so it can be tested standalone.
    /// Classic seeds never enable it, so classic access is untouched.
    /// </summary>
    public sealed class ColonyProjects
    {
        public const int SupportedVersion = 1;
        public const string BlueprintPrefix = "Blueprint: ";
        private const string SaveHeader = "CP1";
        private const double SampleIntervalSeconds = 1.0;

        private sealed class Project
        {
            public ProjectSpec Spec;
            public int Best;         // highest qualifying stock seen, capped at the threshold
            public bool Completed;   // permanent once true
        }

        private readonly List<Project> _projects = new();
        private string _boundSlot = "";
        private string _boundSeed = "";
        private double _nextSampleAt = double.NegativeInfinity;

        /// <summary>Increments on every change a panel needs to redraw for.</summary>
        public int Revision { get; private set; }

        /// <summary>A valid project plan is loaded and not flagged invalid.</summary>
        public bool Enabled => _projects.Count > 0 && !Invalid;

        /// <summary>Slot data asked for projects but was unsupported or malformed; purchases through projects stay off.</summary>
        public bool Invalid { get; private set; }

        public int ProjectCount => _projects.Count;

        // ------------------------------------------------------------------
        // Rules
        // ------------------------------------------------------------------

        /// <summary>
        /// True when this location is open through a project route: its project is
        /// complete, or it is the B1 fallback and every fallback location is checked.
        /// Classic access is the caller's job; this is the extra route only.
        /// </summary>
        public bool Allows(long locationId, HashSet<string> receivedItems, HashSet<string> checkedLocations)
        {
            if (!Enabled) return false;
            var p = Find(locationId);
            if (p == null) return false;
            return RouteOpen(p, receivedItems) || FallbackOpen(p, checkedLocations);
        }

        /// <summary>Compact one-line progress for the project that owns this location, or "".</summary>
        public string Describe(long locationId, HashSet<string> receivedItems, HashSet<string> checkedLocations)
        {
            if (!Enabled) return "";
            var p = Find(locationId);
            return p == null ? "" : Line(p, receivedItems, checkedLocations, false);
        }

        /// <summary>Multi-line overview of both chapters of a path (A, B or C), or "".</summary>
        public string Preview(string path, HashSet<string> receivedItems, HashSet<string> checkedLocations)
        {
            if (!Enabled || string.IsNullOrEmpty(path)) return "";
            var rows = _projects
                .Where(p => string.Equals(p.Spec.Path, path.Trim(), StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p.Spec.Chapter)
                .Select(p => Line(p, receivedItems, checkedLocations, true))
                .ToList();
            return string.Join("\n", rows);
        }

        /// <summary>Plain building names from requires that have no received blueprint yet.</summary>
        public static List<string> Missing(ProjectSpec spec, HashSet<string> receivedItems)
        {
            return spec.Requires
                .Where(b => receivedItems == null || !receivedItems.Contains(BlueprintPrefix + b))
                .ToList();
        }

        private static bool UnlocksMet(Project p, HashSet<string> received) => Missing(p.Spec, received).Count == 0;

        // The route is open only for a completed project whose unlocks are all still held.
        private static bool RouteOpen(Project p, HashSet<string> received) => p.Completed && UnlocksMet(p, received);

        private static bool FallbackOpen(Project p, HashSet<string> checkedLocations)
        {
            if (p.Spec.FallbackIds.Count == 0 || checkedLocations == null) return false;
            return p.Spec.FallbackIds.All(id => checkedLocations.Contains(id.ToString()));
        }

        private static string Line(Project p, HashSet<string> received, HashSet<string> checkedLocations, bool full)
        {
            var s = p.Spec;
            var sb = new StringBuilder();
            sb.Append(s.Id).Append(": ").Append(s.GoodId).Append(' ')
              .Append(p.Completed ? s.Threshold : p.Best).Append('/').Append(s.Threshold);
            if (p.Completed) sb.Append(" done");
            var missing = Missing(s, received);
            if (missing.Count > 0) sb.Append(" | needs ").Append(string.Join(", ", missing));
            if (s.FallbackIds.Count > 0)
            {
                int have = checkedLocations == null ? 0 : s.FallbackIds.Count(id => checkedLocations.Contains(id.ToString()));
                if (full || FallbackOpen(p, checkedLocations))
                    sb.Append(" | fallback ").Append(have).Append('/').Append(s.FallbackIds.Count)
                      .Append(" T2 slots checked");
            }
            return sb.ToString();
        }

        private Project Find(long locationId) => _projects.FirstOrDefault(p => p.Spec.LocationIds.Contains(locationId));

        // ------------------------------------------------------------------
        // Sampling
        // ------------------------------------------------------------------

        /// <summary>
        /// Records qualifying stock, at most once per second of the given clock.
        /// A good only counts while every unlock of its project is received.
        /// Returns the ids of projects completed by this sample.
        /// </summary>
        public List<string> Sample(Func<string, int> stockOf, HashSet<string> receivedItems, double nowSeconds)
        {
            var completed = new List<string>();
            if (!Enabled || stockOf == null) return completed;
            if (nowSeconds < _nextSampleAt) return completed;
            _nextSampleAt = nowSeconds + SampleIntervalSeconds;

            bool changed = false;
            foreach (var p in _projects)
            {
                if (p.Completed || !UnlocksMet(p, receivedItems)) continue;
                int stock;
                try { stock = stockOf(p.Spec.GoodId); }
                catch (Exception) { continue; }   // good unknown to the game: skip, never throw into the tick
                if (stock <= p.Best) continue;
                p.Best = Math.Min(stock, p.Spec.Threshold);
                changed = true;
                if (stock >= p.Spec.Threshold)
                {
                    p.Completed = true;
                    completed.Add(p.Spec.Id);
                }
            }
            if (changed) Revision++;
            return completed;
        }

        // ------------------------------------------------------------------
        // Plan refresh from slot_data
        // ------------------------------------------------------------------

        /// <summary>
        /// Applies slot_data on a valid connect. Classic input disables projects and clears
        /// the plan. Unsupported or malformed input sets Invalid and keeps stored progress.
        /// A different slot or seed than the one the progress was recorded for resets it.
        /// Returns a reason string for the log, "" when projects are simply off.
        /// </summary>
        public string Refresh(ProjectsSlotInput input, string slot, string seed)
        {
            slot ??= "";
            seed ??= "";
            if (input == null) return "";

            if (!input.ShopProgressionPresent || input.ShopProgression == 0)
            {
                if (_projects.Count > 0 || Invalid) { _projects.Clear(); Invalid = false; Revision++; }
                _boundSlot = slot; _boundSeed = seed;
                return "";
            }

            string problem = Validate(input);
            if (problem != null)
            {
                if (!Invalid) { Invalid = true; Revision++; }
                return "colony projects disabled: " + problem;
            }

            if (_boundSlot != slot || _boundSeed != seed)
            {
                _projects.Clear();
                _boundSlot = slot; _boundSeed = seed;
            }

            var old = _projects.ToDictionary(p => p.Spec.Id);
            _projects.Clear();
            foreach (var spec in input.Projects)
            {
                var p = new Project { Spec = spec };
                if (old.TryGetValue(spec.Id, out var prev) && SameRules(prev.Spec, spec))
                {
                    p.Best = Math.Min(prev.Best, spec.Threshold);
                    p.Completed = prev.Completed;
                }
                _projects.Add(p);
            }
            Invalid = false;
            Revision++;
            return "";
        }

        /// <summary>Null when the input is a usable version 1 plan, otherwise the reason it is not.</summary>
        public static string Validate(ProjectsSlotInput input)
        {
            if (input.ShopProgression != 1) return "unknown shop_progression";
            if (input.Version == null) return "shop_projects_version missing or not an integer";
            if (input.Version != SupportedVersion) return "unsupported shop_projects_version " + input.Version;
            var list = input.Projects;
            if (list == null) return "shop_projects missing or not an array";
            if (list.Count != 6) return "shop_projects must hold 6 projects";

            var ids = new HashSet<string>();
            var locations = new HashSet<long>();
            foreach (var s in list)
            {
                if (s == null) return "a project is not an object";
                if (string.IsNullOrEmpty(s.Id) || string.IsNullOrEmpty(s.Path)) return "project without id or path";
                if (s.Path != "A" && s.Path != "B" && s.Path != "C") return "bad path " + s.Path;
                if (s.Chapter != 1 && s.Chapter != 2) return "bad chapter in " + s.Id;
                if (s.Id != s.Path + s.Chapter) return "id " + s.Id + " does not match path and chapter";
                if (!ids.Add(s.Id)) return "duplicate project " + s.Id;
                if (string.IsNullOrWhiteSpace(s.GoodId)) return "no good_id in " + s.Id;
                if (s.Threshold <= 0) return "bad threshold in " + s.Id;
                if (s.LocationIds == null || s.LocationIds.Count == 0) return "no location_ids in " + s.Id;
                foreach (var id in s.LocationIds)
                    if (id <= 0 || !locations.Add(id)) return "bad or shared location id in " + s.Id;
                if (s.Requires == null || s.Requires.Count == 0) return "no requires in " + s.Id;
                foreach (var r in s.Requires)
                    if (string.IsNullOrWhiteSpace(r) || r.StartsWith("Blueprint:", StringComparison.Ordinal))
                        return "bad requires entry in " + s.Id;
                if (s.FallbackIds == null) return "bad fallback_ids in " + s.Id;
                if (s.FallbackIds.Count > 0 && s.Id != "B1") return "fallback_ids only belong to B1";
                if (s.FallbackIds.Any(id => id <= 0)) return "bad fallback id in " + s.Id;
            }
            foreach (var want in new[] { "A1", "A2", "B1", "B2", "C1", "C2" })
                if (!ids.Contains(want)) return "missing project " + want;
            return null;
        }

        private static bool SameRules(ProjectSpec a, ProjectSpec b) =>
            a.Path == b.Path && a.Chapter == b.Chapter && a.GoodId == b.GoodId && a.Threshold == b.Threshold
            && a.LocationIds.SequenceEqual(b.LocationIds) && a.Requires.SequenceEqual(b.Requires)
            && a.FallbackIds.SequenceEqual(b.FallbackIds);

        // ------------------------------------------------------------------
        // Save format
        // CP1\n slot \n seed \n then one project per line:
        // id|path|chapter|good|threshold|locs|requires|fallback|best|done
        // Text fields are percent-escaped; lists are comma separated.
        // ------------------------------------------------------------------

        public string Serialize()
        {
            if (_projects.Count == 0) return "";
            var sb = new StringBuilder();
            sb.Append(SaveHeader).Append('\n').Append(Esc(_boundSlot)).Append('\n').Append(Esc(_boundSeed));
            foreach (var p in _projects)
            {
                var s = p.Spec;
                sb.Append('\n').Append(string.Join("|", new[]
                {
                    Esc(s.Id), Esc(s.Path), s.Chapter.ToString(), Esc(s.GoodId), s.Threshold.ToString(),
                    string.Join(",", s.LocationIds), string.Join(",", s.Requires.Select(Esc)),
                    string.Join(",", s.FallbackIds), p.Best.ToString(), p.Completed ? "1" : "0",
                }));
            }
            return sb.ToString();
        }

        /// <summary>
        /// Restores saved progress. Anything unreadable, from another slot or seed, or not
        /// passing the plan checks is dropped, leaving projects off until the next connect.
        /// </summary>
        public void Load(string raw, string savedSlot, string savedSeed)
        {
            _projects.Clear();
            Invalid = false;
            _boundSlot = savedSlot ?? "";
            _boundSeed = savedSeed ?? "";
            if (string.IsNullOrEmpty(raw)) return;
            try
            {
                var lines = raw.Split('\n');
                if (lines.Length != 9 || lines[0] != SaveHeader) return;
                if (Unesc(lines[1]) != _boundSlot || Unesc(lines[2]) != _boundSeed) return;
                var loaded = new List<Project>();
                var specs = new List<ProjectSpec>();
                for (int i = 3; i < lines.Length; i++)
                {
                    var f = lines[i].Split('|');
                    if (f.Length != 10) return;
                    var spec = new ProjectSpec
                    {
                        Id = Unesc(f[0]), Path = Unesc(f[1]), Chapter = int.Parse(f[2]), GoodId = Unesc(f[3]),
                        Threshold = int.Parse(f[4]),
                        LocationIds = ParseLongs(f[5]),
                        Requires = f[6].Length == 0 ? new List<string>() : f[6].Split(',').Select(Unesc).ToList(),
                        FallbackIds = ParseLongs(f[7]),
                    };
                    int best = int.Parse(f[8]);
                    if (best < 0 || best > spec.Threshold || (f[9] != "0" && f[9] != "1")) return;
                    specs.Add(spec);
                    loaded.Add(new Project { Spec = spec, Best = best, Completed = f[9] == "1" });
                }
                var check = new ProjectsSlotInput
                {
                    ShopProgressionPresent = true, ShopProgression = 1, Version = SupportedVersion, Projects = specs,
                };
                if (Validate(check) != null) return;
                _projects.AddRange(loaded);
                Revision++;
            }
            catch (Exception)
            {
                _projects.Clear();
            }
        }

        private static List<long> ParseLongs(string s) =>
            s.Length == 0 ? new List<long>() : s.Split(',').Select(long.Parse).ToList();

        private static string Esc(string s) => Uri.EscapeDataString(s ?? "");
        private static string Unesc(string s) => Uri.UnescapeDataString(s);
    }
}
