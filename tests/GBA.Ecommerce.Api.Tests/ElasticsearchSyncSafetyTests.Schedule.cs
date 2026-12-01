using System.Globalization;
using GBA.Search.Configuration;
using GBA.Search.Elasticsearch;
using GBA.Search.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed partial class ElasticsearchSyncSafetyTests {
    private static readonly DateTime RebuildHourStart = new(2026, 12, 2, 3, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void FullRebuildSchedule_IsDueOnceInsideTheRebuildHour() {
        DateTime never = DateTime.MinValue;

        Assert.True(ProductSearchSyncBackgroundService.IsFullRebuildDue(RebuildHourStart.AddMinutes(5), 3, null, never));
        Assert.True(ProductSearchSyncBackgroundService.IsFullRebuildDue(RebuildHourStart.AddMinutes(5), 3, RebuildHourStart.AddDays(-1).AddSeconds(22), never));
        Assert.False(ProductSearchSyncBackgroundService.IsFullRebuildDue(RebuildHourStart.AddMinutes(20), 3, RebuildHourStart.AddSeconds(22), never));
        Assert.False(ProductSearchSyncBackgroundService.IsFullRebuildDue(RebuildHourStart.AddHours(1), 3, null, never));
        Assert.False(ProductSearchSyncBackgroundService.IsFullRebuildDue(RebuildHourStart.AddMinutes(-1), 3, null, never));
    }

    [Fact]
    public void FullRebuildSchedule_WaitsForTheBackOffAfterAFailedAttempt() {
        DateTime retryAfter = RebuildHourStart.AddMinutes(10);

        Assert.False(ProductSearchSyncBackgroundService.IsFullRebuildDue(RebuildHourStart.AddMinutes(9), 3, null, retryAfter));
        Assert.True(ProductSearchSyncBackgroundService.IsFullRebuildDue(RebuildHourStart.AddMinutes(10), 3, null, retryAfter));
    }

    [Fact]
    public async Task ScheduledSync_FailedNightlyRebuild_StillRunsIncrementalSyncAndRetriesAfterTenMinutes() {
        AdjustableTimeProvider clock = new(RebuildHourStart.AddSeconds(30));
        TestSearchSyncStateStore state = new() { Watermark = RebuildHourStart.AddSeconds(-30) };
        List<string> runs = [];
        Queue<SyncResult> rebuildResults = new([SyncResult.Failed("bulk failed"), new SyncResult { Success = true }]);
        Mock<IElasticsearchSyncService> sync = new(MockBehavior.Strict);
        sync.Setup(service => service.FullRebuildAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => {
                runs.Add("full");
                SyncResult result = rebuildResults.Dequeue();
                if (result.Success) {
                    state.Markers[SearchSyncMarkers.LastFullRebuild] =
                        clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
                }

                return result;
            });
        sync.Setup(service => service.IncrementalSyncAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => {
                runs.Add("incremental");
                return new SyncResult { Success = true };
            });
        using ServiceProvider provider = ScheduleServices(state, sync.Object);
        ProductSearchSyncBackgroundService worker = CreateWorker(provider, clock);

        await worker.RunOnceAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await worker.RunOnceAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(8));
        await worker.RunOnceAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await worker.RunOnceAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(1));
        await worker.RunOnceAsync(CancellationToken.None);

        Assert.Equal(["full", "incremental", "incremental", "full", "incremental"], runs);
    }

    [Fact]
    public async Task ScheduledSync_RestartAfterTonightsRebuild_DoesNotRebuildAgain() {
        AdjustableTimeProvider clock = new(RebuildHourStart.AddMinutes(20));
        TestSearchSyncStateStore state = new() { Watermark = RebuildHourStart.AddMinutes(19) };
        state.Markers[SearchSyncMarkers.LastFullRebuild] =
            RebuildHourStart.AddSeconds(22).ToString("O", CultureInfo.InvariantCulture);
        Mock<IElasticsearchSyncService> sync = new(MockBehavior.Strict);
        sync.Setup(service => service.IncrementalSyncAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SyncResult { Success = true });
        using ServiceProvider provider = ScheduleServices(state, sync.Object);
        ProductSearchSyncBackgroundService restarted = CreateWorker(provider, clock);

        await restarted.RunOnceAsync(CancellationToken.None);

        sync.Verify(service => service.IncrementalSyncAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FullRebuild_RecordsItsStartForTheNightlySchedule() {
        DateTime testStart = DateTime.UtcNow;
        TestSearchSyncStateStore state = new();
        ElasticsearchSyncService service = CreateSyncService(
            new TestProductSyncRepository(),
            state,
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0);

        SyncResult result = await service.FullRebuildAsync();

        Assert.True(result.Success, result.Error);
        DateTime recorded = DateTime.Parse(
            state.Markers[SearchSyncMarkers.LastFullRebuild],
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);
        Assert.InRange(recorded, testStart, DateTime.UtcNow);
    }

    [Fact]
    public async Task HealthProbe_RightAfterAFullRebuild_IsReady() {
        TestProductSyncRepository repository = new() { AllProductsDelay = TimeSpan.FromMilliseconds(2500) };
        TestSearchSyncStateStore state = new();
        TestElasticsearchIndexService index = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            index: index);

        SyncResult result = await service.FullRebuildAsync();
        SearchSyncHealthProbe probe = new(
            index,
            state,
            Options.Create(new SyncSettings { LagWarningSeconds = 1 }),
            ProbeOptions,
            new CollectingLogger<SearchSyncHealthProbe>());
        SearchSyncHealthSnapshot snapshot = await probe.GetSnapshotAsync();

        Assert.True(result.Success, result.Error);
        Assert.True(snapshot.Ready, snapshot.Error);
        Assert.False(snapshot.Stale);
    }

    [Fact]
    public async Task HealthProbe_RightAfterALongIncrementalSync_IsReady() {
        TestProductSyncRepository repository = new() {
            GetChangedProductIds = async _ => {
                await Task.Delay(2500);
                return [];
            }
        };
        TestSearchSyncStateStore state = SyncedState(repository);
        state.Watermark = DateTime.UtcNow;
        TestElasticsearchIndexService index = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            index: index);

        SyncResult result = await service.IncrementalSyncAsync();
        SearchSyncHealthProbe probe = new(
            index,
            state,
            Options.Create(new SyncSettings { LagWarningSeconds = 1 }),
            ProbeOptions,
            new CollectingLogger<SearchSyncHealthProbe>());
        SearchSyncHealthSnapshot snapshot = await probe.GetSnapshotAsync();

        Assert.True(result.Success, result.Error);
        Assert.True(snapshot.Ready, snapshot.Error);
    }

    [Fact]
    public async Task ScheduledSync_Startup_RemovesTheLegacyStateDocuments() {
        TestSearchSyncStateStore state = new();
        using ServiceProvider provider = ScheduleServices(state, Mock.Of<IElasticsearchSyncService>());
        ProductSearchSyncBackgroundService worker = CreateWorker(provider, TimeProvider.System);

        await worker.RemoveLegacyStateAsync(CancellationToken.None);

        Assert.Equal(1, state.LegacyCleanups);
    }

    [Fact]
    public async Task ScheduledSync_LegacyStateRemovalFailure_DoesNotStopTheSync() {
        TestSearchSyncStateStore state = new() { LegacyCleanupError = new HttpRequestException("refused") };
        using ServiceProvider provider = ScheduleServices(state, Mock.Of<IElasticsearchSyncService>());
        ProductSearchSyncBackgroundService worker = CreateWorker(provider, TimeProvider.System);

        await worker.RemoveLegacyStateAsync(CancellationToken.None);

        Assert.Equal(1, state.LegacyCleanups);
    }

    private static ServiceProvider ScheduleServices(TestSearchSyncStateStore state, IElasticsearchSyncService sync) =>
        new ServiceCollection()
            .AddSingleton<ISearchSyncStateStore>(state)
            .AddSingleton(sync)
            .BuildServiceProvider();

    private static ProductSearchSyncBackgroundService CreateWorker(ServiceProvider provider, TimeProvider clock) => new(
        provider.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new SyncSettings { FullRebuildHour = 3 }),
        Options.Create(new ElasticsearchSettings { MaxRetries = 0, RetryBaseDelayMilliseconds = 1 }),
        new CollectingLogger<ProductSearchSyncBackgroundService>(),
        clock);

    private sealed class AdjustableTimeProvider(DateTime utcNow) : TimeProvider {
        private DateTimeOffset _now = new(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc));

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
