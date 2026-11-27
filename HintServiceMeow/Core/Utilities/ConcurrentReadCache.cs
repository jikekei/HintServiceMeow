namespace HintServiceMeow.Core.Utilities
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Threading;
    using HintServiceMeow.Core.Interface;

    /// <summary>
    /// High-concurrency bounded cache with a completely lock-free read fast path.
    /// Uses two-generation <see cref="ConcurrentDictionary{TKey, TValue}"/> rotation so hot reads
    /// incur zero locks, zero allocations, and zero shared cache-line mutations across CPU cores,
    /// while bounding total memory to at most 2 * generationCapacity entries.
    /// </summary>
    internal sealed class ConcurrentReadCache<TKey, TItem> : ICache<TKey, TItem>
        where TKey : notnull
    {
        private readonly IEqualityComparer<TKey>? comparer;
        private readonly object rotateLock = new();
        private readonly int generationCapacity;
        private readonly int initialCapacity;
        private readonly int concurrencyLevel;

        private ConcurrentDictionary<TKey, TItem> current;
        private ConcurrentDictionary<TKey, TItem>? previous;
        private int currentCount;

        public ConcurrentReadCache(int generationCapacity, IEqualityComparer<TKey>? comparer = null)
        {
            if (generationCapacity < 1)
                throw new ArgumentOutOfRangeException(nameof(generationCapacity), "Cache capacity must be greater than 0.");

            this.generationCapacity = generationCapacity;
            this.comparer = comparer;
            this.concurrencyLevel = Math.Min(Math.Max(4, Environment.ProcessorCount), 16);
            this.initialCapacity = Math.Min(generationCapacity, 512);
            this.current = CreateDictionary();
        }

        public void Add(TKey key, TItem data)
        {
            if (key is null)
                throw new ArgumentNullException(nameof(key));

            ConcurrentDictionary<TKey, TItem> cur = Volatile.Read(ref current);
            if (cur.TryAdd(key, data))
            {
                if (Interlocked.Increment(ref currentCount) >= generationCapacity)
                {
                    Rotate(cur);
                }
            }
            else
            {
                cur[key] = data;
            }
        }

#nullable disable
        public bool TryGet(TKey key, out TItem item)
        {
            ConcurrentDictionary<TKey, TItem> cur = Volatile.Read(ref current);
            if (cur.TryGetValue(key, out item))
                return true;

            ConcurrentDictionary<TKey, TItem> prev = Volatile.Read(ref previous);
            if (prev is not null && prev.TryGetValue(key, out item))
            {
                // Promote hot entry from previous generation into current generation
                if (cur.TryAdd(key, item) && Interlocked.Increment(ref currentCount) >= generationCapacity)
                {
                    Rotate(cur);
                }

                return true;
            }

            item = default;
            return false;
        }

        public bool TryRemove(TKey key, out TItem item)
        {
            ConcurrentDictionary<TKey, TItem> cur = Volatile.Read(ref current);
            bool removedCur = cur.TryRemove(key, out TItem curItem);

            ConcurrentDictionary<TKey, TItem> prev = Volatile.Read(ref previous);
            TItem prevItem = default;
            bool removedPrev = prev is not null && prev.TryRemove(key, out prevItem);

            if (removedCur)
            {
                item = curItem;
                return true;
            }

            if (removedPrev)
            {
                item = prevItem;
                return true;
            }

            item = default;
            return false;
        }
#nullable restore

        private ConcurrentDictionary<TKey, TItem> CreateDictionary()
        {
            return comparer is null
                ? new ConcurrentDictionary<TKey, TItem>(concurrencyLevel, initialCapacity)
                : new ConcurrentDictionary<TKey, TItem>(concurrencyLevel, initialCapacity, comparer);
        }

        private void Rotate(ConcurrentDictionary<TKey, TItem> observedCurrent)
        {
            lock (rotateLock)
            {
                if (!ReferenceEquals(current, observedCurrent) || Volatile.Read(ref currentCount) < generationCapacity)
                    return;

                ConcurrentDictionary<TKey, TItem> next = CreateDictionary();

                // Publish previous BEFORE switching current so concurrent readers never see a miss gap
                Volatile.Write(ref previous, observedCurrent);
                Volatile.Write(ref current, next);
                Volatile.Write(ref currentCount, 0);
            }
        }
    }
}
