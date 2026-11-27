namespace HintServiceMeow.Core.Extension
{
    using System;
    using System.Runtime.CompilerServices;
    using HintServiceMeow.Core.Models.Hints;
    using HintServiceMeow.Core.Utilities;

    /// <summary>
    /// Provides extension methods for <see cref="AbstractHint"/> to schedule timed visibility changes.
    /// </summary>
    public static class HintExtension
    {
        private static readonly ConditionalWeakTable<AbstractHint, HideTimerEntry> HideTimers = new();

        /// <summary>
        /// Set Hint.Hide to true after a delay. If a hiding task is in progress, it will be reset.
        /// </summary>
        /// <param name="hint">The hint to hide.</param>
        /// <param name="delay">How much time in seconds to wait until hiding the hint.</param>
        public static void HideAfter(this AbstractHint hint, float delay)
        {
            if (hint is null)
                throw new ArgumentNullException(nameof(hint));

            HideTimerEntry entry = HideTimers.GetValue(hint, static h => new HideTimerEntry(h));
            long dueTimestamp = delay <= 0f
                ? GlobalScheduleEngine.GetTimestamp()
                : GlobalScheduleEngine.GetTimestamp() + GlobalScheduleEngine.SecondsToStopwatchTicks(delay);

            GlobalScheduleEngine.Instance.ScheduleOrUpdate(entry, dueTimestamp);
        }

        private sealed class HideTimerEntry(AbstractHint hint) : GlobalScheduleEngine.IScheduledEntry
        {
            private readonly WeakReference<AbstractHint> hintRef = new(hint);

            public int HeapIndex { get; set; } = -1;

            public long DueTimestamp { get; set; }

            public void ExecuteScheduled()
            {
                if (hintRef.TryGetTarget(out AbstractHint? target))
                {
                    target.Hide = true;
                }
            }
        }
    }
}
