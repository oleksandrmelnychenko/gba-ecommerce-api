using GBA.Search.Elasticsearch;
using GBA.Search.Sync;

namespace GBA.Ecommerce.Api.Tests;

public sealed partial class ElasticsearchSyncSafetyTests {
    [Fact]
    public async Task IncrementalSync_RowsStillInsideTheOverlapWindow_AreNotIndexedOrInvalidatedTwice() {
        ProductSyncData product = CreateProduct(42);
        TestProductSyncRepository repository = new() {
            LiveIds = [42],
            GetChangedProductIds = _ => Task.FromResult(new List<long> { 42 }),
            GetProductsByIds = _ => Task.FromResult(new List<ProductSyncData> { product })
        };
        SuccessfulElasticsearchHandler handler = new();
        TestSearchCacheInvalidator cache = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            SyncedState(repository),
            cache,
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            handler,
            new TestElasticsearchIndexService { IndexedIds = [42] });

        SyncResult first = await service.IncrementalSyncAsync();
        SyncResult second = await service.IncrementalSyncAsync();
        SyncResult third = await service.IncrementalSyncAsync();

        Assert.Equal(1, first.DocumentsIndexed);
        Assert.Equal(0, second.DocumentsIndexed);
        Assert.Equal(0, third.DocumentsIndexed);
        Assert.Equal(1, cache.Calls);
        Assert.All(handler.BulkBodies, body => {
            Assert.StartsWith("{\"update\":{\"_index\":\"products\",\"_id\":42,\"require_alias\":true}}", body);
            Assert.Contains("\"doc_as_upsert\":true", body);
        });
    }

    [Fact]
    public async Task IncrementalSync_DocumentThatReallyChanged_IsIndexedAndInvalidatesTheCatalogCacheAgain() {
        ProductSyncData product = CreateProduct(42);
        TestProductSyncRepository repository = new() {
            LiveIds = [42],
            GetChangedProductIds = _ => Task.FromResult(new List<long> { 42 }),
            GetProductsByIds = _ => Task.FromResult(new List<ProductSyncData> { product })
        };
        TestSearchCacheInvalidator cache = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            SyncedState(repository),
            cache,
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            index: new TestElasticsearchIndexService { IndexedIds = [42] });

        await service.IncrementalSyncAsync();
        product.AvailableQty = 7;
        SyncResult changed = await service.IncrementalSyncAsync();

        Assert.Equal(1, changed.DocumentsIndexed);
        Assert.Equal(2, cache.Calls);
    }

    [Fact]
    public async Task IncrementalSync_DeleteOfADocumentAlreadyRemoved_IsNotCountedOrInvalidated() {
        TestProductSyncRepository repository = new() {
            GetDeletedProductIds = _ => Task.FromResult(new List<long> { 42 })
        };
        SuccessfulElasticsearchHandler handler = new();
        handler.Seed(42);
        TestSearchCacheInvalidator cache = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            SyncedState(repository),
            cache,
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            handler);

        SyncResult first = await service.IncrementalSyncAsync();
        SyncResult second = await service.IncrementalSyncAsync();

        Assert.Equal(1, first.DocumentsDeleted);
        Assert.Equal(0, second.DocumentsDeleted);
        Assert.Equal(1, cache.Calls);
    }

    [Fact]
    public async Task FullRebuild_WritesPlainIndexActionsIntoTheNewIndex() {
        TestProductSyncRepository repository = new() {
            AllProducts = [CreateProduct(42), CreateProduct(43)]
        };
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
        Assert.Equal(2, result.DocumentsIndexed);
        string bulk = Assert.Single(handler.BulkBodies);
        Assert.Contains("{\"index\":{\"_index\":\"products_test\",\"_id\":42}}", bulk);
        Assert.DoesNotContain("\"update\"", bulk);
        Assert.DoesNotContain("doc_as_upsert", bulk);
    }

    [Fact]
    public async Task TargetedReindex_UnchangedProduct_ReportsNothingIndexed() {
        ProductSyncData product = CreateProduct(42);
        TestProductSyncRepository repository = new() {
            GetProductsByIds = _ => Task.FromResult(new List<ProductSyncData> { product })
        };
        SuccessfulElasticsearchHandler handler = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            new TestSearchSyncStateStore(),
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            handler);

        SyncResult first = await service.ReindexProductsAsync([42]);
        SyncResult second = await service.ReindexProductsAsync([42]);

        Assert.Equal(1, first.DocumentsIndexed);
        Assert.Equal(0, second.DocumentsIndexed);
        Assert.Contains("\"update\"", handler.BulkBodies[1]);
    }

    [Fact]
    public async Task IncrementalSync_PriceChange_FlushesThePriceCacheOnceWithoutWritingDocuments() {
        TestProductSyncRepository repository = new() { PriceFingerprint = "0:0#11" };
        SuccessfulElasticsearchHandler handler = new();
        TestSearchCacheInvalidator cache = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            SyncedState(repository),
            cache,
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            handler);

        await service.IncrementalSyncAsync();
        await service.IncrementalSyncAsync();
        int flushesBeforeTheChange = cache.PriceCalls;
        repository.PriceFingerprint = "3:918273#11";
        await service.IncrementalSyncAsync();
        int flushesAfterTheChange = cache.PriceCalls;
        await service.IncrementalSyncAsync();
        await service.IncrementalSyncAsync();

        Assert.Equal(1, flushesBeforeTheChange);
        Assert.Equal(2, flushesAfterTheChange);
        Assert.Equal(2, cache.PriceCalls);
        Assert.Equal(0, cache.Calls);
        Assert.Equal(0, handler.BulkCalls);
    }

    [Fact]
    public async Task IncrementalSync_StockOnlyChange_KeepsThePriceCache() {
        ProductSyncData product = CreateProduct(42);
        TestProductSyncRepository repository = new() {
            LiveIds = [42],
            GetChangedProductIds = _ => Task.FromResult(new List<long> { 42 }),
            GetProductsByIds = _ => Task.FromResult(new List<ProductSyncData> { product })
        };
        TestSearchCacheInvalidator cache = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            SyncedState(repository),
            cache,
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            index: new TestElasticsearchIndexService { IndexedIds = [42] });

        await service.IncrementalSyncAsync();
        int flushesAtStart = cache.PriceCalls;
        product.AvailableQty = 3;
        SyncResult stockChange = await service.IncrementalSyncAsync();

        Assert.Equal(1, stockChange.DocumentsIndexed);
        Assert.Equal(2, cache.Calls);
        Assert.Equal(flushesAtStart, cache.PriceCalls);
    }

    [Fact]
    public async Task IncrementalSync_FailedPriceFlush_IsRetriedOnTheNextTick() {
        TestProductSyncRepository repository = new();
        TestSearchCacheInvalidator cache = new() { PriceFailuresRemaining = 1 };
        TestSearchSyncStateStore state = SyncedState(repository);
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            cache,
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0);

        SyncResult failed = await service.IncrementalSyncAsync();
        SyncResult recovered = await service.IncrementalSyncAsync();
        SyncResult quiet = await service.IncrementalSyncAsync();

        Assert.False(failed.Success);
        Assert.True(recovered.Success, recovered.Error);
        Assert.True(quiet.Success, quiet.Error);
        Assert.Equal(2, cache.PriceCalls);
        Assert.Equal(2, state.SetCalls);
    }

    [Fact]
    public void PriceChangeFingerprint_WatchesPriceInputsWithoutJoiningProducts() {
        string sql = ProductSyncRepository.PriceChangeFingerprintSql;

        foreach (string table in new[] { "ProductPricing", "ProductProductGroup", "PricingProductGroupDiscount", "ProductGroupDiscount" }) {
            Assert.Contains($"FROM {table} WHERE Updated > @Since", sql, StringComparison.Ordinal);
            Assert.Contains($"FROM {table} WHERE Created > @Since", sql, StringComparison.Ordinal);
        }
        Assert.Contains("FROM Pricing pr", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("JOIN", sql, StringComparison.Ordinal);
    }

    private static TestSearchSyncStateStore SyncedState(TestProductSyncRepository repository) => new() {
        Watermark = DateTime.UtcNow.AddMinutes(-1),
        SourceFingerprint = repository.Fingerprint,
        RetailSignature = repository.RetailSignature
    };
}
