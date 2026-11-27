namespace HintServiceMeow.Core.Utilities
{
    using System;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using HintServiceMeow.Core.Enum;
    using HintServiceMeow.Core.Utilities.Tools;

    internal class TaskScheduler : Interface.ITaskScheduler, Interface.IDestructible, GlobalScheduleEngine.IVersionedScheduledEntry
    {
        private static readonly Func<bool> EmptyTask = static () => true;

        private readonly object stateLock = new();
        private readonly long retryTicks;

        private Func<bool> task = EmptyTask;
        private long scheduledDueTimestamp = long.MaxValue;
        private long armedHeapDue = long.MaxValue;
        private long invokeGeneration;
        private long startGeneration;
        private long scheduleSequence;

        private TimeSpan interval = TimeSpan.Zero;
        private long intervalTicks;
        private long startTimestamp;
        private long elapsedTicks;

        private bool paused;
        private bool stopped;
        private bool destructed;
        private bool isExecuting;

        // Seqlock timing snapshot for zero-lock reads of Elapsed / IsReadyForNextAction / CheckTickState
        private int timingSeq;
        private bool timingFrozen;
        private long timingElapsed;
        private long timingStart;
        private long timingInterval;

        // Owned exclusively by GlobalScheduleEngine under its heap lock
        private int heapIndex = -1;
        private long heapDueTimestamp;

        public TaskScheduler(int tickRate = 30)
        {
            int effectiveRate = tickRate > 0 ? tickRate : 30;
            retryTicks = GlobalScheduleEngine.SecondsToStopwatchTicks(1.0 / effectiveRate);
            startTimestamp = GlobalScheduleEngine.GetTimestamp();
            timingStart = startTimestamp;
        }

        public bool InvokeUntilSuccess { get; set; }

        public bool IsPaused => Volatile.Read(ref paused);

        /// <summary>
        /// Gets the time elapsed since last action. Does not include the time when the scheduler is paused.
        /// Uses a lock-free seqlock snapshot to eliminate contention on high-frequency readers.
        /// </summary>
        public TimeSpan Elapsed => GlobalScheduleEngine.StopwatchTicksToTimeSpan(GetCurrentElapsedTicksLockFree(GlobalScheduleEngine.GetTimestamp(), out _));

        public TimeSpan MinInterval
        {
            get
            {
                lock (stateLock)
                {
                    return interval;
                }
            }

            set
            {
                long nextFireTimestamp = long.MaxValue;
                long expectedSeq = 0;
                bool shouldSchedule = false;

                lock (stateLock)
                {
                    interval = value <= TimeSpan.Zero ? TimeSpan.Zero : value;
                    intervalTicks = GlobalScheduleEngine.TimeSpanToStopwatchTicks(interval);
                    PublishTimingSnapshotLocked();

                    if (!paused && !stopped && !destructed && !isExecuting && scheduledDueTimestamp != long.MaxValue)
                    {
                        nextFireTimestamp = ComputeNextFireTimestampLocked(GlobalScheduleEngine.GetTimestamp());
                        if (nextFireTimestamp < armedHeapDue)
                        {
                            armedHeapDue = nextFireTimestamp;
                            expectedSeq = IncrementScheduleSequenceLocked();
                            shouldSchedule = true;
                        }
                    }
                }

                if (shouldSchedule)
                {
                    GlobalScheduleEngine.Instance.ScheduleOrUpdateIfSequence(this, nextFireTimestamp, expectedSeq);
                }
            }
        }

        public bool IsReadyForNextAction
        {
            get
            {
                long elapsed = GetCurrentElapsedTicksLockFree(GlobalScheduleEngine.GetTimestamp(), out long currentIntervalTicks);
                return elapsed >= currentIntervalTicks;
            }
        }

        int GlobalScheduleEngine.IScheduledEntry.HeapIndex
        {
            get => heapIndex;
            set => heapIndex = value;
        }

        long GlobalScheduleEngine.IScheduledEntry.DueTimestamp
        {
            get => heapDueTimestamp;
            set => heapDueTimestamp = value;
        }

        long GlobalScheduleEngine.IVersionedScheduledEntry.CurrentScheduleSequence => Volatile.Read(ref scheduleSequence);

        private DateTime ScheduledActionTime
        {
            get
            {
                long dueTs;
                lock (stateLock)
                {
                    dueTs = scheduledDueTimestamp;
                }

                if (dueTs == long.MaxValue)
                    return DateTime.MaxValue;

                long deltaTicks = dueTs - GlobalScheduleEngine.GetTimestamp();
                return DateTime.Now.Add(GlobalScheduleEngine.SignedStopwatchTicksToTimeSpan(deltaTicks));
            }
        }

        void Interface.IDestructible.Destruct()
        {
            lock (stateLock)
            {
                if (destructed)
                    return;

                destructed = true;
                scheduledDueTimestamp = long.MaxValue;
                armedHeapDue = long.MaxValue;
                task = EmptyTask;
                startGeneration++;
                IncrementScheduleSequenceLocked();
            }

            GlobalScheduleEngine.Instance.Remove(this);
        }

        void GlobalScheduleEngine.IScheduledEntry.ExecuteScheduled()
        {
            Func<bool>? actionToRun = null;
            long generationSnapshot = 0;
            long startGenSnapshot = 0;
            long rescheduleTimestamp = long.MaxValue;
            long rescheduleSeq = 0;

            lock (stateLock)
            {
                // Entry was just popped from GlobalScheduleEngine heap
                armedHeapDue = long.MaxValue;

                if (destructed || paused || stopped || scheduledDueTimestamp == long.MaxValue || isExecuting)
                    return;

                long now = GlobalScheduleEngine.GetTimestamp();
                long earliestAllowed = ComputeNextFireTimestampLocked(now);
                if (now < earliestAllowed)
                {
                    armedHeapDue = earliestAllowed;
                    rescheduleTimestamp = earliestAllowed;
                    rescheduleSeq = IncrementScheduleSequenceLocked();
                }
                else
                {
                    isExecuting = true;
                    actionToRun = task;
                    generationSnapshot = invokeGeneration;
                    startGenSnapshot = startGeneration;
                }
            }

            if (rescheduleTimestamp != long.MaxValue)
            {
                GlobalScheduleEngine.Instance.ScheduleOrUpdateIfSequence(this, rescheduleTimestamp, rescheduleSeq);
                return;
            }

            if (actionToRun is null)
                return;

            bool succeeded = false;
            try
            {
                succeeded = actionToRun.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Instance.Error(ex);
                succeeded = false;
            }

            bool shouldReSchedule = false;
            long nextDue = long.MaxValue;
            long nextSeq = 0;

            lock (stateLock)
            {
                isExecuting = false;

                if (destructed || stopped)
                    return;

                long now = GlobalScheduleEngine.GetTimestamp();

                if (startGeneration != startGenSnapshot)
                {
                    if (!paused && scheduledDueTimestamp != long.MaxValue)
                    {
                        nextDue = ComputeNextFireTimestampLocked(now);
                        if (nextDue < armedHeapDue)
                        {
                            armedHeapDue = nextDue;
                            nextSeq = IncrementScheduleSequenceLocked();
                            shouldReSchedule = true;
                        }
                    }
                }
                else if (succeeded || !InvokeUntilSuccess)
                {
                    elapsedTicks = 0;
                    startTimestamp = now;
                    PublishTimingSnapshotLocked();

                    // Only clear scheduled time if no newer Invoke() arrived while the action ran
                    if (invokeGeneration == generationSnapshot)
                    {
                        scheduledDueTimestamp = long.MaxValue;
                    }
                    else if (!paused && scheduledDueTimestamp != long.MaxValue)
                    {
                        nextDue = ComputeNextFireTimestampLocked(now);
                        if (nextDue < armedHeapDue)
                        {
                            armedHeapDue = nextDue;
                            nextSeq = IncrementScheduleSequenceLocked();
                            shouldReSchedule = true;
                        }
                    }
                }
                else if (!paused && scheduledDueTimestamp != long.MaxValue)
                {
                    // Retry after one tick interval when InvokeUntilSuccess is true and task returned false
                    nextDue = now + retryTicks;
                    if (nextDue < armedHeapDue)
                    {
                        armedHeapDue = nextDue;
                        nextSeq = IncrementScheduleSequenceLocked();
                        shouldReSchedule = true;
                    }
                }
            }

            if (shouldReSchedule)
            {
                GlobalScheduleEngine.Instance.ScheduleOrUpdateIfSequence(this, nextDue, nextSeq);
            }
        }

        /// <summary>
        /// Start the scheduler with a specified interval and action.
        /// </summary>
        /// <param name="newInterval">Minimum interval between each action.</param>
        /// <param name="newAction">The action to invoke.</param>
        /// <exception cref="ArgumentNullException">newAction is null.</exception>
        public void Start(TimeSpan newInterval, Action newAction)
        {
            if (newAction is null)
                throw new ArgumentNullException(nameof(newAction), "Action cannot be null.");

            Start(newInterval, () =>
            {
                newAction();
                return true;
            });
        }

        /// <summary>
        /// Start the scheduler with a specified interval and action.
        /// </summary>
        /// <param name="newInterval">Minimum interval between each action.</param>
        /// <param name="newAction">The action to invoke.</param>
        /// <exception cref="ArgumentNullException">newAction is null.</exception>
        public void Start(TimeSpan newInterval, Func<bool> newAction)
        {
            if (newAction is null)
                throw new ArgumentNullException(nameof(newAction), "Action cannot be null.");

            bool wasInHeap;
            long removeSeq = 0;

            lock (stateLock)
            {
                interval = newInterval <= TimeSpan.Zero ? TimeSpan.Zero : newInterval;
                intervalTicks = GlobalScheduleEngine.TimeSpanToStopwatchTicks(interval);
                task = newAction;

                elapsedTicks = 0;
                startTimestamp = GlobalScheduleEngine.GetTimestamp();
                stopped = false;
                PublishTimingSnapshotLocked();

                scheduledDueTimestamp = long.MaxValue;
                invokeGeneration++;
                startGeneration++;

                wasInHeap = armedHeapDue != long.MaxValue;
                armedHeapDue = long.MaxValue;
                removeSeq = IncrementScheduleSequenceLocked();
            }

            if (wasInHeap)
            {
                GlobalScheduleEngine.Instance.RemoveIfSequence(this, removeSeq);
            }
        }

        /// <summary>
        /// Schedule an action to be invoked after a specified delay. The action will be invoked when the elapsed time reaches the interval limit and when scheduled action time is reached.
        /// </summary>
        /// <param name="delay">How long scheduler should wait before trying to invoke the action.</param>
        /// <param name="delayType">What to do if there's already a scheduled action.</param>
        public void Invoke(float delay = -1f, DelayType delayType = DelayType.Override)
        {
            bool shouldSchedule = false;
            long nextFireTimestamp = long.MaxValue;
            long expectedSeq = 0;

            lock (stateLock)
            {
                if (destructed || stopped)
                    return;

                long nowTs = GlobalScheduleEngine.GetTimestamp();
                long candidateTs = delay <= 0f
                    ? nowTs
                    : nowTs + GlobalScheduleEngine.SecondsToStopwatchTicks(delay);

                if (scheduledDueTimestamp == long.MaxValue)
                {
                    scheduledDueTimestamp = candidateTs;
                    invokeGeneration++;
                }
                else
                {
                    switch (delayType)
                    {
                        case DelayType.KeepFastest:
                            if (candidateTs < scheduledDueTimestamp)
                            {
                                scheduledDueTimestamp = candidateTs;
                                invokeGeneration++;
                            }

                            break;
                        case DelayType.KeepSlowest:
                            if (candidateTs > scheduledDueTimestamp)
                            {
                                scheduledDueTimestamp = candidateTs;
                                invokeGeneration++;
                            }

                            break;
                        case DelayType.Override:
                            scheduledDueTimestamp = candidateTs;
                            invokeGeneration++;
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(delayType), delayType, null);
                    }
                }

                // Lazy-reschedule optimization: only touch GlobalScheduleEngine heap when not yet armed
                // or when the new fire time is strictly earlier than what is already armed in the heap.
                if (!paused && !isExecuting)
                {
                    nextFireTimestamp = ComputeNextFireTimestampLocked(nowTs);
                    if (nextFireTimestamp < armedHeapDue)
                    {
                        armedHeapDue = nextFireTimestamp;
                        expectedSeq = IncrementScheduleSequenceLocked();
                        shouldSchedule = true;
                    }
                }
            }

            if (shouldSchedule)
            {
                GlobalScheduleEngine.Instance.ScheduleOrUpdateIfSequence(this, nextFireTimestamp, expectedSeq);
            }
        }

        /// <summary>
        /// Stop the scheduler and reset the action and interval.
        /// </summary>
        public void Stop()
        {
            bool wasInHeap;
            long removeSeq;

            lock (stateLock)
            {
                task = EmptyTask;
                interval = TimeSpan.Zero;
                intervalTicks = 0;
                scheduledDueTimestamp = long.MaxValue;
                invokeGeneration++;
                startGeneration++;

                elapsedTicks = 0;
                startTimestamp = GlobalScheduleEngine.GetTimestamp();
                stopped = true;
                PublishTimingSnapshotLocked();

                wasInHeap = armedHeapDue != long.MaxValue;
                armedHeapDue = long.MaxValue;
                removeSeq = IncrementScheduleSequenceLocked();
            }

            if (wasInHeap)
            {
                GlobalScheduleEngine.Instance.RemoveIfSequence(this, removeSeq);
            }
        }

        public void Pause()
        {
            bool wasInHeap = false;
            long removeSeq = 0;

            lock (stateLock)
            {
                if (paused)
                    return;

                long now = GlobalScheduleEngine.GetTimestamp();
                elapsedTicks = GetCurrentElapsedTicksLocked(now);
                startTimestamp = now;
                paused = true;
                PublishTimingSnapshotLocked();

                wasInHeap = armedHeapDue != long.MaxValue;
                if (wasInHeap)
                {
                    armedHeapDue = long.MaxValue;
                    removeSeq = IncrementScheduleSequenceLocked();
                }
            }

            if (wasInHeap)
            {
                GlobalScheduleEngine.Instance.RemoveIfSequence(this, removeSeq);
            }
        }

        public void Resume()
        {
            bool shouldSchedule = false;
            long nextFireTimestamp = long.MaxValue;
            long expectedSeq = 0;

            lock (stateLock)
            {
                if (!paused)
                    return;

                long now = GlobalScheduleEngine.GetTimestamp();
                paused = false;
                startTimestamp = now;
                PublishTimingSnapshotLocked();

                if (!destructed && !stopped && !isExecuting && scheduledDueTimestamp != long.MaxValue)
                {
                    nextFireTimestamp = ComputeNextFireTimestampLocked(now);
                    if (nextFireTimestamp < armedHeapDue)
                    {
                        armedHeapDue = nextFireTimestamp;
                        expectedSeq = IncrementScheduleSequenceLocked();
                        shouldSchedule = true;
                    }
                }
            }

            if (shouldSchedule)
            {
                GlobalScheduleEngine.Instance.ScheduleOrUpdateIfSequence(this, nextFireTimestamp, expectedSeq);
            }
        }

        /// <summary>
        /// Lock-free combined main-thread tick probe using a caller-supplied timestamp so hundreds
        /// of PlayerDisplays share a single Stopwatch read and acquire zero locks per frame.
        /// </summary>
        /// <param name="nowTimestamp">Current Stopwatch timestamp.</param>
        /// <param name="periodicThresholdTicks">Stopwatch ticks threshold for periodic refresh.</param>
        /// <param name="needsPeriodicRefresh">True if elapsed exceeds periodic threshold.</param>
        /// <param name="isReady">True if elapsed meets or exceeds MinInterval.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void CheckTickState(long nowTimestamp, long periodicThresholdTicks, out bool needsPeriodicRefresh, out bool isReady)
        {
            long elapsed = GetCurrentElapsedTicksLockFree(nowTimestamp, out long currentIntervalTicks);
            needsPeriodicRefresh = elapsed > periodicThresholdTicks;
            isReady = elapsed >= currentIntervalTicks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long IncrementScheduleSequenceLocked()
        {
            long next = scheduleSequence + 1;
            Volatile.Write(ref scheduleSequence, next);
            return next;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PublishTimingSnapshotLocked()
        {
            int seq = timingSeq;
            Volatile.Write(ref timingSeq, seq + 1);
            Interlocked.MemoryBarrier();

            timingFrozen = paused || stopped;
            timingElapsed = elapsedTicks;
            timingStart = startTimestamp;
            timingInterval = intervalTicks;

            Volatile.Write(ref timingSeq, seq + 2);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private long GetCurrentElapsedTicksLockFree(long now, out long outIntervalTicks)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                int seq1 = Volatile.Read(ref timingSeq);
                if ((seq1 & 1) != 0)
                {
                    Thread.SpinWait(1);
                    continue;
                }

                bool frozen = timingFrozen;
                long baseElapsed = timingElapsed;
                long start = timingStart;
                long intervalSnapshot = timingInterval;

                Interlocked.MemoryBarrier();
                int seq2 = Volatile.Read(ref timingSeq);
                if (seq1 == seq2)
                {
                    outIntervalTicks = intervalSnapshot;
                    if (frozen)
                        return baseElapsed;

                    long delta = now - start;
                    return delta > 0 ? baseElapsed + delta : baseElapsed;
                }
            }

            lock (stateLock)
            {
                outIntervalTicks = intervalTicks;
                return GetCurrentElapsedTicksLocked(now);
            }
        }

        private long GetCurrentElapsedTicksLocked(long now)
        {
            if (paused || stopped)
                return elapsedTicks;

            long delta = now - startTimestamp;
            return delta > 0 ? elapsedTicks + delta : elapsedTicks;
        }

        private long ComputeNextFireTimestampLocked(long now)
        {
            long curElapsed = GetCurrentElapsedTicksLocked(now);
            long remainingInterval = intervalTicks - curElapsed;
            long readyTimestamp = remainingInterval > 0 ? now + remainingInterval : now;
            return scheduledDueTimestamp > readyTimestamp ? scheduledDueTimestamp : readyTimestamp;
        }
    }
}
