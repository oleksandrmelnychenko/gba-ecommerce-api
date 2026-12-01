using GBA.Search.Elasticsearch;
using GBA.Search.Sync;

namespace GBA.Ecommerce.Api.Tests;

public sealed partial class ElasticsearchSyncSafetyTests {
    [Fact]
    public async Task IncrementalSync_RetailRebuildBackingOff_KeepsTheRecordedSignatureUntilTheRebuildSucceeds() {
        TestProductSyncRepository repository = new() {
            LiveIds = [10, 11, 12],
            RetailSignature = "retail-b"
        };
        TestSearchSyncStateStore state = new() {
            Watermark = DateTime.UtcNow.AddMinutes(-1),
            SourceFingerprint = repository.Fingerprint,
            RetailSignature = "retail-a"
        };
        TestElasticsearchIndexService index = new() {
            IndexedIds = repository.LiveIds,
            CreateSucceeds = false
        };
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            index: index);

        SyncResult failedRebuild = await service.IncrementalSyncAsync();
        SyncResult duringBackoff = await service.IncrementalSyncAsync();

        Assert.False(failedRebuild.Success);
        Assert.True(duringBackoff.Success, duringBackoff.Error);
        Assert.Equal(1, index.CreateCalls);
        Assert.Equal(1, repository.ChangedCalls);
        Assert.Equal(0, repository.LiveIdCalls);
        Assert.Equal("retail-a", state.RetailSignature);

        ElasticsearchSyncService.ResetForcedRebuildBackoff();
        index.CreateSucceeds = true;

        SyncResult rebuilt = await service.IncrementalSyncAsync();

        Assert.True(rebuilt.Success, rebuilt.Error);
        Assert.Equal(1, repository.AllProductsCalls);
        Assert.Equal("retail-b", state.RetailSignature);
    }

    [Fact]
    public async Task IncrementalSync_NoRecordedRetailSignature_AdoptsItWithoutRebuilding() {
        TestProductSyncRepository repository = new() { RetailSignature = "retail-b" };
        TestSearchSyncStateStore state = new() {
            Watermark = DateTime.UtcNow.AddMinutes(-1),
            SourceFingerprint = repository.Fingerprint
        };
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0);

        SyncResult result = await service.IncrementalSyncAsync();

        Assert.True(result.Success, result.Error);
        Assert.Equal(0, repository.AllProductsCalls);
        Assert.Equal("retail-b", state.RetailSignature);
    }

    [Fact]
    public async Task IncrementalSync_ManyChangedProducts_ReadsAndWritesChunkByChunk() {
        List<long> changed = Enumerable.Range(1, 2500).Select(id => (long)id).ToList();
        SuccessfulElasticsearchHandler handler = new();
        List<(int Ids, int BulksBefore)> reads = [];
        TestProductSyncRepository repository = new() {
            LiveIds = changed,
            GetChangedProductIds = _ => Task.FromResult(changed),
            GetProductsByIds = ids => {
                reads.Add((ids.Count, handler.BulkCalls));
                return Task.FromResult(ids.Select(CreateProduct).ToList());
            }
        };
        TestSearchSyncStateStore state = new() {
            Watermark = DateTime.UtcNow.AddMinutes(-1),
            SourceFingerprint = repository.Fingerprint,
            RetailSignature = repository.RetailSignature
        };
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            handler);

        SyncResult result = await service.IncrementalSyncAsync();

        Assert.True(result.Success, result.Error);
        Assert.Equal(2500, result.DocumentsIndexed);
        Assert.Equal([(1000, 0), (1000, 1), (500, 2)], reads);
        Assert.Equal([1000, 1000, 500], repository.OriginalNumberLookups);
        Assert.Equal(3, handler.BulkCalls);
    }

    [Fact]
    public async Task FullRebuild_LooksUpOriginalNumbersPerBulkBatch() {
        List<ProductSyncData> products = Enumerable.Range(1, 2500).Select(id => CreateProduct(id)).ToList();
        TestProductSyncRepository repository = new() { AllProducts = products };
        SuccessfulElasticsearchHandler handler = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            new TestSearchSyncStateStore(),
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            handler);

        SyncResult result = await service.FullRebuildAsync();

        Assert.True(result.Success, result.Error);
        Assert.Equal(2500, result.DocumentsIndexed);
        Assert.Equal([1000, 1000, 500], repository.OriginalNumberLookups);
        Assert.Equal(3, handler.BulkCalls);
    }
}
