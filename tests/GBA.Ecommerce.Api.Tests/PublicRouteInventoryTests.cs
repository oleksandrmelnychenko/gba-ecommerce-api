using System.Net;
using System.Text;
using GBA.Services.Services.Regions.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class PublicRouteInventoryTests {
    private static readonly string[] PublicRoutes = [
        "GET api/v1/{culture}/car/brands/all",
        "GET api/v1/{culture}/elasticsearch/health",
        "GET api/v1/{culture}/elasticsearch/search",
        "GET api/v1/{culture}/exchangerates/get/current",
        "GET api/v1/{culture}/offers/public/get",
        "GET api/v1/{culture}/products/get",
        "GET api/v1/{culture}/products/get/analogues",
        "GET api/v1/{culture}/products/get/components",
        "GET api/v1/{culture}/products/get/slug",
        "GET api/v1/{culture}/products/search",
        "GET api/v1/{culture}/products/seo/index",
        "GET api/v1/{culture}/products/vendorcodes/all",
        "GET api/v1/{culture}/regions/all",
        "GET api/v1/{culture}/regions/ecommerce/all",
        "GET api/v1/{culture}/retail/clients/get",
        "GET api/v1/{culture}/retail/clients/get/order/item",
        "GET api/v1/{culture}/seo/info/all",
        "GET api/v1/{culture}/seo/info/all/locale",
        "GET api/v1/{culture}/transporters/all/type",
        "GET api/v1/{culture}/transporters/types/all",
        "GET api/v1/{culture}/usermanagement/check/email",
        "POST api/v1/{culture}/orders/calculate",
        "POST api/v1/{culture}/orders/new/quick/invoice",
        "POST api/v1/{culture}/orders/payment/upload",
        "POST api/v1/{culture}/retail/clients/new",
        "POST api/v1/{culture}/usermanagement/signup",
        "POST api/v1/{culture}/usermanagement/token",
        "POST api/v1/{culture}/usermanagement/token/logout",
        "POST api/v1/{culture}/usermanagement/token/refresh"
    ];

    [Fact]
    public async Task Only_the_listed_routes_are_declared_public() {
        await using ShopPipelineHost host = await ShopPipelineHost.StartAsync();

        string[] declaredPublic = ControllerRoutes(host)
            .Where(route => route.Endpoint.Metadata.GetMetadata<IAllowAnonymous>() != null)
            .Select(route => route.Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(PublicRoutes.OrderBy(name => name, StringComparer.Ordinal).ToArray(), declaredPublic);
    }

    [Fact]
    public async Task Every_route_outside_the_public_list_answers_401_without_a_session() {
        await using ShopPipelineHost host = await ShopPipelineHost.StartAsync();
        List<string> open = new();
        List<string> closed = new();

        foreach ((string name, RouteEndpoint _) in ControllerRoutes(host)
                     .DistinctBy(route => route.Name)
                     .OrderBy(route => route.Name, StringComparer.Ordinal)) {
            using HttpResponseMessage response = await SendAsync(host, name);
            bool isPublic = PublicRoutes.Contains(name, StringComparer.Ordinal);

            if (!isPublic && response.StatusCode != HttpStatusCode.Unauthorized) open.Add($"{name} -> {(int)response.StatusCode}");
            if (isPublic && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                closed.Add($"{name} -> {(int)response.StatusCode}");
        }

        Assert.Empty(open);
        Assert.Empty(closed);
    }

    [Fact]
    public async Task A_public_lookup_is_served_without_a_session() {
        Mock<IRegionService> regions = new();
        regions.Setup(service => service.GetAllRegions()).ReturnsAsync([]);
        await using ShopPipelineHost host = await ShopPipelineHost.StartAsync(services =>
            services.AddScoped(_ => regions.Object));

        using HttpResponseMessage response = await host.SendAsync(HttpMethod.Get, "/api/v1/uk/regions/all");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Health_the_storefront_hub_and_shop_documents_stay_public_and_unknown_paths_do_not() {
        await using ShopPipelineHost host = await ShopPipelineHost.StartAsync();

        using HttpResponseMessage health = await host.SendAsync(HttpMethod.Get, "/health");
        using HttpResponseMessage negotiate = await host.SendAsync(
            HttpMethod.Post,
            "/hubs/storefront/negotiate?negotiateVersion=1",
            content: new StringContent(string.Empty));
        using HttpResponseMessage document = await host.SendAsync(
            HttpMethod.Get,
            $"/documents/{ShopPipelineHost.DocumentName}");
        using HttpResponseMessage unknown = await host.SendAsync(HttpMethod.Get, "/api/v1/uk/not/a/route");

        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(HttpStatusCode.OK, negotiate.StatusCode);
        Assert.Equal(HttpStatusCode.OK, document.StatusCode);
        Assert.Equal("document", await document.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
    }

    [Fact]
    public async Task A_signed_in_customer_still_reaches_a_customer_route() {
        await using ShopPipelineHost host = await ShopPipelineHost.StartAsync();

        using HttpResponseMessage response = await host.SendAsync(
            HttpMethod.Get,
            "/api/v1/uk/clients/shoppingcart/items/all",
            ShopPipelineHost.CustomerToken());

        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static IEnumerable<(string Name, RouteEndpoint Endpoint)> ControllerRoutes(ShopPipelineHost host) {
        foreach (RouteEndpoint endpoint in host.Endpoints) {
            if (endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() == null) continue;

            IReadOnlyList<string> methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods
                                            ?? Array.Empty<string>();
            foreach (string method in methods)
                yield return ($"{method} {endpoint.RoutePattern.RawText}", endpoint);
        }
    }

    private static Task<HttpResponseMessage> SendAsync(ShopPipelineHost host, string routeName) {
        string[] parts = routeName.Split(' ', 2);
        HttpMethod method = new(parts[0]);
        string path = "/" + parts[1].Replace("{culture}", "uk", StringComparison.Ordinal);

        return host.SendAsync(
            method,
            path,
            content: method == HttpMethod.Get || method == HttpMethod.Delete
                ? null
                : new StringContent("{}", Encoding.UTF8, "application/json"));
    }
}
