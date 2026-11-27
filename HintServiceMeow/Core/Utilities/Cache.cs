namespace HintServiceMeow.Core.Utilities
{
    using System;
    using System.Collections.Generic;
    using System.Runtime.CompilerServices;
    using HintServiceMeow.Core.Interface;

    internal class Cache<TKey, TItem> : ICache<TKey, TItem>
    {
        private readonly object cacheLock = new();

        private readonly Dictionary<TKey, CacheItem> cache;
        private readonly CacheItem removeQueueHead;
        private readonly int maxSize;

        public Cache(int maxSize)
        {
            if (maxSize < 1)
                throw new ArgumentOutOfRangeException(nameof(maxSize), "Cache size must be greater than 0.");

            cache = new Dictionary<TKey, CacheItem>(Math.Min(maxSize, 256));

            removeQueueHead = new CacheItem(default!, default!);
            removeQueueHead.PrevItem = removeQueueHead;
            removeQueueHead.NextItem = removeQueueHead;

            this.maxSize = maxSize;
        }

        public void Add(TKey key, TItem data)
        {
            if (key is null)
                throw new ArgumentNullException(nameof(key));

            lock (cacheLock)
            {
                // Update in-place and promote to MRU without allocating a new node
                if (cache.TryGetValue(key, out CacheItem oldItem))
                {
                    oldItem.Data = data;
                    MoveToFront(oldItem);
                    return;
                }

                // Recycle the LRU node when at capacity to achieve zero steady-state allocations
                CacheItem item;
                if (cache.Count >= maxSize)
                {
                    item = removeQueueHead.PrevItem;
                    RemoveFromList(item);
                    cache.Remove(item.Key);
                    item.Key = key;
                    item.Data = data;
                }
                else
                {
                    item = new CacheItem(key, data);
                }

                cache.Add(key, item);
                InsertToList(item);
            }
        }

#nullable disable
        public bool TryGet(TKey key, out TItem item)
        {
            lock (cacheLock)
            {
                if (cache.TryGetValue(key, out CacheItem cachedItem))
                {
                    MoveToFront(cachedItem);
                    item = cachedItem.Data;
                    return true;
                }
            }

            item = default;
            return false;
        }

        public bool TryRemove(TKey key, out TItem item)
        {
            lock (cacheLock)
            {
                if (cache.TryGetValue(key, out CacheItem cachedItem))
                {
                    RemoveFromList(cachedItem);
                    cache.Remove(cachedItem.Key);
                    item = cachedItem.Data;
                    return true;
                }
            }

            item = default;
            return false;
        }
#nullable restore

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MoveToFront(CacheItem item)
        {
            if (ReferenceEquals(removeQueueHead.NextItem, item))
                return;

            RemoveFromList(item);
            InsertToList(item);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RemoveFromList(CacheItem? item)
        {
            if (item == null || ReferenceEquals(item, removeQueueHead))
                return;

            item.PrevItem.NextItem = item.NextItem;
            item.NextItem.PrevItem = item.PrevItem;
        }

        /// <summary>
        /// Insert an item to the first place of the remove queue.
        /// </summary>
        /// <param name="item">The item to be inserted.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void InsertToList(CacheItem item)
        {
            CacheItem first = removeQueueHead.NextItem;
            item.PrevItem = removeQueueHead;
            item.NextItem = first;
            first.PrevItem = item;
            removeQueueHead.NextItem = item;
        }

        private sealed class CacheItem(TKey key, TItem data)
        {
            public TKey Key { get; set; } = key;

            public TItem Data { get; set; } = data;

            public CacheItem PrevItem { get; set; } = null!;

            public CacheItem NextItem { get; set; } = null!;
        }
    }
}
