namespace HintServiceMeow.Core.Utilities
{
    using System;
    using System.Diagnostics;
    using System.Threading;
    using System.Threading.Tasks;
    using HintServiceMeow.Core.Utilities.Tools;

    internal class PeriodicRunner : IDisposable
    {
        private readonly CancellationTokenSource cts = new();
        private readonly TimeSpan interval;
        private readonly long intervalStopwatchTicks;
        private readonly Func<Task> actionAsync;
        private readonly Task loopTask;

        private volatile bool paused;
        private int disposed;

        /// <summary>
        /// Initializes a new instance of the <see cref="PeriodicRunner"/> class.
        /// Create a runner that executes an action periodically.
        /// </summary>
        /// <param name="actionAsync">The action that runs periodically.</param>
        /// <param name="interval">The minimum interval between each action.</param>
        /// <param name="runImmediately">Whether to run immediately after this call.</param>
        private PeriodicRunner(Func<Task> actionAsync, TimeSpan interval, bool runImmediately = false)
        {
            this.actionAsync = actionAsync ?? throw new ArgumentNullException(nameof(actionAsync));
            this.interval = interval >= TimeSpan.Zero ? interval : throw new ArgumentOutOfRangeException(nameof(interval));
            this.intervalStopwatchTicks = GlobalScheduleEngine.TimeSpanToStopwatchTicks(this.interval);
            loopTask = RunLoopAsync(runImmediately, cts.Token);
        }

        /// <summary>
        /// Gets the current task that runs the periodic action.
        /// </summary>
        public Task CurrentTask => loopTask;

        public static PeriodicRunner Start(
            Func<Task> actionAsync,
            TimeSpan interval,
            bool runImmediately = false)
            => new(actionAsync, interval, runImmediately);

        public void Pause() => paused = true;

        public void Resume() => paused = false;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                cts.Dispose();
            }
        }

        private async Task RunLoopAsync(bool runImmediately, CancellationToken token)
        {
            try
            {
                if (runImmediately)
                    await InvokeActionSafeAsync(token).ConfigureAwait(false);

                long nextDue = Stopwatch.GetTimestamp() + intervalStopwatchTicks;

                while (!token.IsCancellationRequested)
                {
                    long remainingTicks = nextDue - Stopwatch.GetTimestamp();
                    if (remainingTicks > 0)
                    {
                        TimeSpan delay = GlobalScheduleEngine.StopwatchTicksToTimeSpan(remainingTicks);
                        if (delay > TimeSpan.Zero)
                            await Task.Delay(delay, token).ConfigureAwait(false);
                    }

                    if (!paused)
                    {
                        await InvokeActionSafeAsync(token).ConfigureAwait(false);
                        nextDue = Stopwatch.GetTimestamp() + intervalStopwatchTicks;
                    }
                    else
                    {
                        await Task.Delay(interval, token).ConfigureAwait(false);
                        nextDue = Stopwatch.GetTimestamp();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Action cancelled
            }
        }

        private async Task InvokeActionSafeAsync(CancellationToken token)
        {
            try
            {
                await actionAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Cancellation requested, do nothing
            }
            catch (Exception ex)
            {
                Logger.Instance.Error($"Error in periodic action: {ex.Message}");
            }
        }
    }
}
