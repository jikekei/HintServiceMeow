namespace HintServiceMeow.Core.Utilities.Pools
{
    using System;
    using System.Collections.Concurrent;
    using System.Threading;
    using HintServiceMeow.Core.Interface;
    using HintServiceMeow.Core.Models.Hints;

    internal class HintPool : IPool<Hint>
    {
        private const int MaxPoolSize = 512;

        private readonly ConcurrentBag<Hint> pool = new();
        private int approximateCount;

        public static HintPool Instance { get; } = new();

        /// <summary>
        /// Rent a uncleaned hint from the pool.
        /// </summary>
        /// <returns>Uncleaned hint.</returns>
        public Hint Rent()
        {
            if (pool.TryTake(out Hint hint))
            {
                Interlocked.Decrement(ref approximateCount);
                return hint;
            }

            return new Hint();
        }

        public void Return(Hint item)
        {
            if (item == null)
                throw new ArgumentNullException(nameof(item), "Cannot return null to the pool.");

            item.ResetFields();

            if (Interlocked.Increment(ref approximateCount) <= MaxPoolSize)
            {
                pool.Add(item);
            }
            else
            {
                Interlocked.Decrement(ref approximateCount);
            }
        }
    }
}
