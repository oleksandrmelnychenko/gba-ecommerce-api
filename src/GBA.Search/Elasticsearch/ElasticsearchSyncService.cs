using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GBA.Common.Search;
using GBA.Search.Configuration;
using GBA.Search.Sync;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GBA.Search.Elasticsearch;

public interface IElasticsearchSyncService {
    Task<SyncResult> FullRebuildAsync(CancellationToken ct = default);
    Task<SyncResult> IncrementalSyncAsync(CancellationToken ct = default);

    /// <summary>Re-indexes a specific set of products immediately (targeted, near-real-time).</summary>
    Task<SyncResult> ReindexProductsAsync(IReadOnlyCollection<long> productIds, CancellationToken ct = default);
}

public sealed class ElasticsearchSyncService : IElasticsearchSyncService {
    private readonly HttpClient _http;
    private readonly ElasticsearchSettings _settings;
    private readonly SyncSettings _syncSettings;
    private readonly IProductSyncRepository _repository;
    private readonly IElasticsearchIndexService _indexService;
    private readonly ISearchSyncStateStore _state;
    private readonly ISearchCacheInvalidator _cacheInvalidator;
    private readonly ISearchPriceCacheInvalidator _priceCacheInvalidator;
    private readonly ILogger<ElasticsearchSyncService> _log;
    private readonly ElasticsearchTimeoutRetry _timeoutRetry;

    // Re-scan a small window before the last watermark so rows written during the previous
    // run are never missed (bulk upserts are idempotent, so overlap is harmless).
    private const int WatermarkOverlapSeconds = 120;

    // Process-wide single-flight: never let a rebuild and an incremental run overlap.
    private static readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly TimeSpan ForcedRebuildRetryDelay = TimeSpan.FromMinutes(30);
    private static long _forcedRebuildRetryAfterTicks;
    private static readonly LogThrottle MissingRetailConfigurationAlert = new(TimeSpan.FromMinutes(30));
    private static readonly TimeSpan MaxChangeFloorHoldBack = TimeSpan.FromHours(6);
    private static readonly TimeSpan LongTransactionAge = TimeSpan.FromMinutes(15);
    private static readonly LogThrottle LongTransactionWarning = new(LongTransactionAge);
    private static readonly LogThrottle TransactionProbeWarning = new(TimeSpan.FromHours(24));
    private static PriceWindow? _flushedPriceWindow;
    private static int _catalogInvalidationPending;
    private static readonly ConcurrentDictionary<long, byte> SkippedDocumentIds = new();
    private static readonly ConcurrentDictionary<long, byte> SkippedMissingDocumentIds = new();

    private sealed record PriceWindow(DateTime Since, string Fingerprint);

    private static readonly JsonSerializerOptions JsonOptions = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    internal static DateTime ComputeChangeFloor(DateTime runStartUtc, DateTime? oldestActiveWriteTransactionBeginUtc) {
        if (oldestActiveWriteTransactionBeginUtc is not { } oldest || oldest >= runStartUtc) return runStartUtc;

        DateTime earliest = runStartUtc - MaxChangeFloorHoldBack;
        return oldest < earliest ? earliest : oldest;
    }

    internal static IEnumerable<T[]> PartitionBulkItems<T>(
        IReadOnlyCollection<T> items,
        int batchSize) {
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        return items.Chunk(batchSize);
    }

    internal static void EnsureSuccessfulHttpResponse(
        HttpResponseMessage response,
        string operation,
        string responseBody) {
        if (response.IsSuccessStatusCode) return;

        string details = string.IsNullOrWhiteSpace(responseBody)
            ? response.ReasonPhrase ?? "empty response"
            : responseBody;
        throw new HttpRequestException(
            $"Elasticsearch {operation} failed with HTTP {(int)response.StatusCode} "
            + $"({response.StatusCode}): {details}",
            null,
            response.StatusCode);
    }

    internal static int ValidateBulkResponse(
        string responseBody,
        string actionName,
        int expectedCount,
        bool allowNotFound = false) {
        BulkOutcome outcome = ReadBulkResponse(responseBody, actionName, expectedCount, allowNotFound);
        if (outcome.Failures.Count > 0) {
            throw new InvalidOperationException(
                $"Elasticsearch bulk {actionName} failed for {outcome.Failures.Count}/{expectedCount} items. "
                + $"First error: {outcome.Failures[0].Error}");
        }

        return outcome.Changed;
    }

    internal static BulkOutcome ReadBulkResponse(
        string responseBody,
        string actionName,
        int expectedCount,
        bool allowNotFound = false) {
        using JsonDocument jsonDoc = JsonDocument.Parse(responseBody);
        JsonElement root = jsonDoc.RootElement;

        if (!root.TryGetProperty("errors", out JsonElement errorsElement)
            || errorsElement.ValueKind is not JsonValueKind.True and not JsonValueKind.False) {
            throw new InvalidOperationException(
                $"Elasticsearch bulk {actionName} returned an invalid response without an errors flag.");
        }

        if (!root.TryGetProperty("items", out JsonElement items)
            || items.ValueKind != JsonValueKind.Array) {
            if (!errorsElement.GetBoolean()) return new BulkOutcome(expectedCount, []);

            throw new InvalidOperationException(
                $"Elasticsearch bulk {actionName} reported errors without item details.");
        }

        int changed = 0;
        int position = -1;
        List<BulkItemFailure> failures = [];
        foreach (JsonElement item in items.EnumerateArray()) {
            position++;
            if (!item.TryGetProperty(actionName, out JsonElement result)) {
                failures.Add(new BulkItemFailure(position, "missing action result"));
                continue;
            }

            int status = result.TryGetProperty("status", out JsonElement statusElement)
                ? statusElement.GetInt32()
                : 0;
            if (status is >= 200 and < 300) {
                if (!IsNoop(result)) changed++;
                continue;
            }

            if (allowNotFound && status == 404) continue;

            failures.Add(new BulkItemFailure(
                position,
                result.TryGetProperty("error", out JsonElement error)
                    ? error.ToString()
                    : $"HTTP {status}"));
        }

        return new BulkOutcome(changed, failures);
    }

    internal sealed record BulkItemFailure(int Position, string Error);

    internal sealed record BulkOutcome(int Changed, IReadOnlyList<BulkItemFailure> Failures);

    private static bool IsNoop(JsonElement result) =>
        result.TryGetProperty("result", out JsonElement outcome)
        && outcome.ValueKind == JsonValueKind.String
        && outcome.ValueEquals("noop");

    public ElasticsearchSyncService(
        HttpClient httpClient,
        IOptions<ElasticsearchSettings> settings,
        IOptions<SyncSettings> syncSettings,
        IProductSyncRepository repository,
        IElasticsearchIndexService indexService,
        ISearchSyncStateStore state,
        ISearchCacheInvalidator cacheInvalidator,
        ISearchPriceCacheInvalidator priceCacheInvalidator,
        ILogger<ElasticsearchSyncService> logger) {
        _http = httpClient;
        _settings = settings.Value;
        _syncSettings = syncSettings.Value;
        _repository = repository;
        _indexService = indexService;
        _state = state;
        _cacheInvalidator = cacheInvalidator;
        _priceCacheInvalidator = priceCacheInvalidator;
        _log = logger;
        _timeoutRetry = new ElasticsearchTimeoutRetry(settings.Value, logger);
    }

    public Task<SyncResult> FullRebuildAsync(CancellationToken ct = default) =>
        ExecuteWithTimeoutRetriesAsync(
            "full rebuild",
            FullRebuildAttemptAsync,
            ct);

    private async Task<SyncResult> FullRebuildAttemptAsync(
        CancellationToken ct) {
        DateTime runStart = DateTime.UtcNow;
        Stopwatch sw = Stopwatch.StartNew();

        await _gate.WaitAsync(ct);
        SearchSyncActivity.MarkStarted(DateTime.UtcNow);
        try {
            _log.LogInformation("Starting Elasticsearch full rebuild (alias-swap)");

            string sourceFingerprint = await ReadSourceFingerprintAsync(ct);
            string retailSignature = await ReadRetailConfigurationSignatureAsync();

            // Build into a brand-new index; the live alias keeps serving the current one
            // until we atomically swap at the end -> zero search downtime during rebuild.
            string? newIndex = await _indexService.CreateVersionedIndexAsync(ct);
            if (newIndex == null) {
                return SyncResult.Failed("Failed to create index");
            }

            int totalIndexed = 0;
            bool swapped = false;
            DateTime changeFloor;
            SkippedDocumentIds.Clear();
            try {
                changeFloor = await ReadNextChangeFloorAsync(runStart, ct);
                List<ProductSyncData> products = await _repository.GetAllProductsAsync();
                _log.LogInformation("Fetched {Count} products from SQL", products.Count);

                foreach (ProductSyncData[] batch in PartitionBulkItems(products, _syncSettings.BatchSize)) {
                    totalIndexed += await BulkIndexAsync(await CreateDocumentsAsync(batch), ct, newIndex);
                    _log.LogDebug("Indexed batch, total: {Total}", totalIndexed);
                }

                // Re-enable normal near-real-time refreshes before exposing the new index.
                // Versioned rebuild indices are created with refresh_interval=-1 for fast bulk loading.
                StringContent refreshSettings = new(
                    """{"index":{"refresh_interval":"1s"}}""",
                    Encoding.UTF8,
                    "application/json");
                HttpResponseMessage refreshSettingsResponse =
                    await _http.PutAsync($"{newIndex}/_settings", refreshSettings, ct);
                string refreshSettingsBody = await refreshSettingsResponse.Content.ReadAsStringAsync(ct);
                EnsureSuccessfulHttpResponse(
                    refreshSettingsResponse,
                    "refresh interval restore",
                    refreshSettingsBody);

                await ForceMergeBeforeSwapAsync(newIndex, ct);

                // Make the new index searchable, then atomically swap the alias and prune old indices.
                HttpResponseMessage refreshResponse = await _http.PostAsync($"{newIndex}/_refresh", null, ct);
                string refreshBody = await refreshResponse.Content.ReadAsStringAsync(ct);
                EnsureSuccessfulHttpResponse(refreshResponse, "index refresh", refreshBody);

                if (!await _indexService.SwapAliasAsync(newIndex, ct)) {
                    return SyncResult.Failed("Failed to swap alias to new index");
                }

                swapped = true;
                SkippedMissingDocumentIds.Clear();
                foreach (long skippedId in SkippedDocumentIds.Keys) {
                    SkippedMissingDocumentIds.TryAdd(skippedId, 0);
                }
            } finally {
                if (!swapped) {
                    await DeleteAbandonedIndexAsync(newIndex);
                }
            }

            if (_syncSettings.CleanupOldCollections) {
                await _indexService.CleanupOldVersionedIndicesAsync(_syncSettings.CollectionsToKeep, ct);
            }

            sw.Stop();

            await InvalidateCatalogWhenDocumentsChangedAsync(true, ct);
            await _state.SetMarkerAsync(SearchSyncMarkers.SourceDatabase, sourceFingerprint, ct);
            await _state.SetMarkerAsync(SearchSyncMarkers.RetailConfiguration, retailSignature, ct);
            await WriteChangeFloorAsync(changeFloor, ct);
            await _state.SetMarkerAsync(
                SearchSyncMarkers.LastFullRebuild,
                runStart.ToString("O", CultureInfo.InvariantCulture),
                ct);
            await _state.SetWatermarkAsync(DateTime.UtcNow, ct);

            _log.LogInformation(
                "Elasticsearch full rebuild completed: {Total} documents indexed in {ElapsedMs}ms",
                totalIndexed, sw.ElapsedMilliseconds);

            return new SyncResult {
                Success = true,
                DocumentsIndexed = totalIndexed,
                DocumentsDeleted = 0,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        } finally {
            SearchSyncActivity.MarkFinished();
            _gate.Release();
        }
    }

    private async Task ForceMergeBeforeSwapAsync(string index, CancellationToken ct) {
        try {
            await _indexService.ForceMergeAsync(index, ct);
        } catch (Exception exception) when (!ct.IsCancellationRequested) {
            _log.LogWarning(exception, "Force merge of {Index} failed; swapping the alias without it", index);
        }
    }

    private async Task DeleteAbandonedIndexAsync(string index) {
        try {
            HttpResponseMessage response = await _http.DeleteAsync(index, CancellationToken.None);
            if (response.IsSuccessStatusCode) {
                _log.LogWarning("Deleted abandoned rebuild index {Index}", index);
            }
        } catch (Exception exception) {
            _log.LogWarning(exception, "Could not delete abandoned rebuild index {Index}", index);
        }
    }

    private async Task<SyncResult?> TryForcedFullRebuildAsync(string reason, CancellationToken ct) {
        DateTime now = DateTime.UtcNow;
        if (now < new DateTime(Interlocked.Read(ref _forcedRebuildRetryAfterTicks), DateTimeKind.Utc)) {
            return null;
        }

        _log.LogWarning("{Reason} - performing full rebuild", reason);
        try {
            SyncResult result = await FullRebuildAttemptAsync(ct);
            Interlocked.Exchange(
                ref _forcedRebuildRetryAfterTicks,
                result.Success ? 0 : now.Add(ForcedRebuildRetryDelay).Ticks);
            return result;
        } catch (Exception) when (!ct.IsCancellationRequested) {
            Interlocked.Exchange(ref _forcedRebuildRetryAfterTicks, now.Add(ForcedRebuildRetryDelay).Ticks);
            throw;
        }
    }

    internal static void ResetProcessState() {
        Interlocked.Exchange(ref _forcedRebuildRetryAfterTicks, 0);
        MissingRetailConfigurationAlert.Reset();
        LongTransactionWarning.Reset();
        TransactionProbeWarning.Reset();
        Volatile.Write(ref _flushedPriceWindow, null);
        Interlocked.Exchange(ref _catalogInvalidationPending, 0);
        SkippedDocumentIds.Clear();
        SkippedMissingDocumentIds.Clear();
    }

    private async Task InvalidatePricesWhenTheirInputsChangedAsync(DateTime since, CancellationToken ct) {
        PriceWindow window = new(since, await _repository.GetPriceChangeFingerprintAsync(since));
        PriceWindow? flushed = Volatile.Read(ref _flushedPriceWindow);
        bool changed = flushed is null
                       || !string.Equals(
                           flushed.Since == since
                               ? window.Fingerprint
                               : await _repository.GetPriceChangeFingerprintAsync(flushed.Since),
                           flushed.Fingerprint,
                           StringComparison.Ordinal);
        if (changed) {
            await _priceCacheInvalidator.InvalidatePricesAsync(ct);
        }

        Volatile.Write(ref _flushedPriceWindow, window);
    }

    private async Task InvalidateCatalogWhenDocumentsChangedAsync(bool documentsChanged, CancellationToken ct) {
        if (documentsChanged) {
            Interlocked.Exchange(ref _catalogInvalidationPending, 1);
        }

        if (Volatile.Read(ref _catalogInvalidationPending) == 0) return;

        await _cacheInvalidator.InvalidateProductsAsync(ct);
        Interlocked.Exchange(ref _catalogInvalidationPending, 0);
    }

    private async Task<DateTime> ReadNextChangeFloorAsync(DateTime runStart, CancellationToken ct) {
        DateTime? oldest;
        try {
            oldest = await _repository.GetOldestActiveWriteTransactionBeginUtcAsync(ct);
        } catch (DbException exception) when (!ct.IsCancellationRequested) {
            if (TransactionProbeWarning.ShouldLog(DateTime.UtcNow)) {
                _log.LogWarning(
                    exception,
                    "Open-transaction probe failed (the SQL login needs VIEW SERVER STATE); changes committed more than {OverlapSeconds}s after they were stamped can be missed until the nightly rebuild",
                    WatermarkOverlapSeconds);
            }

            return runStart;
        }

        if (oldest is { } begin
            && runStart - begin > LongTransactionAge
            && LongTransactionWarning.ShouldLog(DateTime.UtcNow)) {
            _log.LogWarning(
                "A write transaction has been open for {AgeMinutes:0} min (since {Begin:o}); incremental sync re-scans changes from that moment, at most {MaxHours:0} h back, until it ends",
                (runStart - begin).TotalMinutes,
                begin,
                MaxChangeFloorHoldBack.TotalHours);
        }

        return ComputeChangeFloor(runStart, oldest);
    }

    private async Task<DateTime> ReadChangeFloorAsync(DateTime watermark, CancellationToken ct) {
        string? stored = await _state.GetMarkerAsync(SearchSyncMarkers.ChangeFloor, ct);
        return DateTime.TryParse(stored, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime floor)
               && floor < watermark
            ? floor
            : watermark;
    }

    private Task WriteChangeFloorAsync(DateTime changeFloor, CancellationToken ct) =>
        _state.SetMarkerAsync(
            SearchSyncMarkers.ChangeFloor,
            changeFloor.ToString("O", CultureInfo.InvariantCulture),
            ct);

    private async Task<string> ReadRetailConfigurationSignatureAsync() {
        string signature = await _repository.GetRetailConfigurationSignatureAsync();
        if (!string.Equals(signature, ProductSyncRepository.MissingRetailConfigurationSignature, StringComparison.Ordinal)) {
            MissingRetailConfigurationAlert.Reset();
            return signature;
        }

        if (MissingRetailConfigurationAlert.ShouldLog(DateTime.UtcNow)) {
            _log.LogError(
                "Retail configuration is missing: no ecommerce storage resolves to an active agreement of a retail client. "
                + "Search availability falls back to total sellable stock and regional quantities are indexed as 0 until it is restored");
        }

        return signature;
    }

    private Task<string> ReadSourceFingerprintAsync(CancellationToken ct) =>
        _timeoutRetry.ExecuteAsync(
            "source database fingerprint read",
            _repository.GetSourceFingerprintAsync,
            ct,
            static exception => exception is SqlException { Number: -2 or 258 });

    public Task<SyncResult> IncrementalSyncAsync(CancellationToken ct = default) =>
        ExecuteWithTimeoutRetriesAsync(
            "incremental sync",
            IncrementalSyncAttemptAsync,
            ct);

    private async Task<SyncResult> IncrementalSyncAttemptAsync(
        CancellationToken ct) {
        DateTime runStart = DateTime.UtcNow;
        DateTime watermark = await _state.GetWatermarkAsync(ct);

        if (watermark == DateTime.MinValue) {
            _log.LogInformation("No sync watermark found - performing full rebuild");
            return await FullRebuildAttemptAsync(ct);
        }

        if (!await _indexService.AliasExistsAsync(ct)) {
            return await TryForcedFullRebuildAsync(
                       $"Search alias {_settings.IndexName} is missing",
                       ct)
                   ?? SyncResult.Failed($"Search alias {_settings.IndexName} is missing; full rebuild is backing off");
        }

        string? indexedSchemaVersion = await _indexService.GetIndexSchemaVersionAsync(ct);
        if (!string.Equals(indexedSchemaVersion, ElasticsearchIndexService.IndexSchemaVersion, StringComparison.Ordinal)
            && await TryForcedFullRebuildAsync(
                $"Search index schema {indexedSchemaVersion ?? "(none)"} differs from {ElasticsearchIndexService.IndexSchemaVersion}",
                ct) is { } schemaRebuild) {
            return schemaRebuild;
        }

        string sourceFingerprint = await ReadSourceFingerprintAsync(ct);
        string? indexedFingerprint = await _state.GetMarkerAsync(SearchSyncMarkers.SourceDatabase, ct);
        if (indexedFingerprint is not null
            && !string.Equals(indexedFingerprint, sourceFingerprint, StringComparison.Ordinal)
            && await TryForcedFullRebuildAsync(
                $"Source database identity changed ({indexedFingerprint} -> {sourceFingerprint}); the watermark cannot be trusted",
                ct) is { } sourceRebuild) {
            return sourceRebuild;
        }

        if (indexedFingerprint is null) {
            await _state.SetMarkerAsync(SearchSyncMarkers.SourceDatabase, sourceFingerprint, ct);
        }

        string retailSignature = await ReadRetailConfigurationSignatureAsync();
        string? indexedRetailSignature = await _state.GetMarkerAsync(SearchSyncMarkers.RetailConfiguration, ct);
        if (indexedRetailSignature is not null
            && !string.Equals(indexedRetailSignature, retailSignature, StringComparison.Ordinal)
            && await TryForcedFullRebuildAsync(
                "Retail storage configuration changed; every document depends on it",
                ct) is { } retailRebuild) {
            return retailRebuild;
        }

        await _gate.WaitAsync(ct);
        SearchSyncActivity.MarkStarted(DateTime.UtcNow);
        Stopwatch sw = Stopwatch.StartNew();
        try {
            DateTime changeFloor = await ReadNextChangeFloorAsync(runStart, ct);
            DateTime since = (await ReadChangeFloorAsync(watermark, ct)).AddSeconds(-WatermarkOverlapSeconds);

            await InvalidatePricesWhenTheirInputsChangedAsync(since, ct);

            List<long> changedIds = await _repository.GetChangedProductIdsAsync(since);
            List<long> deletedIds = await _repository.GetDeletedProductIdsAsync(since);

            HashSet<long> ids = new(changedIds);
            ids.UnionWith(deletedIds);

            (int indexed, int deleted) = await IndexByIdsAsync(ids, ct);
            (int reconciledIndexed, int reconciledDeleted) = await ReconcileIndexedProductsAsync(ct);
            indexed += reconciledIndexed;
            deleted += reconciledDeleted;

            sw.Stop();
            await InvalidateCatalogWhenDocumentsChangedAsync(indexed > 0 || deleted > 0, ct);
            if (indexedRetailSignature is null) {
                await _state.SetMarkerAsync(SearchSyncMarkers.RetailConfiguration, retailSignature, ct);
            }
            await WriteChangeFloorAsync(changeFloor, ct);
            await _state.SetWatermarkAsync(DateTime.UtcNow, ct);

            if (indexed > 0 || deleted > 0) {
                _log.LogInformation(
                    "Elasticsearch incremental sync: {Indexed} indexed, {Deleted} deleted in {ElapsedMs}ms",
                    indexed, deleted, sw.ElapsedMilliseconds);
            }

            return new SyncResult {
                Success = true,
                DocumentsIndexed = indexed,
                DocumentsDeleted = deleted,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        } finally {
            SearchSyncActivity.MarkFinished();
            _gate.Release();
        }
    }

    private async Task<(int indexed, int deleted)> ReconcileIndexedProductsAsync(CancellationToken ct) {
        long indexedCount = await _indexService.CountDocumentsAsync(ct);
        long liveCount = await _repository.GetLiveProductCountAsync();
        if (indexedCount == liveCount) return (0, 0);
        if (liveCount - indexedCount == SkippedMissingDocumentIds.Count) return (0, 0);

        List<long> indexedIds = await _indexService.GetIndexedProductIdsAsync(ct);
        List<long> liveIds = await _repository.GetLiveProductIdsAsync();
        (List<long> orphanIds, List<long> missingIds) = DiffProductIds(indexedIds, liveIds);

        _log.LogWarning(
            "Search index membership drift: {IndexedCount} documents vs {LiveCount} live products; removing {Orphans} orphaned and indexing {Missing} missing documents",
            indexedCount,
            liveCount,
            orphanIds.Count,
            missingIds.Count);

        int deleted = 0;
        foreach (long[] batch in PartitionBulkItems(orphanIds, _syncSettings.BatchSize)) {
            deleted += await BulkDeleteAsync(batch, ct);
        }

        (int indexed, int vanished) = await IndexByIdsAsync(missingIds, ct);
        SkippedMissingDocumentIds.Clear();
        foreach (long missingId in missingIds) {
            if (SkippedDocumentIds.ContainsKey(missingId)) SkippedMissingDocumentIds.TryAdd(missingId, 0);
        }

        if (deleted > 0 && missingIds.Count == 0) {
            await RefreshAliasAsync(ct);
        }

        return (indexed, deleted + vanished);
    }

    internal static (List<long> OrphanIds, List<long> MissingIds) DiffProductIds(
        IReadOnlyCollection<long> indexedIds,
        IReadOnlyCollection<long> liveIds) {
        HashSet<long> live = liveIds.ToHashSet();
        HashSet<long> indexed = indexedIds.ToHashSet();
        List<long> orphans = indexed.Where(id => !live.Contains(id)).Order().ToList();
        List<long> missing = live.Where(id => !indexed.Contains(id)).Order().ToList();
        return (orphans, missing);
    }

    private async Task RefreshAliasAsync(CancellationToken ct) {
        HttpResponseMessage refreshResponse =
            await _http.PostAsync($"{_settings.IndexName}/_refresh", null, ct);
        string refreshBody = await refreshResponse.Content.ReadAsStringAsync(ct);
        EnsureSuccessfulHttpResponse(refreshResponse, "index refresh", refreshBody);
    }

    private async Task<SyncResult> ExecuteWithTimeoutRetriesAsync(
        string operation,
        Func<CancellationToken, Task<SyncResult>> executeAttempt,
        CancellationToken ct) {
        try {
            return await _timeoutRetry.ExecuteAsync(operation, executeAttempt, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (TaskCanceledException exception) when (ElasticsearchTimeoutRetry.IsHttpTimeout(exception)) {
            _log.LogError(exception, "Elasticsearch {Operation} timed out after {AttemptCount} attempts",
                operation, _timeoutRetry.AttemptLimit);
            return SyncResult.Failed(exception.Message);
        } catch (Exception exception) {
            _log.LogError(exception, "Elasticsearch {Operation} failed", operation);
            return SyncResult.Failed(exception.Message);
        }
    }

    public async Task<SyncResult> ReindexProductsAsync(IReadOnlyCollection<long> productIds, CancellationToken ct = default) {
        if (productIds.Count == 0) return new SyncResult { Success = true };

        Stopwatch sw = Stopwatch.StartNew();
        try {
            (int indexed, int deleted) = await IndexByIdsAsync(productIds, ct);
            sw.Stop();

            _log.LogInformation(
                "Targeted reindex: {Indexed} indexed, {Deleted} deleted in {ElapsedMs}ms",
                indexed, deleted, sw.ElapsedMilliseconds);

            return new SyncResult {
                Success = true,
                DocumentsIndexed = indexed,
                DocumentsDeleted = deleted,
                ElapsedMs = sw.ElapsedMilliseconds
            };
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception ex) {
            _log.LogError(ex, "Targeted reindex failed");
            return SyncResult.Failed(ex.Message);
        }
    }

    private async Task<(int indexed, int deleted)> IndexByIdsAsync(IReadOnlyCollection<long> productIds, CancellationToken ct) {
        if (productIds.Count == 0) return (0, 0);

        int indexed = 0;
        int deleted = 0;
        foreach (long[] chunk in PartitionBulkItems(productIds.Distinct().ToArray(), _syncSettings.BatchSize)) {
            List<ProductSyncData> products = await _repository.GetProductsByIdsAsync(chunk);
            indexed += await BulkIndexAsync(await CreateDocumentsAsync(products), ct);

            HashSet<long> found = products.Select(p => p.Id).ToHashSet();
            long[] missing = chunk.Where(id => !found.Contains(id)).ToArray();
            deleted += await BulkDeleteAsync(missing, ct);
        }

        await RefreshAliasAsync(ct);
        return (indexed, deleted);
    }

    private async Task<List<ProductDocument>> CreateDocumentsAsync(IReadOnlyCollection<ProductSyncData> products) {
        if (products.Count == 0) return [];

        Dictionary<long, List<string>> originalNumbers =
            await _repository.GetOriginalNumbersForProductsAsync(products.Select(p => p.Id).ToList());
        return products
            .Select(p => CreateDocument(p, originalNumbers.GetValueOrDefault(p.Id)))
            .ToList();
    }

    private async Task<int> BulkIndexAsync(
        IReadOnlyCollection<ProductDocument> documents,
        CancellationToken ct,
        string? targetIndex = null) {
        if (documents.Count == 0) return 0;

        BulkOutcome outcome = await SendBulkAsync(documents, targetIndex, ct);
        if (outcome.Failures.Count == 0) {
            ForgetSkipped(documents);
            return outcome.Changed;
        }

        int changed = outcome.Changed;
        HashSet<int> failed = outcome.Failures.Select(failure => failure.Position).ToHashSet();
        ForgetSkipped(documents.Where((_, position) => !failed.Contains(position)).ToArray());
        ProductDocument[] ordered = documents as ProductDocument[] ?? documents.ToArray();
        foreach (BulkItemFailure failure in outcome.Failures) {
            ProductDocument document = ordered[failure.Position];
            BulkOutcome retry = await SendBulkAsync([document], targetIndex, ct);
            if (retry.Failures.Count == 0) {
                changed += retry.Changed;
                SkippedDocumentIds.TryRemove(document.Id, out _);
                SkippedMissingDocumentIds.TryRemove(document.Id, out _);
                continue;
            }

            if (SkippedDocumentIds.TryAdd(document.Id, 0)) {
                _log.LogError(
                    "Search document for product {ProductId} was rejected by Elasticsearch and skipped: {Error}",
                    document.Id,
                    retry.Failures[0].Error);
            }
        }

        return changed;
    }

    private static void ForgetSkipped(IReadOnlyCollection<ProductDocument> written) {
        if (SkippedDocumentIds.IsEmpty) return;

        foreach (ProductDocument document in written) {
            SkippedDocumentIds.TryRemove(document.Id, out _);
            SkippedMissingDocumentIds.TryRemove(document.Id, out _);
        }
    }

    private async Task<BulkOutcome> SendBulkAsync(
        IReadOnlyCollection<ProductDocument> documents,
        string? targetIndex,
        CancellationToken ct) {
        StringBuilder sb = new StringBuilder();
        foreach (ProductDocument doc in documents) {
            string source = JsonSerializer.Serialize(doc, JsonOptions);
            if (targetIndex == null) {
                sb.AppendLine(BuildUpsertActionLine(doc.Id, _settings.IndexName));
                sb.Append("{\"doc\":").Append(source).AppendLine(",\"doc_as_upsert\":true}");
            } else {
                sb.AppendLine(BuildIndexActionLine(doc.Id, targetIndex, false));
                sb.AppendLine(source);
            }
        }

        string action = targetIndex == null ? "update" : "index";
        StringContent content = new StringContent(sb.ToString(), Encoding.UTF8, "application/x-ndjson");
        HttpResponseMessage response = await _http.PostAsync("_bulk", content, ct);
        string responseBody = await response.Content.ReadAsStringAsync(ct);
        EnsureSuccessfulHttpResponse(response, $"bulk {action}", responseBody);
        return ReadBulkResponse(responseBody, action, documents.Count);
    }

    internal static string BuildIndexActionLine(long id, string index, bool requireAlias) {
        object action = requireAlias
            ? new { index = new { _index = index, _id = id, require_alias = true } }
            : new { index = new { _index = index, _id = id } };
        return JsonSerializer.Serialize(action, JsonOptions);
    }

    internal static string BuildUpsertActionLine(long id, string alias) =>
        JsonSerializer.Serialize(
            new { update = new { _index = alias, _id = id, require_alias = true } },
            JsonOptions);

    private async Task<int> BulkDeleteAsync(IReadOnlyCollection<long> ids, CancellationToken ct) {
        if (ids.Count == 0) return 0;

        StringBuilder sb = new StringBuilder();
        foreach (long id in ids) {
            sb.AppendLine(JsonSerializer.Serialize(new { delete = new { _index = _settings.IndexName, _id = id } }, JsonOptions));
        }

        StringContent content = new StringContent(sb.ToString(), Encoding.UTF8, "application/x-ndjson");
        HttpResponseMessage response = await _http.PostAsync("_bulk", content, ct);
        string responseBody = await response.Content.ReadAsStringAsync(ct);
        EnsureSuccessfulHttpResponse(response, "bulk delete", responseBody);
        return ValidateBulkResponse(responseBody, "delete", ids.Count, allowNotFound: true);
    }

    private static ProductDocument CreateDocument(ProductSyncData data, List<string>? origNumbers) {
        origNumbers ??= [];

        return new ProductDocument {
            Id = data.Id,
            NetUid = data.NetUid.ToString(),
            VendorCode = data.VendorCode ?? "",
            VendorCodeClean = NumberNormalizer.Normalize(data.SearchVendorCode),
            Name = data.Name ?? "",
            NameUA = data.NameUA ?? "",
            Description = data.Description ?? "",
            DescriptionUA = data.DescriptionUA ?? "",
            SearchName = data.SearchName ?? "",
            SearchNameUA = data.SearchNameUA ?? "",
            SearchDescription = data.SearchDescription ?? "",
            SearchDescriptionUA = data.SearchDescriptionUA ?? "",
            MainOriginalNumber = data.MainOriginalNumber ?? "",
            MainOriginalNumberClean = NumberNormalizer.Normalize(data.MainOriginalNumber),
            OriginalNumbers = origNumbers,
            OriginalNumbersClean = origNumbers.Select(NumberNormalizer.Normalize).Distinct().ToList(),
            Size = data.Size ?? "",
            SizeClean = NumberNormalizer.Normalize(data.Size),
            PackingStandard = data.PackingStandard ?? "",
            OrderStandard = data.OrderStandard ?? "",
            Ucgfea = data.Ucgfea ?? "",
            Volume = data.Volume ?? "",
            Top = data.Top ?? "",
            Weight = data.Weight,
            HasAnalogue = data.HasAnalogue,
            HasComponent = data.HasComponent,
            HasImage = data.HasImage,
            Image = data.Image ?? "",
            MeasureUnitId = data.MeasureUnitId,
            Available = data.HasRetailConfiguration
                ? data.AvailableQtyUk > 0 ||
                  data.AvailableQtyUkVat > 0 ||
                  data.AvailableQtyPl > 0 ||
                  data.AvailableQtyPlVat > 0
                : data.AvailableQty > 0,
            AvailableQtyUk = data.AvailableQtyUk + data.AvailableQtyUkVat,
            AvailableQtyUkVat = data.AvailableQtyUkVat,
            AvailableQtyPl = data.AvailableQtyPl + data.AvailableQtyPlVat,
            AvailableQtyPlVat = data.AvailableQtyPlVat,
            AvailableQty = data.AvailableQty,
            IsForWeb = data.IsForWeb,
            IsForSale = data.IsForSale,
            IsForZeroSale = data.IsForZeroSale,
            SlugId = data.SlugId,
            SlugNetUid = data.SlugNetUid.ToString(),
            SlugUrl = data.SlugUrl ?? "",
            SlugLocale = data.SlugLocale ?? "",
            UpdatedAt = data.Updated
        };
    }
}
