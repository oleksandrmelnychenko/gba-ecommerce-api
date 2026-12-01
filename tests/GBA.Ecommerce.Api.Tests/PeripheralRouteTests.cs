using System.Net;
using System.Text.Json;
using GBA.Domain.Entities.Clients;
using GBA.Services.Services.Clients.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class PeripheralRouteTests {
    [Fact]
    public async Task The_guest_basket_check_returns_the_basket_and_the_notice_the_storefront_reads() {
        Guid netId = Guid.NewGuid();
        Mock<IClientService> clients = new();
        clients
            .Setup(service => service.GetRetailClientByNetIdCheckOrderItems(netId))
            .ReturnsAsync((
                new RetailClient {
                    NetUid = netId,
                    Name = "Guest Buyer",
                    PhoneNumber = "+380501234567",
                    ShoppingCartJson = "[]"
                },
                "Продукт MISSING відсутній на складі;"));
        await using ShopPipelineHost host = await ShopPipelineHost.StartAsync(services =>
            services.AddScoped(_ => clients.Object));

        using HttpResponseMessage response = await host.SendAsync(
            HttpMethod.Get,
            $"/api/v1/uk/retail/clients/get/order/item?netId={netId}");

        string payload = await response.Content.ReadAsStringAsync();
        using JsonDocument document = JsonDocument.Parse(payload);
        JsonElement body = document.RootElement.GetProperty("Body");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Продукт MISSING відсутній на складі;", body.GetProperty("Item2").GetString());
        Assert.Equal(netId, body.GetProperty("Item1").GetProperty("NetUid").GetGuid());
        Assert.Equal("[]", body.GetProperty("Item1").GetProperty("ShoppingCartJson").GetString());
        Assert.DoesNotContain("Guest Buyer", payload, StringComparison.Ordinal);
        Assert.DoesNotContain("380501234567", payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_shop_has_no_geolocation_route() {
        await using ShopPipelineHost host = await ShopPipelineHost.StartAsync();

        Assert.DoesNotContain(
            host.Endpoints,
            endpoint => endpoint.RoutePattern.RawText!.Contains("geolocations", StringComparison.OrdinalIgnoreCase));
    }
}
