using System;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Pure rules for MineOutputTracker, with no game or Unity dependencies so they
    /// can be tested standalone. A Mine output counts only when the Folktails Mine
    /// finished a ScrapMetal production while a valid projects session was connected.
    /// </summary>
    public static class MineOutputTrackerCore
    {
        public const string TemplateName = "Mine.Folktails";
        public const string RecipeId = "ScrapMetal";

        /// <summary>True for exactly the Folktails Mine template and the ScrapMetal recipe.</summary>
        public static bool IsMatch(string templateName, string recipeId) =>
            string.Equals(templateName, TemplateName, StringComparison.Ordinal) &&
            string.Equals(recipeId, RecipeId, StringComparison.Ordinal);

        /// <summary>A connected AP session with a valid, enabled colony projects plan.</summary>
        public static bool SessionValid(bool connected, bool projectsEnabled, bool projectsInvalid) =>
            connected && projectsEnabled && !projectsInvalid;

        /// <summary>Permanent once true. Only a matching finished production in a valid session sets it.</summary>
        public static bool AfterProduction(bool alreadyVerified, bool sessionValid, string templateName, string recipeId) =>
            alreadyVerified || (sessionValid && IsMatch(templateName, recipeId));

        /// <summary>
        /// A saved verification belongs to this colony only when it was recorded under
        /// the slot and seed this save is bound to. Empty identity never matches.
        /// </summary>
        public static bool SavedStillApplies(bool savedVerified, string savedSlot, string savedSeed,
                                             string currentSlot, string currentSeed) =>
            savedVerified &&
            !string.IsNullOrEmpty(savedSlot) && !string.IsNullOrEmpty(currentSlot) &&
            string.Equals(savedSlot, currentSlot, StringComparison.Ordinal) &&
            string.Equals(savedSeed ?? "", currentSeed ?? "", StringComparison.Ordinal);
    }
}
