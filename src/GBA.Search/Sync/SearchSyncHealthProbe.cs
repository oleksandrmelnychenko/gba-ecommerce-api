using System;
using System.Threading;
using System.Threading.Tasks;
using GBA.Search.Configuration;
using GBA.Search.Elasticsearch;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GBA.Search.Sync;

/// <summary>
/// Immutable readiness snapshot for the Elasticsearch product projection.
/// </summary>
public sealed record SearchSyncHealthSnapshot(
    bool Healthy,
    bool IndexExists,
    bool Ready,
    DateTime? LastSyncUtc,
    double? LagSeconds,
    bool Stale,
    string? Error,
    bool RetailConfigurationMissing = false,
    string? Warning = null);

/// <summary>
/// Evaluates both Elasticsearch availability and freshness of the last successful
/// product synchronization.
/// </summary>
public sealed class SearchSyncHealthProbe(
    IElasticsearchIndexService indexService,
    ISearchSyncStateStore syncStateStore,
    IOptions<SyncSettings> syncSettings,
    IOptions<ElasticsearchSettings> elasticsearchSettings,
    ILogger<SearchSyncHealthProbe> logger) {
    private static readonly TimeSpan MaxCoveredSyncDuration = TimeSpan.FromMinutes(30);
    private readonly ElasticsearchTimeoutRetry _retry = new(elasticsearchSettings.Value, logger);

    public const string RetailConfigurationMissingWarning =
        "Retail configuration is missing: search availability uses total sellable stock and regional quantities are 0.";

    internal static bool IsCoveredByRunningSync(
        DateTime watermarkUtc,
        DateTime? runningSinceUtc,
        DateTime nowUtc,
        int lagLimitSeconds) {
        if (!runningSinceUtc.HasValue) return false;

        TimeSpan runningFor = nowUtc - runningSinceUtc.Value;
        double watermarkAgeAtStart = (runningSinceUtc.Value - watermarkUtc).TotalSeconds;
        return runningFor >= TimeSpan.Zero
               && runningFor <= MaxCoveredSyncDuration
               && watermarkAgeAtStart <= lagLimitSeconds;
    }

    /// <summary>
    /// Reads the cluster state and persisted watermark without changing either one.
    /// </summary>
    /// <param name="ct">Caller cancellation.</param>
    /// <returns>A readiness snapshot suitable for API and host health checks.</returns>
    public async Task<SearchSyncHealthSnapshot> GetSnapshotAsync(
        CancellationToken ct = default) {
        try {
            if (!await indexService.IsHealthyAsync(ct)) {
                return Unavailable("Elasticsearch cluster is unavailable.");
            }

            bool indexExists = await indexService.IndexExistsAsync(ct);
            DateTime watermark = await _retry.ExecuteAsync(
                "readiness watermark read",
                syncStateStore.GetWatermarkAsync,
                ct,
                ElasticsearchTimeoutRetry.IsTransientConnectionFailure);
            bool hasWatermark = watermark != DateTime.MinValue;
            double? lagSeconds = hasWatermark
                ? Math.Max(
                    0,
                    Math.Round((DateTime.UtcNow - watermark).TotalSeconds))
                : null;
            int lagLimitSeconds = Math.Max(
                1,
                syncSettings.Value.LagWarningSeconds);
            bool stale = !hasWatermark ||
                         lagSeconds > lagLimitSeconds
                         && !IsCoveredByRunningSync(watermark, SearchSyncActivity.RunningSinceUtc, DateTime.UtcNow, lagLimitSeconds);
            bool ready = indexExists && !stale;

            string? error = ready
                ? null
                : !indexExists
                    ? "Elasticsearch product index is unavailable."
                    : !hasWatermark
                        ? "Elasticsearch product sync has no successful watermark."
                        : $"Elasticsearch product sync is stale by " +
                          $"{lagSeconds:0} seconds.";

            bool retailConfigurationMissing = string.Equals(
                await syncStateStore.GetMarkerAsync(SearchSyncMarkers.RetailConfiguration, ct),
                ProductSyncRepository.MissingRetailConfigurationSignature,
                StringComparison.Ordinal);

            return new SearchSyncHealthSnapshot(
                true,
                indexExists,
                ready,
                hasWatermark ? watermark : null,
                lagSeconds,
                stale,
                error,
                retailConfigurationMissing,
                retailConfigurationMissing ? RetailConfigurationMissingWarning : null);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception exception) {
            logger.LogError(
                exception,
                "Elasticsearch product readiness probe failed");
            return Unavailable("Elasticsearch product index readiness check failed.");
        }
    }

    private static SearchSyncHealthSnapshot Unavailable(string error) =>
        new(Healthy: false, IndexExists: false, Ready: false, LastSyncUtc: null, LagSeconds: null, Stale: true, Error: error);
}
