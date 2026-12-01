using System.Text.Json;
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

    [ElasticsearchFact]
    public async Task RealElasticsearch_NewIndexLayout_IsOneExplicitSegmentThatServesEveryQueryShape() {
        await using RealElasticsearch elasticsearch = new();
        ProductSyncData lamp = CreateProduct(1);
        lamp.NameUA = "Лампа H7 24V";
        lamp.SearchNameUA = "лампаh724v";
        lamp.VendorCode = "H7 24V";
        lamp.SearchVendorCode = "H724V";
        ProductSyncData shock = CreateProduct(2);
        shock.NameUA = "Амортизатор кабіни";
        shock.SearchNameUA = "амортизаторкабіни";
        shock.VendorCode = "SEM18487";
        shock.SearchVendorCode = "SEM18487";
        shock.MainOriginalNumber = "06A115561B";
        ProductSyncData washer = CreateProduct(3);
        washer.NameUA = "Шайба";
        washer.SearchNameUA = "шайба";
        washer.Size = "d=45";
        washer.VendorCode = "06A115561";
        washer.SearchVendorCode = "06A115561";
        ProductSyncData bolt = CreateProduct(4);
        bolt.NameUA = "Болт";
        bolt.SearchNameUA = "болт";
        bolt.Size = "M8x20";
        bolt.Image = new string('i', 40000);
        ProductSyncData poison = CreateProduct(5);
        poison.SearchVendorCode = new string('x', 40000);
        TestProductSyncRepository repository = new() {
            AllProducts = [lamp, shock, washer, bolt, poison],
            LiveIds = [1, 2, 3, 4, 5]
        };
        ElasticsearchSyncService sync = elasticsearch.CreateSyncService(repository, new TestSearchCacheInvalidator());

        SyncResult first = await sync.FullRebuildAsync();
        SyncResult second = await sync.FullRebuildAsync();

        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        Assert.Equal(4, second.DocumentsIndexed);
        Assert.Equal(4, await elasticsearch.Index.CountDocumentsAsync());
        Assert.Equal(2, elasticsearch.Log.Count(Microsoft.Extensions.Logging.LogLevel.Error));
        using JsonDocument mapping = JsonDocument.Parse(await elasticsearch.Http.GetStringAsync($"{elasticsearch.Alias}/_mapping"));
        JsonProperty liveIndex = Assert.Single(mapping.RootElement.EnumerateObject());
        Assert.Equal("false", liveIndex.Value.GetProperty("mappings").GetProperty("dynamic").GetString());
        using JsonDocument segments = JsonDocument.Parse(await elasticsearch.Http.GetStringAsync(
            $"{elasticsearch.Alias}/_stats/segments?filter_path=_all.primaries.segments.count"));
        Assert.Equal(1, segments.RootElement.GetProperty("_all").GetProperty("primaries").GetProperty("segments").GetProperty("count").GetInt32());
        using JsonDocument generations = JsonDocument.Parse(await elasticsearch.Http.GetStringAsync(
            $"_cat/indices/{elasticsearch.Alias}_2*?h=index&format=json"));
        Assert.Equal(liveIndex.Name, Assert.Single(generations.RootElement.EnumerateArray()).GetProperty("index").GetString());

        ElasticsearchProductSearchService search = elasticsearch.CreateSearchService();
        Assert.Equal([2], (await search.SearchAsync("амортизатори")).ProductIds);
        Assert.Equal([1], (await search.SearchAsync("лампа h7")).ProductIds);
        Assert.Equal([2, 3], (await search.SearchAsync("06A115561B/06A115561")).ProductIds.Order());
        Assert.Equal([3], (await search.SearchAsync("шайба d=45")).ProductIds);
        Assert.Equal([4], (await search.SearchAsync("M8")).ProductIds);
        Assert.Equal([4], (await search.SearchAsync("болт M8")).ProductIds);
        GBA.Search.Models.ProductSearchResult fuzzy = await search.SearchAsync("амартизатор");
        Assert.Equal([2], fuzzy.ProductIds);
        Assert.True(fuzzy.IsFallback);
        Assert.Empty((await search.SearchAsync("насос")).ProductIds);
    }

    [ElasticsearchFact]
    public async Task RealElasticsearch_LegacyStateDocuments_AreRemovedAndTheWatermarkStays() {
        await using RealElasticsearch elasticsearch = new();
        string stateIndex = elasticsearch.Alias + "_sync_state";
        DateTime watermark = new(2026, 12, 1, 3, 7, 0, DateTimeKind.Utc);
        await elasticsearch.State.SetWatermarkAsync(watermark);
        foreach (string id in new[] { "generation-control", "_probe" }) {
            (await elasticsearch.Http.PutAsync(
                $"{stateIndex}/_doc/{id}",
                new StringContent("{\"activeIndex\":\"gone\"}", System.Text.Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
        }

        await elasticsearch.State.DeleteLegacyDocumentsAsync();
        await elasticsearch.State.DeleteLegacyDocumentsAsync();

        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await elasticsearch.Http.GetAsync($"{stateIndex}/_doc/generation-control")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await elasticsearch.Http.GetAsync($"{stateIndex}/_doc/_probe")).StatusCode);
        Assert.Equal(watermark, await elasticsearch.State.GetWatermarkAsync());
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

        public ElasticsearchProductSearchService CreateSearchService() => new(
            _http,
            Options.Create(_settings),
            new GBA.Search.Text.SearchTextProcessor(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ElasticsearchProductSearchService>.Instance);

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
