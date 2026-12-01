using System.Net;
using System.Text;
using System.Text.Json;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Entities.Sales;
using GBA.Domain.EntityHelpers.ProductAvailabilityModels;
using GBA.Services.Infrastructure.Checkout;
using GBA.Services.Services.Clients.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class CartWriteConflictTests {
    [Fact]
    public async Task A_cart_write_whose_reservations_do_not_reconcile_is_refused_as_a_conflict() {
        CartServiceMocks mocks = new();
        mocks.Carts
            .Setup(repository => repository.GetByClientAgreementNetId(mocks.Agreement.NetUid, false, null))
            .Returns(new ClientShoppingCart { Id = 7 });
        mocks.Stock
            .Setup(repository => repository.TryLockCart(7))
            .Throws(new StockReservationMismatchException(Array.Empty<StockReservationMismatch>()));

        CheckoutConflictException conflict = await Assert.ThrowsAsync<CheckoutConflictException>(() =>
            mocks.Service().DeleteAllItemsFromShoppingCartByClientNetId(mocks.ActorNetId, false));

        Assert.Equal(CheckoutFailureDetails.ReservationConflict, conflict.Code);
        Assert.DoesNotContain("Резерви не узгоджені", conflict.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CheckoutConflictException.StockBusyMessage, "checkout_concurrency_conflict", true)]
    [InlineData(CheckoutConflictException.CartReservationConflictMessage, "checkout_reservation_conflict", false)]
    public async Task A_cart_route_answers_a_conflict_with_409_and_the_typed_checkout_code(
        string message,
        string code,
        bool retryable) {
        Mock<IClientShoppingCartService> carts = new();
        carts
            .Setup(service => service.Add(
                It.IsAny<OrderItem>(),
                It.IsAny<Guid>(),
                It.IsAny<bool>(),
                It.IsAny<Guid?>()))
            .ThrowsAsync(new CheckoutConflictException(message));
        await using ShopPipelineHost host = await ShopPipelineHost.StartAsync(services =>
            services.AddScoped(_ => carts.Object));

        using HttpResponseMessage response = await host.SendAsync(
            HttpMethod.Post,
            "/api/v1/uk/clients/shoppingcart/items/new",
            ShopPipelineHost.CustomerToken(),
            content: new StringContent("{\"ProductId\":41,\"Qty\":1}", Encoding.UTF8, "application/json"));

        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement body = document.RootElement.GetProperty("Body");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(message, document.RootElement.GetProperty("Message").GetString());
        Assert.Equal(code, body.GetProperty("Code").GetString());
        Assert.Equal(retryable, body.GetProperty("Retryable").GetBoolean());
        Assert.False(body.GetProperty("OrderCreated").GetBoolean());
    }
}
