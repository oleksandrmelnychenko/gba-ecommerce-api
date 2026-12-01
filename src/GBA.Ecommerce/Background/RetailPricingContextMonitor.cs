using System;
using System.Data.Common;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using GBA.Ecommerce.Hubs;
using GBA.Services.Services.Products;
using GBA.Services.Services.Products.Contracts;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GBA.Ecommerce.Background;

/// <summary>
/// Detects changes to the configured ShopClient agreement and invalidates every storefront
/// pricing layer before notifying connected browsers.
/// </summary>
public sealed class RetailPricingContextMonitor(
    IServiceScopeFactory scopeFactory,
    IPriceCacheService priceCacheService,
    IOutputCacheStore outputCacheStore,
    IHubContext<StorefrontHub> hubContext,
    ILogger<RetailPricingContextMonitor> logger,
    IConfiguration configuration) : BackgroundService {
    internal const string PollIntervalSetting = "RetailPricingContext:PollIntervalSeconds";
    internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(15);
    internal const int PersistentDatabaseFailureThreshold = 5;

    private readonly TimeSpan _pollInterval = ResolvePollInterval(configuration);

    internal static TimeSpan ResolvePollInterval(IConfiguration configuration) {
        return int.TryParse(configuration[PollIntervalSetting], NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds)
               && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : DefaultPollInterval;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        string? previousCacheKey = null;
        int consecutiveDatabaseFailures = 0;

        while (!stoppingToken.IsCancellationRequested) {
            try {
                using IServiceScope scope = scopeFactory.CreateScope();
                IProductService productService =
                    scope.ServiceProvider.GetRequiredService<IProductService>();
                ProductPricingContext context =
                    productService.GetPricingContext(Guid.Empty, false);
                consecutiveDatabaseFailures = 0;

                if (previousCacheKey != null
                    && !string.Equals(
                        previousCacheKey,
                        context.CacheKey,
                        StringComparison.Ordinal)) {
                    priceCacheService.InvalidateForClient(Guid.Empty);
                    await outputCacheStore.EvictByTagAsync("products", stoppingToken);
                    await hubContext.Clients.All.SendAsync(
                        "StorePricingContextChanged",
                        new {
                            context.CurrencyCode,
                            context.WithVat,
                            ChangedAtUtc = DateTime.UtcNow
                        },
                        stoppingToken);

                    logger.LogInformation(
                        "Store pricing context changed; storefront caches invalidated. Currency={CurrencyCode}, WithVat={WithVat}",
                        context.CurrencyCode,
                        context.WithVat);
                }

                previousCacheKey = context.CacheKey;
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                break;
            } catch (DbException exception) {
                consecutiveDatabaseFailures = Math.Min(
                    consecutiveDatabaseFailures + 1,
                    PersistentDatabaseFailureThreshold);
                LogDatabaseFailure(logger, exception, consecutiveDatabaseFailures);
            } catch (Exception exception) {
                logger.LogError(
                    exception,
                    "Failed to monitor the storefront pricing context.");
            }

            await Task.Delay(_pollInterval, stoppingToken);
        }
    }

    internal static void LogDatabaseFailure(
        ILogger logger,
        DbException exception,
        int consecutiveFailure) {
        LogLevel level = consecutiveFailure < PersistentDatabaseFailureThreshold
            ? LogLevel.Warning
            : LogLevel.Error;

        logger.Log(
            level,
            exception,
            "Failed to monitor the storefront pricing context due to a database error " +
            "({ConsecutiveFailure}/{ErrorThreshold}); retrying.",
            consecutiveFailure,
            PersistentDatabaseFailureThreshold);
    }
}
