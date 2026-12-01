using System.Net;
using GBA.Common.ResponseBuilder;
using GBA.Common.ResponseBuilder.Contracts;
using GBA.Domain.EntityHelpers;
using GBA.Ecommerce.Controllers;
using GBA.Search.Configuration;
using GBA.Search.Elasticsearch;
using GBA.Search.Models;
using GBA.Search.Services;
using GBA.Search.Sync;
using GBA.Services.Services.Clients.Contracts;
using GBA.Services.Services.Products;
using GBA.Services.Services.Products.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class SearchEndpointContractTests {
    [Theory]
    [InlineData(5001)]
    [InlineData(9990)]
    [InlineData(long.MaxValue)]
    public async Task Product_search_beyond_the_maximum_offset_returns_an_empty_page_without_searching(long offset) {
        Mock<IElasticsearchProductSearchService> search = new(MockBehavior.Strict);
        ProductsController controller = CreateProductsController(search.Object);

        IActionResult result = await controller.GetAllFromSearchAsync("амортизатор", 20, offset);

        OkObjectResult response = Assert.IsType<OkObjectResult>(result);
        IWebResponse body = Assert.IsAssignableFrom<IWebResponse>(response.Value);
        Assert.Empty(Assert.IsType<List<ProtectedSearchProduct>>(body.Body));
    }

    [Fact]
    public async Task Product_search_at_the_maximum_offset_still_searches_that_page() {
        Mock<IElasticsearchProductSearchService> search = new();
        search
            .Setup(service => service.SearchWithDocsAsync("амортизатор", "uk", 20, 5000, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProductSearchResultWithDocs.Empty);
        ProductsController controller = CreateProductsController(search.Object);

        await controller.GetAllFromSearchAsync("амортизатор", 20, 5000);

        search.Verify(
            service => service.SearchWithDocsAsync("амортизатор", "uk", 20, 5000, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Product_search_reports_a_search_backend_failure_as_503_with_retry_after() {
        Mock<IElasticsearchProductSearchService> search = new();
        search
            .Setup(service => service.SearchWithDocsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SearchBackendUnavailableException("Elasticsearch is unreachable."));
        ProductsController controller = CreateProductsController(search.Object);

        IActionResult result = await controller.GetAllFromSearchAsync("амортизатор", 20, 0);

        AssertUnavailable(result, controller);
    }

    [Fact]
    public async Task Id_search_reports_a_search_backend_failure_as_503_with_retry_after() {
        Mock<IElasticsearchProductSearchService> search = new();
        search
            .Setup(service => service.SearchAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SearchBackendUnavailableException("Elasticsearch rejected the search with HTTP 500."));
        ElasticsearchController controller = CreateElasticsearchController(search.Object);

        IActionResult result = await controller.SearchAsync("амортизатор");

        AssertUnavailable(result, controller);
    }

    [Fact]
    public async Task Id_search_beyond_the_maximum_offset_returns_an_empty_result_without_searching() {
        Mock<IElasticsearchProductSearchService> search = new(MockBehavior.Strict);
        ElasticsearchController controller = CreateElasticsearchController(search.Object);

        IActionResult result = await controller.SearchAsync("амортизатор", 20, 9990);

        OkObjectResult response = Assert.IsType<OkObjectResult>(result);
        IWebResponse body = Assert.IsAssignableFrom<IWebResponse>(response.Value);
        Assert.Empty(Assert.IsType<ProductSearchResult>(body.Body).ProductIds);
    }

    private static void AssertUnavailable(IActionResult result, ControllerBase controller) {
        ObjectResult response = Assert.IsType<ObjectResult>(result);
        IWebResponse envelope = Assert.IsAssignableFrom<IWebResponse>(response.Value);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, response.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, envelope.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(envelope.Message));
        Assert.Equal("5", controller.Response.Headers.RetryAfter.ToString());
    }

    private static ProductsController CreateProductsController(IElasticsearchProductSearchService search) =>
        WithHttpContext(new ProductsController(
            Mock.Of<IProductService>(),
            search,
            Mock.Of<IPriceCacheService>(),
            Mock.Of<IClientResourceAccessService>(),
            new ResponseFactory()));

    private static ElasticsearchController CreateElasticsearchController(IElasticsearchProductSearchService search) {
        IElasticsearchIndexService index = Mock.Of<IElasticsearchIndexService>();
        return WithHttpContext(new ElasticsearchController(
            index,
            Mock.Of<IElasticsearchSyncService>(),
            search,
            new SearchSyncHealthProbe(
                index,
                Mock.Of<ISearchSyncStateStore>(),
                Options.Create(new SyncSettings()),
                NullLogger<SearchSyncHealthProbe>.Instance),
            Mock.Of<IOutputCacheStore>(),
            new ResponseFactory()));
    }

    private static T WithHttpContext<T>(T controller)
        where T : ControllerBase {
        controller.ControllerContext = new ControllerContext {
            HttpContext = new DefaultHttpContext(),
            RouteData = new RouteData()
        };
        return controller;
    }
}
