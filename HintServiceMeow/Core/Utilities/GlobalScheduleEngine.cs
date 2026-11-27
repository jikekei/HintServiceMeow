namespace HintServiceMeow.Core.Utilities
{
    using System;
    using System.Diagnostics;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using HintServiceMeow.Core.Utilities.Tools;

    /// <summary>
    /// Unified single-timer binary min-heap scheduling engine shared across all TaskSchedulers
    /// and delayed hint actions (HideAfter / RemoveAfter). Supports version-checked scheduling
    /// to prevent ABA races and uses pooled work-stealing burst batches to dispatch simultaneous
    /// expirations with minimal ThreadPool queueing and zero steady-state allocations.
    /// </summary>
    internal sealed class GlobalScheduleEngine
    {
        private const int MaxTimerWaitMs = 60_000;
        private const int BurstPoolSize = 4;
        private const int MaxRetainedBurstArray = 4096;

        private static readonly double StopwatchTicksPerSecond = Stopwatch.Frequency;
        private static readonly double StopwatchTicksPerMillisecond = Stopwatch.Frequency / 1000.0;
        private static readonly double TimeSpanTicksPerStopwatchTick = (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency;
        private static readonly int MaxBurstWorkers = Math.Max(1, Environment.ProcessorCount);

        private readonly object heapLock = new();
        private readonly Timer timer;
        private readonly WaitCallback burstWorkerCallback;
        private readonly BurstBatch?[] burstPool = new BurstBatch?[BurstPoolSize];

        private IScheduledEntry[] heap = new IScheduledEntry[64];
        private int count;
        private long armedDueTimestamp = long.MaxValue;

        private GlobalScheduleEngine()
        {
            burstWorkerCallback = ExecuteBurstWorker;
            timer = new Timer(OnTimerCallback, null, Timeout.Infinite, Timeout.Infinite);
        }

        internal interface IScheduledEntry
        {
            int HeapIndex { get; set; }

            long DueTimestamp { get; set; }

            void ExecuteScheduled();
        }

        internal interface IVersionedScheduledEntry : IScheduledEntry
        {
            long CurrentScheduleSequence { get; }
        }

        public static GlobalScheduleEngine Instance { get; } = new();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long GetTimestamp() => Stopwatch.GetTimestamp();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long SecondsToStopwatchTicks(double seconds)
        {
            if (seconds <= 0d)
                return 0L;

            double ticks = seconds * StopwatchTicksPerSecond;
            if (ticks >= long.MaxValue * 0.5)
                return long.MaxValue / 2;

            return (long)ticks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static long TimeSpanToStopwatchTicks(TimeSpan span)
        {
            if (span <= TimeSpan.Zero)
                return 0L;

            double ticks = span.TotalSeconds * StopwatchTicksPerSecond;
            if (ticks >= long.MaxValue * 0.5)
                return long.MaxValue / 2;

            return (long)ticks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TimeSpan StopwatchTicksToTimeSpan(long stopwatchTicks)
        {
            if (stopwatchTicks <= 0)
                return TimeSpan.Zero;

            return TimeSpan.FromTicks((long)(stopwatchTicks * TimeSpanTicksPerStopwatchTick));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TimeSpan SignedStopwatchTicksToTimeSpan(long stopwatchTicks)
        {
            if (stopwatchTicks == 0)
                return TimeSpan.Zero;

            return TimeSpan.FromTicks((long)(stopwatchTicks * TimeSpanTicksPerStopwatchTick));
        }

        public void ScheduleOrUpdate(IScheduledEntry entry, long dueTimestamp)
        {
            lock (heapLock)
            {
                ScheduleOrUpdateLocked(entry, dueTimestamp);
            }
        }

        public void ScheduleOrUpdateIfSequence(IVersionedScheduledEntry entry, long dueTimestamp, long expectedSequence)
        {
            lock (heapLock)
            {
                if (entry.CurrentScheduleSequence != expectedSequence)
                    return;

                ScheduleOrUpdateLocked(entry, dueTimestamp);
            }
        }

        public void Remove(IScheduledEntry entry)
        {
            lock (heapLock)
            {
                RemoveEntryLocked(entry);
            }
        }

        public void RemoveIfSequence(IVersionedScheduledEntry entry, long expectedSequence)
        {
            lock (heapLock)
            {
                if (entry.CurrentScheduleSequence != expectedSequence)
                    return;

                RemoveEntryLocked(entry);
            }
        }

        private void ScheduleOrUpdateLocked(IScheduledEntry entry, long dueTimestamp)
        {
            int idx = entry.HeapIndex;
            if (idx >= 0 && idx < count && ReferenceEquals(heap[idx], entry))
            {
                long oldDue = entry.DueTimestamp;
                entry.DueTimestamp = dueTimestamp;
                if (dueTimestamp < oldDue)
                    SiftUp(idx);
                else if (dueTimestamp > oldDue)
                    SiftDown(idx);
            }
            else
            {
                if (count == heap.Length)
                    Array.Resize(ref heap, heap.Length << 1);

                entry.DueTimestamp = dueTimestamp;
                entry.HeapIndex = count;
                heap[count] = entry;
                count++;
                SiftUp(count - 1);
            }

            UpdateTimerIfEarlierLocked();
        }

        private void RemoveEntryLocked(IScheduledEntry entry)
        {
            int idx = entry.HeapIndex;
            if (idx < 0 || idx >= count || !ReferenceEquals(heap[idx], entry))
                return;

            RemoveAtLocked(idx);

            if (count == 0)
            {
                armedDueTimestamp = long.MaxValue;
                timer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        private BurstBatch RentBurstBatch()
        {
            for (int i = 0; i < BurstPoolSize; i++)
            {
                BurstBatch? candidate = Interlocked.Exchange(ref burstPool[i], null);
                if (candidate is not null)
                    return candidate;
            }

            return new BurstBatch();
        }

        private void ReturnBurstBatch(BurstBatch batch)
        {
            int c = batch.Count;
            if (c > 0)
                Array.Clear(batch.Items, 0, c);
            batch.Count = 0;

            if (batch.Items.Length > MaxRetainedBurstArray)
                return;

            for (int i = 0; i < BurstPoolSize; i++)
            {
                if (Interlocked.CompareExchange(ref burstPool[i], batch, null) is null)
                    return;
            }
        }

        private void ExecuteBurstWorker(object? state)
        {
            BurstBatch batch = (BurstBatch)state!;
            IScheduledEntry[] items = batch.Items;
            int total = batch.Count;

            while (true)
            {
                int idx = batch.ClaimNextIndex();
                if (idx >= total)
                    break;

                try
                {
                    items[idx].ExecuteScheduled();
                }
                catch (Exception ex)
                {
                    Logger.Instance.Error(ex);
                }
            }

            if (batch.CompleteWorker() == 0)
            {
                ReturnBurstBatch(batch);
            }
        }

        private void OnTimerCallback(object? state)
        {
            IScheduledEntry? firstDue = null;
            BurstBatch? batch = null;

            lock (heapLock)
            {
                armedDueTimestamp = long.MaxValue;
                long now = Stopwatch.GetTimestamp();

                // Small 0.25ms lookahead avoids extra wakeups for nearly simultaneous expirations
                long lookahead = now + (long)(0.25 * StopwatchTicksPerMillisecond);

                while (count > 0 && heap[0].DueTimestamp <= lookahead)
                {
                    IScheduledEntry popped = PopRootLocked();
                    if (firstDue is null)
                    {
                        firstDue = popped;
                    }
                    else
                    {
                        if (batch is null)
                        {
                            batch = RentBurstBatch();
                            batch.Reset(firstDue);
                        }

                        batch.Add(popped);
                    }
                }

                ArmNextTimerLocked(now);
            }

            if (firstDue is null)
                return;

            // Single entry fast path: execute directly with zero ThreadPool queueing or pooling overhead
            if (batch is null)
            {
                try
                {
                    firstDue.ExecuteScheduled();
                }
                catch (Exception ex)
                {
                    Logger.Instance.Error(ex);
                }

                return;
            }

            // Burst path: dispatch at most MaxBurstWorkers workers sharing an atomic work-stealing cursor
            int total = batch.Count;
            int workers = total < MaxBurstWorkers ? total : MaxBurstWorkers;
            batch.InitWorkers(workers);

            for (int w = 1; w < workers; w++)
            {
                ThreadPool.UnsafeQueueUserWorkItem(burstWorkerCallback, batch);
            }

            // Current timer thread joins as worker #0
            ExecuteBurstWorker(batch);
        }

        private void UpdateTimerIfEarlierLocked()
        {
            if (count == 0)
                return;

            long earliest = heap[0].DueTimestamp;
            if (earliest < armedDueTimestamp)
            {
                ArmNextTimerLocked(Stopwatch.GetTimestamp());
            }
        }

        private void ArmNextTimerLocked(long now)
        {
            if (count == 0)
            {
                armedDueTimestamp = long.MaxValue;
                timer.Change(Timeout.Infinite, Timeout.Infinite);
                return;
            }

            long earliest = heap[0].DueTimestamp;
            armedDueTimestamp = earliest;

            long deltaTicks = earliest - now;
            int delayMs;
            if (deltaTicks <= 0)
            {
                delayMs = 0;
            }
            else
            {
                double ms = deltaTicks / StopwatchTicksPerMillisecond;
                delayMs = ms >= MaxTimerWaitMs ? MaxTimerWaitMs : Math.Max(1, (int)Math.Ceiling(ms));
            }

            timer.Change(delayMs, Timeout.Infinite);
        }

        private IScheduledEntry PopRootLocked()
        {
            IScheduledEntry root = heap[0];
            RemoveAtLocked(0);
            return root;
        }

        private void RemoveAtLocked(int idx)
        {
            IScheduledEntry removed = heap[idx];
            removed.HeapIndex = -1;

            int lastIdx = count - 1;
            count = lastIdx;

            if (idx == lastIdx)
            {
                heap[lastIdx] = null!;
                return;
            }

            IScheduledEntry moved = heap[lastIdx];
            heap[lastIdx] = null!;
            heap[idx] = moved;
            moved.HeapIndex = idx;

            if (moved.DueTimestamp < removed.DueTimestamp)
                SiftUp(idx);
            else
                SiftDown(idx);
        }

        private void SiftUp(int idx)
        {
            IScheduledEntry item = heap[idx];
            long due = item.DueTimestamp;

            while (idx > 0)
            {
                int parentIdx = (idx - 1) >> 1;
                IScheduledEntry parent = heap[parentIdx];
                if (due >= parent.DueTimestamp)
                    break;

                heap[idx] = parent;
                parent.HeapIndex = idx;
                idx = parentIdx;
            }

            heap[idx] = item;
            item.HeapIndex = idx;
        }

        private void SiftDown(int idx)
        {
            IScheduledEntry item = heap[idx];
            long due = item.DueTimestamp;
            int half = count >> 1;

            while (idx < half)
            {
                int childIdx = (idx << 1) + 1;
                IScheduledEntry child = heap[childIdx];
                int rightIdx = childIdx + 1;

                if (rightIdx < count && heap[rightIdx].DueTimestamp < child.DueTimestamp)
                {
                    childIdx = rightIdx;
                    child = heap[rightIdx];
                }

                if (due <= child.DueTimestamp)
                    break;

                heap[idx] = child;
                child.HeapIndex = idx;
                idx = childIdx;
            }

            heap[idx] = item;
            item.HeapIndex = idx;
        }

        private sealed class BurstBatch
        {
            private IScheduledEntry[] items = new IScheduledEntry[32];
            private int count;
            private int nextIndex;
            private int remainingWorkers;

            public IScheduledEntry[] Items => items;

            public int Count
            {
                get => count;
                set => count = value;
            }

            public void Reset(IScheduledEntry first)
            {
                items[0] = first;
                count = 1;
                nextIndex = 0;
                remainingWorkers = 0;
            }

            public void Add(IScheduledEntry entry)
            {
                if (count == items.Length)
                    Array.Resize(ref items, items.Length << 1);

                items[count++] = entry;
            }

            public void InitWorkers(int workers)
            {
                Volatile.Write(ref nextIndex, 0);
                Volatile.Write(ref remainingWorkers, workers);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int ClaimNextIndex() => Interlocked.Increment(ref nextIndex) - 1;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public int CompleteWorker() => Interlocked.Decrement(ref remainingWorkers);
        }
    }
}
