using System;
using System.Data;
using System.Globalization;
using System.Net.Http;
using System.Threading.Tasks;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Entities.Products;
using GBA.Domain.Entities.Sales;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Sales.Contracts;
using GBA.Services.Services.Orders;
using Microsoft.Extensions.Logging;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class PreOrderServiceTests {
    [Fact]
    public async Task A_pre_order_is_stored_for_the_signed_in_client_whatever_owner_and_culture_the_caller_posts() {
        Guid actorNetId = Guid.NewGuid();
        CultureInfo.CurrentCulture = new CultureInfo("uk-UA");
        long? storedClientId = -1;
        string storedCulture = string.Empty;
        long storedProductId = -1;

        Mock<IDbConnection> connection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory
            .Setup(factory => factory.NewSqlConnection())
            .Returns(connection.Object);

        Mock<IClientRepository> clientRepository = new();
        clientRepository
            .Setup(repository => repository.GetByNetIdWithoutIncludes(actorNetId))
            .Returns(new Client { Id = 42 });
        Mock<IClientRepositoriesFactory> clientRepositoriesFactory = new();
        clientRepositoriesFactory
            .Setup(factory => factory.NewClientRepository(connection.Object))
            .Returns(clientRepository.Object);

        Mock<IPreOrderRepository> preOrderRepository = new();
        preOrderRepository
            .Setup(repository => repository.Add(It.IsAny<PreOrder>()))
            .Callback<PreOrder>(stored => {
                storedClientId = stored.ClientId;
                storedCulture = stored.Culture;
                storedProductId = stored.ProductId;
            })
            .Returns(7);
        preOrderRepository
            .Setup(repository => repository.GetById(7))
            .Returns(new PreOrder { Id = 7 });
        Mock<ISaleRepositoriesFactory> saleRepositoriesFactory = new();
        saleRepositoriesFactory
            .Setup(factory => factory.NewPreOrderRepository(connection.Object))
            .Returns(preOrderRepository.Object);

        PreOrderService service = new(
            connectionFactory.Object,
            saleRepositoriesFactory.Object,
            clientRepositoriesFactory.Object,
            Mock.Of<IHttpClientFactory>(),
            Mock.Of<ILogger<PreOrderService>>());

        PreOrder committed = await service.AddNewPreOrder(
            new PreOrder {
                Id = 0,
                ClientId = 77777,
                Culture = "xx",
                ProductId = 555,
                Product = new Product { Id = 12 },
                Qty = 3,
                Comment = "call me",
                MobileNumber = "0990000001"
            },
            actorNetId);

        Assert.Equal(7, committed.Id);
        Assert.Equal(42, storedClientId);
        Assert.Equal("uk", storedCulture);
        Assert.Equal(12, storedProductId);
    }
}
