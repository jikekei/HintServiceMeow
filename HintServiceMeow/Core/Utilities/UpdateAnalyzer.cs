namespace HintServiceMeow.Core.Utilities
{
    using System;
    using System.Collections.Generic;
    using System.Threading;
    using HintServiceMeow.Core.Interface;
    using HintServiceMeow.Core.Utilities.Tools;

    /// <summary>
    /// Default implementation of UpdateAnalyser. Used to update hint's update.
    /// </summary>
    internal class UpdateAnalyzer : IUpdateAnalyser
    {
        private static readonly TimeSpan LeastInterval = TimeSpan.FromMilliseconds(50);
        private static readonly TimeSpan WindowInterval = TimeSpan.FromSeconds(30);

        private readonly object lockObj = new();

        private readonly Queue<DateTime> updateTimestamps = new(8);
        private DateTime lastUpdateTime = DateTime.MinValue; // Last time the update was called

        private long cachedTimeTicks = DateTime.MaxValue.Ticks;
        private int cacheValid;

        public void OnUpdate()
        {
            lock (lockObj)
            {
                DateTime now = DateTime.Now;

                // Check if the Interval is too short
                if (now - lastUpdateTime < LeastInterval)
                    return;

                // Add timestamp and remove outdated ones
                lastUpdateTime = now;
                updateTimestamps.Enqueue(now);
                while (updateTimestamps.Count > 0 && now - updateTimestamps.Peek() > WindowInterval)
                {
                    updateTimestamps.Dequeue();
                }

                Volatile.Write(ref cacheValid, 0);
                Volatile.Write(ref cachedTimeTicks, DateTime.MaxValue.Ticks);
            }
        }

        public DateTime EstimateNextUpdate()
        {
            // Lock-free fast path when cached prediction is still valid
            if (Volatile.Read(ref cacheValid) != 0 && updateTimestamps is not null)
            {
                return new DateTime(Volatile.Read(ref cachedTimeTicks));
            }

            lock (lockObj)
            {
                try
                {
                    int n = updateTimestamps!.Count;
                    if (n <= 1)
                    {
                        return DateTime.MaxValue;
                    }

                    if (Volatile.Read(ref cacheValid) != 0)
                    {
                        return new DateTime(Volatile.Read(ref cachedTimeTicks));
                    }

                    long baseT = updateTimestamps.Peek().Ticks;

                    // Closed-form sums for x = 0..n-1
                    double sumX = n * (n - 1) * 0.5;
                    double sumXX = (n - 1) * (double)n * ((2.0 * n) - 1.0) / 6.0;
                    double sumY = 0;
                    double sumXY = 0;
                    int i = 0;

                    foreach (DateTime dt in updateTimestamps)
                    {
                        double x = i++;
                        double y = dt.Ticks - baseT;
                        sumY += y;
                        sumXY += x * y;
                    }

                    double meanX = sumX / n;
                    double meanY = sumY / n;

                    double w1 = (sumXY - (n * meanX * meanY)) / (sumXX - (n * meanX * meanX));
                    double w0 = meanY - (w1 * meanX);

                    long estimatedTicks = (long)(baseT + (w1 * (n + 1)) + w0);
                    DateTime result = new(estimatedTicks);

                    Volatile.Write(ref cachedTimeTicks, estimatedTicks);
                    Volatile.Write(ref cacheValid, 1);
                    return result;
                }
                catch (Exception ex)
                {
                    Logger.Instance.Error(ex);
                    return DateTime.MaxValue;
                }
            }
        }
    }
}
