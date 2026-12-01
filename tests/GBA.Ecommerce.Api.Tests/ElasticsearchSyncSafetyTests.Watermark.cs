using GBA.Search.Configuration;
using GBA.Search.Elasticsearch;
using GBA.Search.Sync;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GBA.Ecommerce.Api.Tests;

public sealed partial class ElasticsearchSyncSafetyTests {
    private static readonly DateTime RunStart = new(2026, 12, 1, 16, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ChangeFloor_WithoutAnOpenWriteTransaction_IsTheRunStart() {
        Assert.Equal(RunStart, ElasticsearchSyncService.ComputeChangeFloor(RunStart, null));
    }

    [Fact]
    public void ChangeFloor_OpenWriteTransaction_IsItsBeginTime() {
        DateTime begin = RunStart.AddMinutes(-7);

        Assert.Equal(begin, ElasticsearchSyncService.ComputeChangeFloor(RunStart, begin));
    }

    [Fact]
    public void ChangeFloor_TransactionOlderThanSixHours_IsCappedAtSixHours() {
        Assert.Equal(
            RunStart.AddHours(-6),
            ElasticsearchSyncService.ComputeChangeFloor(RunStart, RunStart.AddHours(-30)));
        Assert.Equal(
            RunStart.AddHours(-6).AddSeconds(1),
            ElasticsearchSyncService.ComputeChangeFloor(RunStart, RunStart.AddHours(-6).AddSeconds(1)));
    }

    [Fact]
    public void ChangeFloor_TransactionStartedAfterTheRun_IsTheRunStart() {
        Assert.Equal(RunStart, ElasticsearchSyncService.ComputeChangeFloor(RunStart, RunStart.AddSeconds(3)));
    }

    [Fact]
    public async Task IncrementalSync_OpenWriteTransaction_HoldsTheChangeFloorBackButNotTheHealthWatermark() {
        DateTime testStart = DateTime.UtcNow;
        DateTime transactionBegin = testStart.AddMinutes(-10);
        List<DateTime> sinces = [];
        TestProductSyncRepository repository = new() {
            OldestActiveWriteTransactionBeginUtc = transactionBegin,
            GetChangedProductIds = since => {
                sinces.Add(since);
                return Task.FromResult(new List<long>());
            }
        };
        TestSearchSyncStateStore state = new() {
            Watermark = testStart.AddMinutes(-1),
            SourceFingerprint = repository.Fingerprint,
            RetailSignature = repository.RetailSignature
        };
        TestElasticsearchIndexService index = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            index: index);

        SyncResult first = await service.IncrementalSyncAsync();
        SyncResult second = await service.IncrementalSyncAsync();

        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        Assert.Equal(transactionBegin, state.ChangeFloor);
        Assert.True(state.Watermark >= testStart);
        Assert.Equal(testStart.AddMinutes(-1).AddSeconds(-120), sinces[0]);
        Assert.Equal(transactionBegin.AddSeconds(-120), sinces[1]);
        SearchSyncHealthProbe probe = new(
            index,
            state,
            Options.Create(new SyncSettings { LagWarningSeconds = 60 }),
            ProbeOptions,
            new CollectingLogger<SearchSyncHealthProbe>());
        SearchSyncHealthSnapshot snapshot = await probe.GetSnapshotAsync();
        Assert.True(snapshot.Ready);
        Assert.False(snapshot.Stale);
    }

    [Fact]
    public async Task IncrementalSync_NoOpenWriteTransaction_AdvancesTheChangeFloorToTheRunStart() {
        DateTime testStart = DateTime.UtcNow;
        List<DateTime> sinces = [];
        TestProductSyncRepository repository = new() {
            GetChangedProductIds = since => {
                sinces.Add(since);
                return Task.FromResult(new List<long>());
            }
        };
        TestSearchSyncStateStore state = new() {
            Watermark = testStart.AddMinutes(-1),
            ChangeFloor = testStart.AddMinutes(-9),
            SourceFingerprint = repository.Fingerprint,
            RetailSignature = repository.RetailSignature
        };
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0);

        SyncResult result = await service.IncrementalSyncAsync();

        Assert.True(result.Success, result.Error);
        Assert.Equal(testStart.AddMinutes(-9).AddSeconds(-120), Assert.Single(sinces));
        Assert.True(state.ChangeFloor >= testStart);
    }

    [Fact]
    public async Task IncrementalSync_TransactionOpenLongerThan15Minutes_WarnsWithItsAgeOnce() {
        TestProductSyncRepository repository = new() {
            OldestActiveWriteTransactionBeginUtc = DateTime.UtcNow.AddMinutes(-20)
        };
        TestSearchSyncStateStore state = new() {
            Watermark = DateTime.UtcNow.AddMinutes(-1),
            SourceFingerprint = repository.Fingerprint,
            RetailSignature = repository.RetailSignature
        };
        CollectingLogger<ElasticsearchSyncService> logger = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            new TestSearchCacheInvalidator(),
            logger,
            maxRetries: 0);

        await service.IncrementalSyncAsync();
        await service.IncrementalSyncAsync();

        (LogLevel _, string message) = Assert.Single(
            logger.Messages,
            entry => entry.Level == LogLevel.Warning);
        Assert.Contains("20 min", message, StringComparison.Ordinal);
        Assert.Equal(0, logger.Count(LogLevel.Error));
    }

    [Fact]
    public async Task IncrementalSync_TransactionProbeDenied_KeepsTheRunStartWatermarkAndWarnsOnce() {
        DateTime testStart = DateTime.UtcNow;
        TestProductSyncRepository repository = new() {
            OldestActiveWriteTransactionError = TestSqlExceptions.Create(300)
        };
        TestSearchSyncStateStore state = new() {
            Watermark = testStart.AddMinutes(-1),
            SourceFingerprint = repository.Fingerprint,
            RetailSignature = repository.RetailSignature
        };
        CollectingLogger<ElasticsearchSyncService> logger = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            new TestSearchCacheInvalidator(),
            logger,
            maxRetries: 0);

        SyncResult first = await service.IncrementalSyncAsync();
        SyncResult second = await service.IncrementalSyncAsync();

        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        Assert.Equal(2, repository.OldestActiveWriteTransactionReads);
        Assert.True(state.ChangeFloor >= testStart);
        Assert.Equal(1, logger.Count(LogLevel.Warning));
        Assert.Equal(0, logger.Count(LogLevel.Error));
    }

    [Fact]
    public async Task FullRebuild_OpenWriteTransaction_RecordsItsBeginAsTheChangeFloor() {
        DateTime transactionBegin = DateTime.UtcNow.AddMinutes(-3);
        TestProductSyncRepository repository = new() {
            OldestActiveWriteTransactionBeginUtc = transactionBegin
        };
        TestSearchSyncStateStore state = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0);

        SyncResult result = await service.FullRebuildAsync();

        Assert.True(result.Success, result.Error);
        Assert.Equal(transactionBegin, state.ChangeFloor);
    }

    [Fact]
    public void OldestWriteTransactionProbe_ReadsThisDatabaseAndConvertsServerLocalTimeToUtc() {
        string sql = ProductSyncRepository.OldestActiveWriteTransactionSql;

        Assert.Contains("sys.dm_tran_active_transactions", sql, StringComparison.Ordinal);
        Assert.Contains("sys.dm_tran_database_transactions", sql, StringComparison.Ordinal);
        Assert.Contains("dt.database_id = DB_ID()", sql, StringComparison.Ordinal);
        Assert.Contains("dt.database_transaction_type = 1", sql, StringComparison.Ordinal);
        Assert.Contains("DATEPART(TZOFFSET, SYSDATETIMEOFFSET())", sql, StringComparison.Ordinal);
    }
}
