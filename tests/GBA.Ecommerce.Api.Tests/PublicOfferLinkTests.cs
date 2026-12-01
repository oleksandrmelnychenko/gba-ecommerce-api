using System.Data;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities.Agreements;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Entities.Products;
using GBA.Domain.Entities.Sales;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Products.Contracts;
using GBA.Domain.Repositories.Sales.Contracts;
using GBA.Domain.Repositories.Users.Contracts;
using GBA.Services.Infrastructure.Checkout;
using GBA.Services.Services.Clients.Contracts;
using GBA.Services.Services.Offers;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class PublicOfferLinkTests {
    [Fact]
    public async Task A_live_offer_is_returned_by_its_link_and_stamped_as_viewed() {
        ClientShoppingCart offer = Cart(isOffer: true, deleted: false);
        Mock<IClientShoppingCartRepository> carts = Carts(offer);

        ClientShoppingCart result = await Service(carts).GetOfferForPublicLink(offer.NetUid);

        Assert.Same(offer, result);
        Assert.Equal(20m, result.TotalAmount);
        carts.Verify(repository => repository.SetViewedByNetId(offer.NetUid), Times.Once);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_cart_that_is_not_a_live_offer_is_not_readable_by_link_and_is_never_stamped(
        bool isOffer,
        bool deleted) {
        ClientShoppingCart cart = Cart(isOffer, deleted);
        Mock<IClientShoppingCartRepository> carts = Carts(cart);

        await Assert.ThrowsAnyAsync<Exception>(() => Service(carts).GetOfferForPublicLink(cart.NetUid));

        carts.Verify(repository => repository.SetViewedByNetId(It.IsAny<Guid>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_cart_that_is_not_a_live_offer_is_not_shown_as_an_offer_to_its_own_client(
        bool isOffer,
        bool deleted) {
        ClientShoppingCart cart = Cart(isOffer, deleted);
        Mock<IClientShoppingCartRepository> carts = Carts(cart);

        await Assert.ThrowsAnyAsync<Exception>(() => Service(carts).GetOfferByNetId(cart.NetUid, Guid.NewGuid()));

        carts.Verify(repository => repository.SetViewedByNetId(It.IsAny<Guid>()), Times.Never);
    }

    private static ClientShoppingCart Cart(bool isOffer, bool deleted) {
        ClientShoppingCart cart = new() {
            NetUid = Guid.NewGuid(),
            IsOffer = isOffer,
            Deleted = deleted,
            ValidUntil = DateTime.Now.Date.AddDays(3),
            ClientAgreement = new ClientAgreement {
                NetUid = Guid.NewGuid(),
                Agreement = new Agreement()
            }
        };
        cart.OrderItems.Add(new OrderItem {
            Qty = 2,
            Product = new Product { CurrentPrice = 10m, CurrentLocalPrice = 400m }
        });

        return cart;
    }

    private static Mock<IClientShoppingCartRepository> Carts(ClientShoppingCart cart) {
        Mock<IClientShoppingCartRepository> carts = new();
        carts.Setup(repository => repository.GetByNetId(cart.NetUid)).Returns(cart);

        return carts;
    }

    private static OfferService Service(Mock<IClientShoppingCartRepository> carts) {
        Mock<IDbConnection> connection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory.Setup(factory => factory.NewSqlConnection()).Returns(connection.Object);
        Mock<IClientRepositoriesFactory> clients = new();
        clients
            .Setup(factory => factory.NewClientShoppingCartRepository(connection.Object))
            .Returns(carts.Object);
        Mock<IClientResourceAccessService> access = new();
        access
            .Setup(service => service.CanAccessClientOrAgreement(It.IsAny<Guid>(), It.IsAny<Guid>()))
            .Returns(true);

        return new OfferService(
            clients.Object,
            Mock.Of<ISaleRepositoriesFactory>(),
            Mock.Of<IProductRepositoriesFactory>(),
            Mock.Of<IUserRepositoriesFactory>(),
            connectionFactory.Object,
            Mock.Of<IHttpClientFactory>(),
            access.Object,
            Mock.Of<ICheckoutExecutor>());
    }
}
