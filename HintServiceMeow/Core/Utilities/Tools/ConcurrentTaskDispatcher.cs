namespace HintServiceMeow.Core.Utilities.Tools
{
    using System;
    using System.Collections.Concurrent;
    using System.Threading;
    using System.Threading.Tasks;
    using HintServiceMeow.Core.Interface;

    /// <summary>
    /// Non-blocking, concurrency-bounded work dispatcher backed by the .NET ThreadPool.
    /// Stores <see cref="Action"/> and <see cref="Func{Task}"/> delegates directly to achieve
    /// zero wrapper allocations on hot synchronous and non-generic async dispatch paths while
    /// strictly bounding parallel CPU work under high concurrency.
    /// </summary>
    internal class ConcurrentTaskDispatcher : IConcurrentTaskDispatcher
    {
        private readonly ConcurrentQueue<object> workQueue = new();
        private readonly WaitCallback pumpCallback;
        private readonly int maxWorkers;

        private int activeWorkers;

        public ConcurrentTaskDispatcher(int workerCount)
        {
            maxWorkers = Math.Max(1, workerCount);
            pumpCallback = PumpWorker;
        }

        private interface IAsyncWorkItem
        {
            Task? Execute();
        }

        public static IConcurrentTaskDispatcher Instance { get; private set; } = new ConcurrentTaskDispatcher(Math.Max(1, Environment.ProcessorCount - 1));

        public static void EnqueueGlobalAction(Action action)
        {
            if (Instance is ConcurrentTaskDispatcher dispatcher)
            {
                dispatcher.EnqueueAction(action);
                return;
            }

            Instance.Enqueue(() =>
            {
                action();
                return Task.CompletedTask;
            });
        }

        public void Enqueue(Func<Task> task)
        {
            if (task == null)
                throw new ArgumentNullException(nameof(task));

            workQueue.Enqueue(task);
            EnsureWorkerRunning();
        }

        public Task<T> Enqueue<T>(Func<Task<T>> task)
        {
            if (task == null)
                throw new ArgumentNullException(nameof(task));

            AsyncFuncWorkItem<T> item = new(task);
            workQueue.Enqueue(item);
            EnsureWorkerRunning();
            return item.Completion.Task;
        }

        internal void EnqueueAction(Action action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));

            workQueue.Enqueue(action);
            EnsureWorkerRunning();
        }

        private void EnsureWorkerRunning()
        {
            while (true)
            {
                int current = Volatile.Read(ref activeWorkers);
                if (current >= maxWorkers)
                    return;

                if (Interlocked.CompareExchange(ref activeWorkers, current + 1, current) == current)
                {
                    ThreadPool.UnsafeQueueUserWorkItem(pumpCallback, null);
                    return;
                }
            }
        }

        private void PumpWorker(object? state)
        {
            while (true)
            {
                while (workQueue.TryDequeue(out object? item))
                {
                    if (item is Action syncAction)
                    {
                        try
                        {
                            syncAction();
                        }
                        catch (Exception ex)
                        {
                            Logger.Instance.Error(ex);
                        }

                        continue;
                    }

                    Task? pendingTask = null;
                    try
                    {
                        if (item is Func<Task> asyncAction)
                        {
                            Task t = asyncAction();
                            if (t is not null)
                            {
                                if (t.IsCompleted)
                                {
                                    if (t.IsFaulted && t.Exception is not null)
                                        Logger.Instance.Error(t.Exception.GetBaseException());
                                }
                                else
                                {
                                    pendingTask = t;
                                }
                            }
                        }
                        else if (item is IAsyncWorkItem genericItem)
                        {
                            pendingTask = genericItem.Execute();
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Instance.Error(ex);
                    }

                    if (pendingTask is not null && !pendingTask.IsCompleted)
                    {
                        // Yield this ThreadPool thread immediately and resume pumping when async work finishes
                        pendingTask.ContinueWith(
                            static (t, s) =>
                            {
                                if (t.IsFaulted && t.Exception is not null)
                                    Logger.Instance.Error(t.Exception.GetBaseException());

                                ((ConcurrentTaskDispatcher)s!).PumpWorker(null);
                            },
                            this,
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            System.Threading.Tasks.TaskScheduler.Default);
                        return;
                    }

                    if (pendingTask is not null && pendingTask.IsFaulted && pendingTask.Exception is not null)
                    {
                        Logger.Instance.Error(pendingTask.Exception.GetBaseException());
                    }
                }

                // No more visible work: release worker slot and double-check to prevent missed wakeup race
                Interlocked.Decrement(ref activeWorkers);

                while (!workQueue.IsEmpty)
                {
                    int current = Volatile.Read(ref activeWorkers);
                    if (current >= maxWorkers)
                        return;

                    if (Interlocked.CompareExchange(ref activeWorkers, current + 1, current) == current)
                    {
                        goto ContinuePumping;
                    }
                }

                return;

            ContinuePumping:
                continue;
            }
        }

        private sealed class AsyncFuncWorkItem<T>(Func<Task<T>> taskFactory) : IAsyncWorkItem
        {
            public TaskCompletionSource<T> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task? Execute()
            {
                Task<T> task;
                try
                {
                    task = taskFactory();
                }
                catch (Exception ex)
                {
                    Completion.TrySetException(ex);
                    return null;
                }

                if (task.IsCompleted)
                {
                    CompleteFromTask(task);
                    return null;
                }

                return task.ContinueWith(
                    static (t, s) => ((AsyncFuncWorkItem<T>)s!).CompleteFromTask(t),
                    this,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    System.Threading.Tasks.TaskScheduler.Default);
            }

            private void CompleteFromTask(Task<T> task)
            {
                if (task.IsCanceled)
                    Completion.TrySetCanceled();
                else if (task.IsFaulted)
                    Completion.TrySetException(task.Exception!.InnerExceptions);
                else
                    Completion.TrySetResult(task.Result);
            }
        }
    }
}
