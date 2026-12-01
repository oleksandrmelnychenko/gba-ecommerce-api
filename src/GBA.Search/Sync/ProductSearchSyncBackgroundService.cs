using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using GBA.Search.Configuration;
using GBA.Search.Elasticsearch;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GBA.Search.Sync;

/// <summary>
/// Drives the Elasticsearch product index on a schedule: an incremental sync every
/// <see cref="SyncSettings.IncrementalIntervalSeconds"/> and a full rebuild once a day at
/// <see cref="SyncSettings.FullRebuildHour"/>. On first run (no watermark) the incremental
/// sync self-heals into a full rebuild. The sync service is resolved per-iteration from a
/// scope because this hosted service is a singleton while the sync service is transient.
/// </summary>
public sealed class ProductSearchSyncBackgroundService : BackgroundService {
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SyncSettings _settings;
    private readonly ElasticsearchTimeoutRetry _timeoutRetry;
    private readonly ILogger<ProductSearchSyncBackgroundService> _log;
    private readonly TimeProvider _timeProvider;

    private static readonly TimeSpan FullRebuildRetryDelay = TimeSpan.FromMinutes(10);
    private DateTime _fullRebuildRetryAfterUtc = DateTime.MinValue;

    public ProductSearchSyncBackgroundService(
        IServiceScopeFactory scopeFactory,
        IOptions<SyncSettings> settings,
        IOptions<ElasticsearchSettings> elasticsearchSettings,
        ILogger<ProductSearchSyncBackgroundService> logger,
        TimeProvider? timeProvider = null) {
        _scopeFactory = scopeFactory;
        _settings = settings.Value;
        _timeoutRetry = new ElasticsearchTimeoutRetry(elasticsearchSettings.Value, logger);
        _log = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal static bool IsFullRebuildDue(
        DateTime nowUtc,
        int rebuildHour,
        DateTime? lastFullRebuildStartUtc,
        DateTime retryAfterUtc) {
        if (nowUtc.Hour != rebuildHour || nowUtc < retryAfterUtc) return false;

        DateTime rebuildHourStartUtc = nowUtc.Date.AddHours(rebuildHour);
        return lastFullRebuildStartUtc is not { } last || last < rebuildHourStartUtc;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (!_settings.Enabled) {
            _log.LogInformation("Product search sync disabled (SearchSync:Enabled=false); background service idle");
            return;
        }

        // Give the host time to finish starting before the first (possibly heavy) sync.
        if (!await DelayAsync(TimeSpan.FromSeconds(10), stoppingToken)) return;

        await RemoveLegacyStateAsync(stoppingToken);

        TimeSpan interval = TimeSpan.FromSeconds(Math.Max(5, _settings.IncrementalIntervalSeconds));
        _log.LogInformation(
            "Product search sync started: incremental every {Interval}s, full rebuild at {Hour}:00 UTC",
            interval.TotalSeconds, _settings.FullRebuildHour);

        while (!stoppingToken.IsCancellationRequested) {
            try {
                await RunOnceAsync(stoppingToken);
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
                break;
            } catch (Exception ex) {
                // Never let a failed iteration kill the loop.
                _log.LogError(
                    ex,
                    "Product search sync iteration threw; retrying next interval");
            }

            if (!await DelayAsync(interval, stoppingToken)) break;
        }
    }

    internal async Task RemoveLegacyStateAsync(CancellationToken ct) {
        try {
            using IServiceScope scope = _scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ISearchSyncStateStore>().DeleteLegacyDocumentsAsync(ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception exception) {
            _log.LogWarning(exception, "Legacy search sync state documents could not be removed");
        }
    }

    internal async Task RunOnceAsync(CancellationToken ct) {
        DateTime now = _timeProvider.GetUtcNow().UtcDateTime;

        using IServiceScope scope = _scopeFactory.CreateScope();
        IServiceProvider provider = scope.ServiceProvider;

        // Surface staleness before running: a watermark older than the SLA means the index
        // is lagging behind live stock (the exact failure mode behind the catalog/cart divergence).
        ISearchSyncStateStore state = provider.GetRequiredService<ISearchSyncStateStore>();
        DateTime watermark = await _timeoutRetry.ExecuteAsync(
            "sync watermark read", state.GetWatermarkAsync, ct, IsTransientWatermarkReadFailure);
        if (watermark != DateTime.MinValue) {
            double lagSeconds = (now - watermark).TotalSeconds;
            if (lagSeconds > _settings.LagWarningSeconds) {
                _log.LogWarning(
                    "Search index stale: {LagSeconds:0}s since last successful sync (watermark {Watermark:o}, SLA {Sla}s)",
                    lagSeconds, watermark, _settings.LagWarningSeconds);
            }
        }

        bool fullRebuildDue = now.Hour == _settings.FullRebuildHour
                              && IsFullRebuildDue(
                                  now,
                                  _settings.FullRebuildHour,
                                  await ReadLastFullRebuildStartAsync(state, ct),
                                  _fullRebuildRetryAfterUtc);

        IElasticsearchSyncService sync = provider.GetRequiredService<IElasticsearchSyncService>();

        SyncResult result = fullRebuildDue
            ? await sync.FullRebuildAsync(ct)
            : await sync.IncrementalSyncAsync(ct);

        if (result.Success) return;

        if (fullRebuildDue) {
            _fullRebuildRetryAfterUtc = now.Add(FullRebuildRetryDelay);
        }

        _log.LogWarning("Product search {Kind} sync failed: {Error}",
            fullRebuildDue ? "full" : "incremental", result.Error);
    }

    private static async Task<DateTime?> ReadLastFullRebuildStartAsync(ISearchSyncStateStore state, CancellationToken ct) {
        string? recorded = await state.GetMarkerAsync(SearchSyncMarkers.LastFullRebuild, ct);
        return DateTime.TryParse(recorded, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime start)
            ? start.ToUniversalTime()
            : null;
    }

    private static bool IsTransientWatermarkReadFailure(Exception exception) {
        if (ElasticsearchTimeoutRetry.IsHttpTimeout(exception)) return true;
        Exception? cause = exception is TaskCanceledException ? exception.InnerException : exception;
        return cause is HttpRequestException {
            InnerException: SocketException {
                SocketErrorCode: SocketError.TryAgain or SocketError.WouldBlock or SocketError.ConnectionRefused
            }
        };
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct) {
        try {
            await Task.Delay(delay, ct);
            return true;
        } catch (OperationCanceledException) {
            return false;
        }
    }
}
