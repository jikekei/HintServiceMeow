namespace HintServiceMeow.Core.Extension
{
    using System;
    using System.Runtime.CompilerServices;
    using HintServiceMeow.Core.Models.Hints;
    using HintServiceMeow.Core.Utilities;

    /// <summary>
    /// Provides extension methods for <see cref="PlayerDisplay"/> to schedule timed hint removal.
    /// </summary>
    public static class PlayerDisplayExtension
    {
        private static readonly ConditionalWeakTable<PlayerDisplay, ConditionalWeakTable<AbstractHint, RemoveTimerEntry>> RemoveTimers = new();

        /// <summary>
        /// Remove a hint after a delay. If a removal task is in progress, it will be reset.
        /// </summary>
        /// <param name="playerDisplay">The PlayerDisplay owning the hint.</param>
        /// <param name="hint">The hint to remove.</param>
        /// <param name="delay">How long until the hint is removed.</param>
        public static void RemoveAfter(this PlayerDisplay playerDisplay, AbstractHint hint, float delay)
        {
            if (playerDisplay is null)
                throw new ArgumentNullException(nameof(playerDisplay));
            if (hint is null)
                throw new ArgumentNullException(nameof(hint));
            if (playerDisplay.IsDestructed)
                return;

            ConditionalWeakTable<AbstractHint, RemoveTimerEntry> hintTable = RemoveTimers.GetOrCreateValue(playerDisplay);
            if (!hintTable.TryGetValue(hint, out RemoveTimerEntry? entry))
            {
                entry = new RemoveTimerEntry(playerDisplay, hint);
                try
                {
                    hintTable.Add(hint, entry);
                }
                catch (ArgumentException)
                {
                    // Another thread added an entry concurrently; reuse it
                    if (!hintTable.TryGetValue(hint, out entry))
                        return;
                }
            }

            long dueTimestamp = delay <= 0f
                ? GlobalScheduleEngine.GetTimestamp()
                : GlobalScheduleEngine.GetTimestamp() + GlobalScheduleEngine.SecondsToStopwatchTicks(delay);

            GlobalScheduleEngine.Instance.ScheduleOrUpdate(entry, dueTimestamp);
        }

        private sealed class RemoveTimerEntry(PlayerDisplay playerDisplay, AbstractHint hint) : GlobalScheduleEngine.IScheduledEntry
        {
            private readonly WeakReference<PlayerDisplay> displayRef = new(playerDisplay);
            private readonly WeakReference<AbstractHint> hintRef = new(hint);

            public int HeapIndex { get; set; } = -1;

            public long DueTimestamp { get; set; }

            public void ExecuteScheduled()
            {
                if (displayRef.TryGetTarget(out PlayerDisplay? pd)
                    && !pd.IsDestructed
                    && hintRef.TryGetTarget(out AbstractHint? target))
                {
                    pd.InternalRemoveHint(null, target);
                }
            }
        }
    }
}
