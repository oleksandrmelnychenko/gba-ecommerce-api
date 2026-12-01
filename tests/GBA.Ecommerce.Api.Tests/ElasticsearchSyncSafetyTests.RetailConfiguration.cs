using System.Text.Json;
using GBA.Common.ResponseBuilder.Contracts;
using GBA.Ecommerce.Controllers;
using GBA.Ecommerce.HealthChecks;
using GBA.Search.Configuration;
using GBA.Search.Elasticsearch;
using GBA.Search.Sync;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed partial class ElasticsearchSyncSafetyTests {
    [Fact]
    public async Task IncrementalSync_NoRetailConfiguration_MarksProductsWithSellableStockAvailable() {
        TestProductSyncRepository repository = new() {
            RetailSignature = ProductSyncRepository.MissingRetailConfigurationSignature,
            GetChangedProductIds = _ => Task.FromResult(new List<long> { 42, 43 }),
            GetProductsByIds = ids => Task.FromResult(ids.Select(id => {
                ProductSyncData product = CreateProduct(id);
                product.AvailableQty = id == 42 ? 5 : 0;
                return product;
            }).ToList())
        };
        SuccessfulElasticsearchHandler handler = new();
        TestSearchSyncStateStore state = new() {
            Watermark = DateTime.UtcNow.AddMinutes(-1),
            SourceFingerprint = repository.Fingerprint,
            RetailSignature = ProductSyncRepository.MissingRetailConfigurationSignature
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
        Dictionary<long, bool> available = AvailabilityById(handler.BulkBodies);
        Assert.True(available[42]);
        Assert.False(available[43]);
    }

    [Fact]
    public async Task IncrementalSync_ResolvedRetailConfiguration_KeepsAvailabilityOnTheRetailStorage() {
        TestProductSyncRepository repository = new() {
            GetChangedProductIds = _ => Task.FromResult(new List<long> { 42, 43 }),
            GetProductsByIds = ids => Task.FromResult(ids.Select(id => {
                ProductSyncData product = CreateProduct(id);
                product.HasRetailConfiguration = true;
                product.AvailableQty = 5;
                product.AvailableQtyUk = id == 43 ? 2 : 0;
                return product;
            }).ToList())
        };
        SuccessfulElasticsearchHandler handler = new();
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
        Dictionary<long, bool> available = AvailabilityById(handler.BulkBodies);
        Assert.False(available[42]);
        Assert.True(available[43]);
    }

    [Fact]
    public async Task SearchIndexHealthCheck_NoRetailConfiguration_IsDegraded() {
        SearchSyncHealthProbe probe = new(
            new TestElasticsearchIndexService(),
            new TestSearchSyncStateStore {
                Watermark = DateTime.UtcNow,
                RetailSignature = ProductSyncRepository.MissingRetailConfigurationSignature
            },
            Options.Create(new SyncSettings { LagWarningSeconds = 60 }),
            ProbeOptions,
            new CollectingLogger<SearchSyncHealthProbe>());
        SearchIndexHealthCheck healthCheck = new(probe);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(
            new HealthCheckContext());

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Contains("retail configuration is missing", result.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(true, result.Data["retailConfigurationMissing"]);
        Assert.Equal(true, result.Data["ready"]);
    }

    [Fact]
    public async Task SearchIndexHealthCheck_ResolvedRetailConfiguration_StaysHealthy() {
        SearchSyncHealthProbe probe = new(
            new TestElasticsearchIndexService(),
            new TestSearchSyncStateStore {
                Watermark = DateTime.UtcNow,
                RetailSignature = "retail-a"
            },
            Options.Create(new SyncSettings { LagWarningSeconds = 60 }),
            ProbeOptions,
            new CollectingLogger<SearchSyncHealthProbe>());
        SearchIndexHealthCheck healthCheck = new(probe);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(
            new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal(false, result.Data["retailConfigurationMissing"]);
    }

    [Fact]
    public async Task ElasticsearchHealth_NoRetailConfiguration_StaysReadyAndCarriesTheFlag() {
        TestElasticsearchIndexService indexService = new();
        SearchSyncHealthProbe probe = new(
            indexService,
            new TestSearchSyncStateStore {
                Watermark = DateTime.UtcNow,
                RetailSignature = ProductSyncRepository.MissingRetailConfigurationSignature
            },
            Options.Create(new SyncSettings { LagWarningSeconds = 60 }),
            ProbeOptions,
            new CollectingLogger<SearchSyncHealthProbe>());
        ElasticsearchController controller = CreateController(
            indexService,
            Mock.Of<IElasticsearchSyncService>(),
            probe);

        OkObjectResult result = Assert.IsType<OkObjectResult>(
            await controller.HealthAsync(CancellationToken.None));
        IWebResponse envelope = Assert.IsAssignableFrom<IWebResponse>(result.Value);
        using JsonDocument body = JsonDocument.Parse(JsonSerializer.Serialize(
            envelope.Body,
            new JsonSerializerOptions { PropertyNamingPolicy = null }));

        Assert.Equal(StatusCodes.Status200OK, result.StatusCode);
        Assert.True(body.RootElement.GetProperty("healthy").GetBoolean());
        Assert.True(body.RootElement.GetProperty("ready").GetBoolean());
        Assert.True(body.RootElement.GetProperty("retailConfigurationMissing").GetBoolean());
        Assert.Contains(
            "retail configuration is missing",
            body.RootElement.GetProperty("warning").GetString(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IncrementalSync_MissingRetailConfiguration_LogsOneErrorWhileItPersists() {
        TestProductSyncRepository repository = new() {
            RetailSignature = ProductSyncRepository.MissingRetailConfigurationSignature
        };
        TestSearchSyncStateStore state = new() {
            Watermark = DateTime.UtcNow.AddMinutes(-1),
            SourceFingerprint = repository.Fingerprint,
            RetailSignature = ProductSyncRepository.MissingRetailConfigurationSignature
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
        (LogLevel _, string message) = Assert.Single(
            logger.Messages,
            entry => entry.Level == LogLevel.Error);
        Assert.Contains("retail configuration is missing", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IncrementalSync_ResolvedRetailConfiguration_LogsNoError() {
        TestProductSyncRepository repository = new();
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

        SyncResult result = await service.IncrementalSyncAsync();

        Assert.True(result.Success, result.Error);
        Assert.Equal(0, logger.Count(LogLevel.Error));
    }

    [Fact]
    public void LogThrottle_RepeatsOnlyAfterTheInterval() {
        LogThrottle throttle = new(TimeSpan.FromMinutes(30));
        DateTime start = new(2026, 12, 1, 16, 0, 0, DateTimeKind.Utc);

        Assert.True(throttle.ShouldLog(start));
        Assert.False(throttle.ShouldLog(start.AddMinutes(1)));
        Assert.False(throttle.ShouldLog(start.AddMinutes(29)));
        Assert.True(throttle.ShouldLog(start.AddMinutes(30)));
        Assert.False(throttle.ShouldLog(start.AddMinutes(31)));

        throttle.Reset();

        Assert.True(throttle.ShouldLog(start.AddMinutes(32)));
    }

    [Fact]
    public void RetailConfigurationSignature_IsNullWhenNoRetailChainResolves() {
        string sql = ProductSyncRepository.RetailConfigurationSignatureSql;

        Assert.Contains("CASE WHEN EXISTS (SELECT 1 FROM RetailConfiguration)", sql, StringComparison.Ordinal);
        Assert.Equal(
            ProductSyncRepository.MissingRetailConfigurationSignature,
            ProductSyncRepository.ToRetailConfigurationSignature(null));
        Assert.Equal("ABC", ProductSyncRepository.ToRetailConfigurationSignature("ABC"));
    }

    private static Dictionary<long, bool> AvailabilityById(IEnumerable<string> bulkBodies) {
        Dictionary<long, bool> available = new();
        foreach (string body in bulkBodies) {
            foreach (string line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
                using JsonDocument document = JsonDocument.Parse(line);
                JsonElement source = document.RootElement.TryGetProperty("doc", out JsonElement partial)
                    ? partial
                    : document.RootElement;
                if (source.TryGetProperty("id", out JsonElement id)
                    && source.TryGetProperty("available", out JsonElement flag)) {
                    available[id.GetInt64()] = flag.GetBoolean();
                }
            }
        }

        return available;
    }
}
