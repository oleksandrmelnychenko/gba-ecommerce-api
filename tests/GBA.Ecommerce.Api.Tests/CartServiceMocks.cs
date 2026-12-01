using System.Data;
using GBA.Common.Search;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities;
using GBA.Domain.Entities.Agreements;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Repositories.Agreements.Contracts;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Currencies.Contracts;
using GBA.Domain.Repositories.ExchangeRates.Contracts;
using GBA.Domain.Repositories.Pricings.Contracts;
using GBA.Domain.Repositories.Products.Contracts;
using GBA.Domain.Repositories.Sales.Contracts;
using GBA.Domain.Repositories.Storages.Contracts;
using GBA.Services.Services.Clients;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

internal sealed class CartServiceMocks {
    public CartServiceMocks(bool withAgreement = true) {
        Agreements
            .Setup(repository => repository.GetSelectedByClientNetId(ActorNetId))
            .Returns(withAgreement ? Agreement : null!);
        Agreements
            .Setup(repository => repository.GetSelectedByClientNotSelectedNetId(ActorNetId))
            .Returns((ClientAgreement)null!);
        Workplaces
            .Setup(repository => repository.GetByNetId(ActorNetId))
            .Returns((Workplace)null!);
    }

    public Guid ActorNetId { get; } = Guid.NewGuid();

    public ClientAgreement Agreement { get; } = new() {
        Id = 5,
        NetUid = Guid.NewGuid(),
        Agreement = new Agreement {
            CurrencyId = 11,
            OrganizationId = 22,
            Organization = new Organization { Id = 22 }
        }
    };

    public Mock<IDbConnection> Connection { get; } = new();

    public Mock<IClientAgreementRepository> Agreements { get; } = new();

    public Mock<IWorkplaceRepository> Workplaces { get; } = new();

    public Mock<IShoppingCartStockRepository> Stock { get; } = new();

    public Mock<IClientShoppingCartRepository> Carts { get; } = new();

    public Mock<IGetSingleProductRepository> Products { get; } = new();

    public ClientShoppingCartService Service() {
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory.Setup(factory => factory.NewSqlConnection()).Returns(Connection.Object);

        Mock<IClientRepositoriesFactory> clients = new();
        clients.Setup(factory => factory.NewClientAgreementRepository(Connection.Object)).Returns(Agreements.Object);
        clients.Setup(factory => factory.NewWorkplaceRepository(Connection.Object)).Returns(Workplaces.Object);
        clients.Setup(factory => factory.NewShoppingCartStockRepository(Connection.Object)).Returns(Stock.Object);
        clients.Setup(factory => factory.NewClientShoppingCartRepository(Connection.Object)).Returns(Carts.Object);

        Mock<IProductRepositoriesFactory> products = new();
        products.Setup(factory => factory.NewGetSingleProductRepository(Connection.Object)).Returns(Products.Object);

        return new ClientShoppingCartService(
            clients.Object,
            Mock.Of<ISaleRepositoriesFactory>(),
            products.Object,
            Mock.Of<IStorageRepositoryFactory>(),
            Mock.Of<IPricingRepositoriesFactory>(),
            Mock.Of<IExchangeRateRepositoriesFactory>(),
            Mock.Of<ICurrencyRepositoriesFactory>(),
            connectionFactory.Object,
            Mock.Of<IAgreementRepositoriesFactory>(),
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<ISearchReindexSignal>());
    }
}
