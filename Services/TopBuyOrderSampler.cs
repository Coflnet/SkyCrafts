using System;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Bazaar.Client.Api;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Crafts.Services
{
    /// <summary>
    /// Feeds <see cref="TopBuyOrderAverage"/> between pricing passes: one all-products price call every
    /// <see cref="Interval"/> (the bazaar service caches that endpoint for 20 seconds), so the average spans the
    /// whole window instead of only the moments a pass happened to start.
    /// </summary>
    public class TopBuyOrderSampler : BackgroundService
    {
        public static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);
        private readonly IBazaarApi bazaarApi;
        private readonly TopBuyOrderAverage average;
        private readonly ILogger<TopBuyOrderSampler> logger;

        public TopBuyOrderSampler(IBazaarApi bazaarApi, TopBuyOrderAverage average, ILogger<TopBuyOrderSampler> logger)
        {
            this.bazaarApi = bazaarApi;
            this.average = average;
            this.logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    average.Record(await bazaarApi.GetAllPricesAsync(0, stoppingToken), DateTime.UtcNow);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    logger.LogWarning(e, "Sampling bazaar top buy orders failed");
                }
                await Task.Delay(Interval, stoppingToken);
            }
        }
    }
}
