using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Coflnet.Sky.Bazaar.Client.Model;

namespace Coflnet.Sky.Crafts.Services
{
    /// <summary>
    /// Rolling average of the top buy order (insta-sell price) per bazaar product over the last
    /// <see cref="Window"/>. The buy order channel is priced from this instead of one snapshot, so a
    /// momentary dip or spike of the top order does not decide a whole acquisition plan. Low prices are
    /// real market states (a wiped buy side does exist for a while), so every sample counts at its full
    /// value: nothing is filtered as an outlier, a dip only weighs in for the share of the window it lasted.
    /// </summary>
    public class TopBuyOrderAverage
    {
        /// <summary>How far back samples are averaged.</summary>
        public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);
        /// <summary>Samples closer together than this are skipped, so batch reads between two polls do not over-weight one moment.</summary>
        public static readonly TimeSpan MinSampleSpacing = TimeSpan.FromSeconds(10);

        private readonly ConcurrentDictionary<string, Queue<(DateTime at, double price)>> samples = new();

        /// <summary>Records the top buy order (<see cref="ItemPrice.SellPrice"/>) of every product with a positive price.</summary>
        public void Record(IEnumerable<ItemPrice> prices, DateTime at)
        {
            foreach (var price in prices ?? Enumerable.Empty<ItemPrice>())
            {
                if (price?.ProductId == null || !(price.SellPrice > 0))
                    continue;
                var queue = samples.GetOrAdd(price.ProductId, _ => new Queue<(DateTime, double)>());
                lock (queue)
                {
                    if (queue.Count > 0 && at - queue.Last().at < MinSampleSpacing)
                        continue;
                    queue.Enqueue((at, price.SellPrice));
                    Trim(queue, at);
                }
            }
        }

        /// <summary>
        /// Mean of the samples of the product taken within <see cref="Window"/> before <paramref name="now"/>,
        /// <paramref name="current"/> when there are none (service just started or the product had no buy orders).
        /// </summary>
        public double Average(string productId, double current, DateTime now)
        {
            if (productId == null || !samples.TryGetValue(productId, out var queue))
                return current;
            lock (queue)
            {
                Trim(queue, now);
                var inWindow = queue.Where(s => s.at <= now).Select(s => s.price).ToList();
                return inWindow.Count == 0 ? current : inWindow.Average();
            }
        }

        private static void Trim(Queue<(DateTime at, double price)> queue, DateTime now)
        {
            while (queue.Count > 0 && now - queue.Peek().at > Window)
                queue.Dequeue();
        }
    }
}
