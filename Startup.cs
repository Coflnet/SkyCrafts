using System.Text.Json.Serialization;
using Coflnet.Sky.Crafts.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Prometheus;
using Coflnet.Core;
using Microsoft.AspNetCore.Http;
using Coflnet.Sky.Core.Services;

namespace Coflnet.Sky.Crafts
{
    public class Startup
    {
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {

            services.AddControllers().AddJsonOptions(json=>{
                json.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
            });
            services.AddSingleton<TopBuyOrderAverage>();
            services.AddSingleton<CalculatorService>();
            services.AddSingleton<CraftingRecipeService>();
            services.AddSingleton(provider => HypixelItemNameProvider.FromHypixel(provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()));
            services.AddSingleton(provider => new DiscoveredRecipeService(
                provider.GetRequiredService<PlayerState.Client.Api.IItemsApi>(),
                provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DiscoveredRecipeService>>(),
                provider.GetRequiredService<HypixelItemNameProvider>().GetAsync));
            services.AddSingleton<UpdaterService>();
            services.AddSingleton<CollectionService>();
            services.AddSingleton<KatUpgradeService>();
            services.AddSingleton<ForgeCraftService>();
            services.AddSingleton<RequirementService>();
            services.AddSingleton<HypixelItemService>();
            services.AddHttpClient();
            if (!string.IsNullOrWhiteSpace(Configuration["SNIPER_BASE_URL"]))
                services.AddSingleton<Sniper.Client.Api.ISniperApi>(_ => new Sniper.Client.Api.SniperApi(Configuration["SNIPER_BASE_URL"]));
            services.AddSingleton<Api.Client.Client.IAsynchronousClient>(_ => new Api.Client.Client.ApiClient(Configuration["API_BASE_URL"]));
            services.AddSingleton<Api.Client.Api.IPricesApi>(provider => new Api.Client.Api.PricesApi(Configuration["API_BASE_URL"]));
            services.AddSingleton<Api.Client.Api.IItemApi>(provider => new Api.Client.Api.ItemApi(Configuration["API_BASE_URL"]));
            services.AddSingleton<Items.Client.Api.IItemsApi>(provider => new Items.Client.Api.ItemsApi(Configuration["ITEMS_BASE_URL"]));
            services.AddSingleton<Bazaar.Client.Api.IBazaarApi>(provider => new Bazaar.Client.Api.BazaarApi(Configuration["BAZAAR_BASE_URL"]));
            services.AddSingleton<Bazaar.Client.Api.IOrderBookApi>(provider => new Bazaar.Client.Api.OrderBookApi(Configuration["BAZAAR_BASE_URL"]));
            services.AddSingleton<PlayerState.Client.Api.IItemsApi>(provider => new PlayerState.Client.Api.ItemsApi(Configuration["PLAYERSTATE_BASE_URL"]));
            // sky-bazaar-flipper's /copper endpoint provides the cheapest live copper acquisition cost used
            // to price SKYBLOCK_COPPER ingredients; optional (CalculatorService falls back gracefully if
            // BAZAARFLIPPER_BASE_URL is not configured or the service is unreachable).
            services.AddSingleton<Bazaar.Flipper.Client.Api.IBazaarFlipperApi>(provider => new Bazaar.Flipper.Client.Api.BazaarFlipperApi(Configuration["BAZAARFLIPPER_BASE_URL"]));
            services.AddSingleton<IReforgeService,ReforgeService>();
            services.AddSingleton<PriceDropService>();
            services.AddSingleton<GeorgePetOfferService>();
            services.AddSingleton<GeorgeFlipService>();
            services.AddSingleton<NpcSellService>();
            services.AddSingleton<NpcBuyService>();
            services.AddHostedService<UpdaterService>(provider => provider.GetService<UpdaterService>());
            services.AddHostedService<NpcSellRefresher>();
            services.AddHostedService<TopBuyOrderSampler>();

            services.AddCoflnetCore();
            if (!string.IsNullOrWhiteSpace(Configuration["OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"]))
                Coflnet.Sky.Core.JaegerSercieExtention.AddJaeger(services, Configuration, 0.001);
            services.AddResponseCaching();
            services.AddMemoryCache();
        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            app.UseSwagger();
            app.UseSwaggerUI(c =>
            {
                c.SwaggerEndpoint("/swagger/v1/swagger.json", "SkyCrafts v1");
                c.RoutePrefix = "api";
            });

            app.UseResponseCaching();

            app.UseRouting();

            app.UseCoflnetCore();

            app.UseAuthorization();

            app.UseEndpoints(endpoints =>
            {
                // Listener health only; /crafts/ready still gates completed business warmup.
                endpoints.MapGet("/health/ready", context =>
                {
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    return System.Threading.Tasks.Task.CompletedTask;
                });
                endpoints.MapMetrics();
                endpoints.MapControllers();
            });
        }
    }
}
