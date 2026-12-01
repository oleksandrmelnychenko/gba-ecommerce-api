using System.Net;
using System.Reflection;
using GBA.Ecommerce.Controllers;
using GBA.Search.Configuration;
using GBA.Search.Elasticsearch;
using GBA.Search.Models;
using GBA.Search.Sync;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GBA.Ecommerce.Api.Tests;

public sealed class SearchLeftoverTests {
    [Fact]
    public void Elasticsearch_controller_exposes_no_endpoint_that_addresses_the_alias_as_an_index() {
        string[] routes = typeof(ElasticsearchController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(method => method.GetCustomAttribute<RouteAttribute>()?.Template)
            .OfType<string>()
            .ToArray();

        Assert.DoesNotContain(routes, route => route.StartsWith("index/", StringComparison.Ordinal));
        Assert.Equal(
            ["health", "search", "search/debug", "sync/full", "sync/incremental"],
            routes.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Index_service_can_only_create_versioned_indices() {
        Assert.Null(typeof(IElasticsearchIndexService).GetMethod("CreateIndexAsync"));
        Assert.Null(typeof(IElasticsearchIndexService).GetMethod("DeleteIndexAsync"));
        Assert.NotNull(typeof(IElasticsearchIndexService).GetMethod("CreateVersionedIndexAsync"));
    }

    [Fact]
    public void Sync_settings_have_no_switch_that_nothing_reads() {
        Assert.Null(typeof(SyncSettings).GetProperty("UseAliasSwap"));
        Assert.DoesNotContain("UseAliasSwap", ReadSource("src/GBA.Ecommerce/appsettings.json"), StringComparison.Ordinal);
        Assert.Null(typeof(SyncSettings).Assembly.GetType("GBA.Search.Configuration.SearchTuningSettings"));
    }

    [Theory]
    [InlineData("SearchSize")]
    [InlineData("Synonyms")]
    [InlineData("NameStem")]
    [InlineData("NameUAStem")]
    [InlineData("DescriptionStem")]
    [InlineData("DescriptionUAStem")]
    [InlineData("FullText")]
    [InlineData("FullTextStem")]
    [InlineData("SynonymsStem")]
    [InlineData("Keywords")]
    public void Search_document_model_has_no_field_that_nothing_fills(string property) {
        Assert.Null(typeof(ProductSearchDocument).GetProperty(property));
        Assert.Null(typeof(ProductSyncData).GetProperty(property));
    }

    [Fact]
    public void Search_project_references_only_packages_it_uses() {
        string project = ReadSource("src/GBA.Search/GBA.Search.csproj");

        Assert.DoesNotContain("Polly", project, StringComparison.Ordinal);
        Assert.DoesNotContain("Lucene", project, StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_defines_no_output_cache_policy_that_no_action_uses() {
        string startup = ReadSource("src/GBA.Ecommerce/Startup.cs");

        Assert.DoesNotContain("AnonymousProductSearch", startup, StringComparison.Ordinal);
        Assert.Contains("ProductSeoIndex", startup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task State_store_removes_the_two_legacy_documents_and_tolerates_their_absence() {
        List<string> requests = [];
        HttpClient http = new(new RecordingHandler(request => {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return new HttpResponseMessage(
                request.RequestUri.AbsolutePath.EndsWith("/_probe", StringComparison.Ordinal)
                    ? HttpStatusCode.NotFound
                    : HttpStatusCode.OK) {
                Content = new StringContent("{}")
            };
        })) {
            BaseAddress = new Uri("http://elasticsearch/")
        };
        SearchSyncStateStore store = new(
            http,
            Options.Create(new ElasticsearchSettings { IndexName = "products" }),
            NullLogger<SearchSyncStateStore>.Instance);

        await store.DeleteLegacyDocumentsAsync();

        Assert.Equal(
            ["DELETE /products_sync_state/_doc/generation-control", "DELETE /products_sync_state/_doc/_probe"],
            requests);
    }

    private static string ReadSource(string relativePath) {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "src", "GBA.Search"))) {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, relativePath));
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
