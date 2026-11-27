namespace HintServiceMeow.Core.Utilities.Pools
{
    using System.Collections.Concurrent;
    using System.Text;
    using System.Threading;
    using HintServiceMeow.Core.Interface;

    internal class StringBuilderPool : IPool<StringBuilder>
    {
        private const int DefaultCapacity = 2000;
        private const int MaxRetainedCapacity = 65536;
        private const int MaxPoolSize = 256;

        private readonly ConcurrentBag<StringBuilder> stringBuilderQueue = [];
        private int approximateCount;

        public static StringBuilderPool Instance { get; } = new();

        public StringBuilder Rent()
        {
            if (stringBuilderQueue.TryTake(out StringBuilder sb))
            {
                Interlocked.Decrement(ref approximateCount);
                return sb;
            }

            return new StringBuilder(DefaultCapacity);
        }

        public void Return(StringBuilder sb)
        {
            sb.Clear();

            if (sb.Capacity > MaxRetainedCapacity)
                return;

            if (Interlocked.Increment(ref approximateCount) <= MaxPoolSize)
            {
                stringBuilderQueue.Add(sb);
            }
            else
            {
                int actual = stringBuilderQueue.Count;
                Volatile.Write(ref approximateCount, actual);
                if (actual < MaxPoolSize)
                {
                    Interlocked.Increment(ref approximateCount);
                    stringBuilderQueue.Add(sb);
                }
            }
        }

        public string ToStringReturn(StringBuilder sb)
        {
            string str = sb.ToString();
            Return(sb);
            return str;
        }
    }
}
