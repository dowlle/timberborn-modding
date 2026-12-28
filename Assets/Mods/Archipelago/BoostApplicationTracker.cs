using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace ArchipelagoIntegration
{
    /// <summary>
    /// Remembers which boosts were already applied to which entity, by object
    /// identity, so a boost is never stacked twice on the same BonusManager.
    /// Stacking would otherwise happen when a character-created event on load,
    /// the PostLoad re-apply and an item replay on reconnect all reach the same
    /// beaver. Entries are weak: destroyed entities drop out on their own.
    /// </summary>
    internal sealed class BoostApplicationTracker
    {
        private ConditionalWeakTable<object, HashSet<string>> _applied = new ConditionalWeakTable<object, HashSet<string>>();

        /// <summary>True when the boost was not yet recorded for this target; records it.</summary>
        public bool TryMark(object target, string boostName)
        {
            if (target == null || string.IsNullOrEmpty(boostName)) return false;
            return _applied.GetOrCreateValue(target).Add(boostName);
        }

        /// <summary>Undo a mark when the apply itself failed, so a later pass can retry.</summary>
        public void Unmark(object target, string boostName)
        {
            if (target == null || string.IsNullOrEmpty(boostName)) return;
            if (_applied.TryGetValue(target, out var set)) set.Remove(boostName);
        }

        public bool IsApplied(object target, string boostName)
        {
            return target != null && _applied.TryGetValue(target, out var set) && set.Contains(boostName);
        }

        public void Clear()
        {
            _applied = new ConditionalWeakTable<object, HashSet<string>>();
        }
    }
}
