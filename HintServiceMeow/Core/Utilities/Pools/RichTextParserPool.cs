namespace HintServiceMeow.Core.Utilities.Pools
{
    using System.Collections.Concurrent;
    using System.Threading;
    using HintServiceMeow.Core.Interface;
    using HintServiceMeow.Core.Utilities.Parser;

    internal class RichTextParserPool : IPool<RichTextParser>
    {
        private const int MaxPoolSize = 256;

        private readonly ConcurrentQueue<RichTextParser> richTextParserQueue = new();
        private int approximateCount;

        public static RichTextParserPool Instance { get; } = new();

        public RichTextParser Rent()
        {
            if (richTextParserQueue.TryDequeue(out RichTextParser rtp))
            {
                Interlocked.Decrement(ref approximateCount);
                return rtp;
            }

            return new RichTextParser();
        }

        public void Return(RichTextParser parser)
        {
            parser.ClearStatus();

            if (Interlocked.Increment(ref approximateCount) <= MaxPoolSize)
            {
                richTextParserQueue.Enqueue(parser);
            }
            else
            {
                int actual = richTextParserQueue.Count;
                Volatile.Write(ref approximateCount, actual);
                if (actual < MaxPoolSize)
                {
                    Interlocked.Increment(ref approximateCount);
                    richTextParserQueue.Enqueue(parser);
                }
            }
        }
    }
}
