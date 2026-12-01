using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using GBA.Search.Configuration;
using GBA.Search.Elasticsearch;
using GBA.Search.Sync;
using Microsoft.Extensions.Logging;

namespace GBA.Ecommerce.Api.Tests;

public sealed partial class ElasticsearchSyncSafetyTests {
    private static readonly string[] NgramFields = [
        "vendorCodeClean", "searchName", "searchNameUA", "searchDescription", "searchDescriptionUA",
        "mainOriginalNumberClean", "originalNumbersClean", "sizeClean"
    ];

    [Fact]
    public void IndexMapping_NgramSubfieldsCarryNoPositionsOrNorms() {
        using JsonDocument settings = JsonDocument.Parse(ElasticsearchIndexService.BuildIndexSettingsJson());
        JsonElement properties = settings.RootElement.GetProperty("mappings").GetProperty("properties");

        foreach (string field in NgramFields) {
            JsonElement ngram = properties.GetProperty(field).GetProperty("fields").GetProperty("ngram");
            Assert.Equal("ngram_analyzer", ngram.GetProperty("analyzer").GetString());
            Assert.Equal("docs", ngram.GetProperty("index_options").GetString());
            Assert.False(ngram.GetProperty("norms").GetBoolean());
        }
    }

    [Fact]
    public void IndexMapping_HasNoStemmedSubfieldsNobodyQueries() {
        string settings = ElasticsearchIndexService.BuildIndexSettingsJson();

        Assert.DoesNotContain("ukrainian", settings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("stemmer", settings, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IndexMapping_IsExplicitForEveryDocumentField() {
        using JsonDocument settings = JsonDocument.Parse(ElasticsearchIndexService.BuildIndexSettingsJson());
        JsonElement mappings = settings.RootElement.GetProperty("mappings");
        string[] mapped = mappings.GetProperty("properties").EnumerateObject().Select(property => property.Name).ToArray();
        string[] documentFields = typeof(ProductDocument).GetProperties()
            .Select(property => property.GetCustomAttribute<JsonPropertyNameAttribute>()!.Name)
            .ToArray();

        Assert.Equal(JsonValueKind.False, mappings.GetProperty("dynamic").ValueKind);
        Assert.Equal(documentFields.Order(StringComparer.Ordinal), mapped.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("image")]
    [InlineData("packingStandard")]
    [InlineData("orderStandard")]
    [InlineData("ucgfea")]
    [InlineData("volume")]
    [InlineData("originalNumbers")]
    public void IndexMapping_KeywordFieldsFedFromUnboundedColumnsIgnoreOversizedValues(string field) {
        using JsonDocument settings = JsonDocument.Parse(ElasticsearchIndexService.BuildIndexSettingsJson());
        JsonElement mapping = settings.RootElement.GetProperty("mappings").GetProperty("properties").GetProperty(field);

        Assert.Equal("keyword", mapping.GetProperty("type").GetString());
        Assert.Equal(8191, mapping.GetProperty("ignore_above").GetInt32());
    }

    [Fact]
    public void IndexSchemaVersion_IsBumpedSoDeployedIndexesRebuildThemselves() {
        using JsonDocument settings = JsonDocument.Parse(ElasticsearchIndexService.BuildIndexSettingsJson());

        Assert.NotEqual("products-v2-lookalike-fold", ElasticsearchIndexService.IndexSchemaVersion);
        Assert.Equal(
            ElasticsearchIndexService.IndexSchemaVersion,
            settings.RootElement.GetProperty("mappings").GetProperty("_meta").GetProperty("schemaVersion").GetString());
    }

    [Fact]
    public async Task FullRebuild_ForceMergesTheNewIndexBeforeTheAliasSwapAndKeepsOnlyTheLiveGeneration() {
        TestElasticsearchIndexService index = new();
        ElasticsearchSyncService service = CreateSyncService(
            new TestProductSyncRepository { AllProducts = [CreateProduct(1)] },
            new TestSearchSyncStateStore(),
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            index: index,
            syncSettings: new SyncSettings());

        SyncResult result = await service.FullRebuildAsync();

        Assert.True(result.Success, result.Error);
        Assert.Equal(
            ["create:products_test", "forcemerge:products_test", "swap:products_test", "cleanup:1"],
            index.Events);
    }

    [Fact]
    public async Task FullRebuild_ForceMergeThatDoesNotFinish_StillSwapsTheAlias() {
        TestElasticsearchIndexService index = new() { ForceMergeSucceeds = false };
        ElasticsearchSyncService service = CreateSyncService(
            new TestProductSyncRepository { AllProducts = [CreateProduct(1)] },
            new TestSearchSyncStateStore(),
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            index: index);

        SyncResult result = await service.FullRebuildAsync();

        Assert.True(result.Success, result.Error);
        Assert.Contains("swap:products_test", index.Events);
    }

    [Fact]
    public async Task FullRebuild_ForceMergeThatThrows_StillSwapsTheAliasAndKeepsTheNewIndex() {
        TestElasticsearchIndexService index = new() {
            ForceMergeError = new TaskCanceledException("The request timed out", new TimeoutException())
        };
        SuccessfulElasticsearchHandler handler = new();
        CollectingLogger<ElasticsearchSyncService> logger = new();
        ElasticsearchSyncService service = CreateSyncService(
            new TestProductSyncRepository { AllProducts = [CreateProduct(1)] },
            new TestSearchSyncStateStore(),
            new TestSearchCacheInvalidator(),
            logger,
            maxRetries: 0,
            handler,
            index);

        SyncResult result = await service.FullRebuildAsync();

        Assert.True(result.Success, result.Error);
        Assert.Equal(1, index.CreateCalls);
        Assert.Contains("swap:products_test", index.Events);
        Assert.DoesNotContain("DELETE /products_test", handler.Requests);
        Assert.Equal(1, logger.Count(LogLevel.Warning));
        Assert.Equal(0, logger.Count(LogLevel.Error));
    }

    [Fact]
    public async Task IncrementalSync_PoisonDocument_IsSkippedLoggedOnceAndTheRestIsIndexed() {
        List<ProductSyncData> products = [CreateProduct(42), CreateProduct(43), CreateProduct(44)];
        TestProductSyncRepository repository = new() {
            LiveIds = [42, 43, 44],
            GetChangedProductIds = _ => Task.FromResult(new List<long> { 42, 43, 44 }),
            GetProductsByIds = _ => Task.FromResult(products.ToList())
        };
        SuccessfulElasticsearchHandler handler = new();
        handler.Seed(43);
        handler.ItemErrors[43] = "illegal_argument_exception";
        TestSearchSyncStateStore state = SyncedState(repository);
        CollectingLogger<ElasticsearchSyncService> logger = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            state,
            new TestSearchCacheInvalidator(),
            logger,
            maxRetries: 0,
            handler,
            new TestElasticsearchIndexService { IndexedIds = [42, 43, 44] });

        SyncResult first = await service.IncrementalSyncAsync();
        SyncResult second = await service.IncrementalSyncAsync();

        Assert.True(first.Success, first.Error);
        Assert.Equal(2, first.DocumentsIndexed);
        Assert.True(second.Success, second.Error);
        Assert.Equal(0, second.DocumentsIndexed);
        Assert.Equal(2, state.SetCalls);
        (LogLevel _, string message) = Assert.Single(logger.Messages, entry => entry.Level == LogLevel.Error);
        Assert.Contains("43", message, StringComparison.Ordinal);
        Assert.Contains("illegal_argument_exception", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IncrementalSync_ItemRejectedOnce_IsRetriedOnItsOwnAndIndexed() {
        TestProductSyncRepository repository = new() {
            LiveIds = [42, 43],
            GetChangedProductIds = _ => Task.FromResult(new List<long> { 42, 43 }),
            GetProductsByIds = ids => Task.FromResult(ids.Select(CreateProduct).ToList())
        };
        SuccessfulElasticsearchHandler handler = new();
        handler.TransientItemErrors.Add(43);
        CollectingLogger<ElasticsearchSyncService> logger = new();
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            SyncedState(repository),
            new TestSearchCacheInvalidator(),
            logger,
            maxRetries: 0,
            handler,
            new TestElasticsearchIndexService { IndexedIds = [42, 43] });

        SyncResult result = await service.IncrementalSyncAsync();

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, result.DocumentsIndexed);
        Assert.Equal(2, handler.BulkCalls);
        Assert.Equal(0, logger.Count(LogLevel.Error));
    }

    [Fact]
    public async Task FullRebuild_PoisonDocument_IsSkippedAndTheRebuildCompletes() {
        TestElasticsearchIndexService index = new();
        SuccessfulElasticsearchHandler handler = new();
        handler.ItemErrors[2] = "document_parsing_exception";
        CollectingLogger<ElasticsearchSyncService> logger = new();
        ElasticsearchSyncService service = CreateSyncService(
            new TestProductSyncRepository { AllProducts = [CreateProduct(1), CreateProduct(2), CreateProduct(3)] },
            new TestSearchSyncStateStore(),
            new TestSearchCacheInvalidator(),
            logger,
            maxRetries: 0,
            handler,
            index);

        SyncResult result = await service.FullRebuildAsync();

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, result.DocumentsIndexed);
        Assert.Contains("swap:products_test", index.Events);
        Assert.Equal(1, logger.Count(LogLevel.Error));
    }

    [Fact]
    public async Task IncrementalSync_SkippedNewProduct_DoesNotRepeatTheMembershipScanEveryTick() {
        TestProductSyncRepository repository = new() {
            LiveIds = [10, 11, 12],
            GetProductsByIds = ids => Task.FromResult(ids.Select(CreateProduct).ToList())
        };
        TestElasticsearchIndexService index = new() { IndexedIds = [10, 11] };
        SuccessfulElasticsearchHandler handler = new();
        handler.ItemErrors[12] = "illegal_argument_exception";
        ElasticsearchSyncService service = CreateSyncService(
            repository,
            SyncedState(repository),
            new TestSearchCacheInvalidator(),
            new CollectingLogger<ElasticsearchSyncService>(),
            maxRetries: 0,
            handler,
            index);

        SyncResult first = await service.IncrementalSyncAsync();
        SyncResult second = await service.IncrementalSyncAsync();
        SyncResult third = await service.IncrementalSyncAsync();

        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        Assert.True(third.Success, third.Error);
        Assert.Equal(1, index.IdScanCalls);
        Assert.Equal(1, repository.LiveIdCalls);
    }
}
