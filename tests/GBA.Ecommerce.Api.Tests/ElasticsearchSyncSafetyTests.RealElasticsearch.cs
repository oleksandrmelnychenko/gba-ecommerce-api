using GBA.Search.Configuration;
using GBA.Search.Elasticsearch;
using GBA.Search.Sync;
using Microsoft.Extensions.Options;

namespace GBA.Ecommerce.Api.Tests;

public sealed partial class ElasticsearchSyncSafetyTests {
    [ElasticsearchFact]
    public async Task RealElasticsearch_RebuildThenIncrementalSync_WritesOnlyRealChanges() {
        await using RealElasticsearch elasticsearch = new();
        List<ProductSyncData> products = [CreateProduct(1), CreateProduct(2), CreateProduct(3)];
        TestProductSyncRepository repository = new() {
            AllProducts = products,
            LiveIds = [1, 2, 3],
            GetProductsByIds = ids => Task.FromResult(products.Where(product => ids.Contains(product.Id)).ToList())
        };
        TestSearchCacheInvalidator cache = new();
        ElasticsearchSyncService service = elasticsearch.CreateSyncService(repository, cache);

        SyncResult rebuild = await service.FullRebuildAsync();

        Assert.True(rebuild.Success, rebuild.Error);
        Assert.Equal(3, rebuild.DocumentsIndexed);
        Assert.Equal(3, await elasticsearch.Index.CountDocumentsAsync());
        Assert.Equal(
            ElasticsearchIndexService.IndexSchemaVersion,
            await elasticsearch.Index.GetIndexSchemaVersionAsync());

        products[1].AvailableQty = 9;
        products.RemoveAt(2);
        repository.LiveIds = [1, 2];
        repository.GetChangedProductIds = _ => Task.FromResult(new List<long> { 1, 2 });
        repository.GetDeletedProductIds = _ => Task.FromResult(new List<long> { 3 });

        SyncResult changed = await service.IncrementalSyncAsync();
        SyncResult repeated = await service.IncrementalSyncAsync();

        Assert.True(changed.Success, changed.Error);
        Assert.Equal(1, changed.DocumentsIndexed);
        Assert.Equal(1, changed.DocumentsDeleted);
        Assert.True(repeated.Success, repeated.Error);
        Assert.Equal(0, repeated.DocumentsIndexed);
        Assert.Equal(0, repeated.DocumentsDeleted);
        Assert.Equal(2, await elasticsearch.Index.CountDocumentsAsync());
        Assert.Equal(2, cache.Calls);
    }

    private sealed class RealElasticsearch : IAsyncDisposable {
        private readonly HttpClient _http = new() {
            BaseAddress = new Uri(Environment.GetEnvironmentVariable(ElasticsearchFactAttribute.UrlVariable)!.TrimEnd('/') + "/")
        };
        private readonly ElasticsearchSettings _settings = new() {
            IndexName = "w2test" + Guid.NewGuid().ToString("N")[..10],
            MaxRetries = 0
        };

        public RealElasticsearch() {
            Index = new ElasticsearchIndexService(
                _http,
                Options.Create(_settings),
                new CollectingLogger<ElasticsearchIndexService>());
            State = new SearchSyncStateStore(
                _http,
                Options.Create(_settings),
                new CollectingLogger<SearchSyncStateStore>());
        }

        public ElasticsearchIndexService Index { get; }
        public SearchSyncStateStore State { get; }
        public string Alias => _settings.IndexName;
        public HttpClient Http => _http;
        public CollectingLogger<ElasticsearchSyncService> Log { get; } = new();

        public ElasticsearchSyncService CreateSyncService(
            TestProductSyncRepository repository,
            TestSearchCacheInvalidator cache) => new(
            _http,
            Options.Create(_settings),
            Options.Create(new SyncSettings { BatchSize = 2, LagWarningSeconds = 60 }),
            repository,
            Index,
            State,
            cache,
            cache,
            Log);

        public async ValueTask DisposeAsync() {
            await _http.DeleteAsync($"{Alias}_*");
            _http.Dispose();
        }
    }
}

public sealed class ElasticsearchFactAttribute : FactAttribute {
    public const string UrlVariable = "ECOM_TEST_ELASTICSEARCH_URL";

    public ElasticsearchFactAttribute() {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(UrlVariable)))
            Skip = "A disposable Elasticsearch node is required for the real index tests.";
    }
}
