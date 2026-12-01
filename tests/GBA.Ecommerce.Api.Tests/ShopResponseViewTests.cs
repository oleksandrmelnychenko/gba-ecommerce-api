using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using GBA.Common.Middleware;
using GBA.Common.ResponseBuilder;
using GBA.Common.ResponseBuilder.Contracts;
using GBA.Domain.Entities;
using GBA.Domain.Entities.Agreements;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Entities.Clients.Documents;
using GBA.Domain.Entities.Pricings;
using GBA.Domain.Entities.Products;
using GBA.Domain.Entities.Sales;
using GBA.Ecommerce.Controllers;
using GBA.Ecommerce.Controllers.UserManagement;
using GBA.Services.Services.Clients.Contracts;
using GBA.Services.Services.Offers.Contracts;
using GBA.Services.Services.Orders.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class ShopResponseViewTests {
    [Fact]
    public async Task Order_totals_keep_the_totals_and_drop_line_prices_and_the_product_graph() {
        Product product = new() {
            Id = 7,
            NetUid = Guid.NewGuid(),
            VendorCode = "A1",
            CurrentPrice = 10.25m,
            CurrentLocalPrice = 460.63m
        };
        product.ProductAvailabilities.Add(new ProductAvailability {
            Id = 3,
            Amount = 12,
            Storage = new Storage { Id = 9, Name = "Main warehouse" }
        });
        product.AnalogueProducts.Add(new ProductAnalogue { AnalogueProduct = new Product { Id = 8, CurrentPrice = 5m } });
        Order priced = new() {
            TotalAmount = 20.5m,
            TotalAmountLocal = 921.25m,
            OverLordTotalAmount = 30.75m,
            OverLordTotalAmountLocal = 1381.88m
        };
        priced.OrderItems.Add(new OrderItem {
            Qty = 2,
            OverLordQty = 3,
            PricePerItem = 10.25m,
            ExchangeRateAmount = 44.94m,
            TotalAmount = 20.5m,
            TotalAmountLocal = 921.25m,
            OverLordTotalAmount = 30.75m,
            OverLordTotalAmountLocal = 1381.88m,
            Product = product
        });
        Mock<IOrderService> orders = new();
        orders.Setup(service => service.DynamicallyCalculateTotalPrices(It.IsAny<Order>(), It.IsAny<Guid>()))
            .ReturnsAsync(priced);
        OrdersController controller = new(
            orders.Object,
            Mock.Of<IOfferService>(),
            Mock.Of<IHttpClientFactory>(),
            new ResponseFactory()) {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        Order body = Body<Order>(await controller.CalculateTotalsForOrderAsync(new Order()));

        Assert.Equal(20.5m, body.TotalAmount);
        Assert.Equal(921.25m, body.TotalAmountLocal);
        Assert.Equal(30.75m, body.OverLordTotalAmount);
        Assert.Equal(1381.88m, body.OverLordTotalAmountLocal);
        OrderItem line = Assert.Single(body.OrderItems);
        Assert.Equal(2d, line.Qty);
        Assert.Equal(3d, line.OverLordQty);
        Assert.Equal(product.NetUid, line.Product.NetUid);
        Assert.Equal(0m, line.PricePerItem);
        Assert.Equal(0m, line.ExchangeRateAmount);
        Assert.Equal(0m, line.TotalAmount);
        Assert.Equal(0m, line.TotalAmountLocal);
        Assert.Equal(0m, line.OverLordTotalAmount);
        Assert.Equal(0m, line.OverLordTotalAmountLocal);
        Assert.Equal(0m, line.Product.CurrentPrice);
        Assert.Equal(0m, line.Product.CurrentLocalPrice);
        Assert.Empty(line.Product.ProductAvailabilities);
        Assert.Empty(line.Product.AnalogueProducts);
    }

    [Fact]
    public async Task Profile_responses_keep_what_the_shop_shows_and_drop_what_only_the_erp_may_see() {
        Guid actorNetId = Guid.NewGuid();
        Guid agreementNetId = Guid.NewGuid();
        Mock<IClientService> clients = new();
        clients.Setup(service => service.GetByNetId(actorNetId)).ReturnsAsync(() => ErpClientCard(actorNetId, agreementNetId));
        clients.Setup(service => service.GetRootClientBySubClientNerId(actorNetId))
            .ReturnsAsync(() => ErpClientCard(actorNetId, agreementNetId));
        Mock<IClientAgreementService> agreements = new();
        agreements.Setup(service => service.UpdateSelectedClientAgreement(actorNetId, agreementNetId))
            .ReturnsAsync(() => ErpClientCard(actorNetId, agreementNetId));
        Mock<IClientResourceAccessService> access = new();
        access.Setup(service => service.CanAccessClient(actorNetId, actorNetId)).Returns(true);
        DefaultHttpContext httpContext = new();
        httpContext.Items[UserNetIdMiddleware.NetIdKey] = actorNetId;
        UserProfilesController controller = new(
            clients.Object,
            agreements.Object,
            access.Object,
            new ResponseFactory()) {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };

        List<Client> cards = new() {
            Body<Client>(await controller.GetClientByNetId(Guid.Empty)),
            Body<Client>(await controller.GetRootClientBySubClientNetId(Guid.Empty)),
            Body<Client>(await controller.UpdateSelectedClientAgreement(agreementNetId))
        };

        foreach (Client card in cards) {
            Assert.Equal("Shop Buyer", card.Name);
            Assert.Equal("0990000001", card.MobileNumber);
            Assert.Equal("buyer@example.com", card.EmailAddress);
            Assert.Equal(125.5m, card.AccountBalance);
            ClientAgreement clientAgreement = Assert.Single(card.ClientAgreements);
            Assert.Equal(agreementNetId, clientAgreement.NetUid);
            Assert.Equal(77.25m, clientAgreement.AccountBalance);
            Assert.Equal("Shop agreement", clientAgreement.Agreement.Name);
            Assert.True(clientAgreement.Agreement.IsSelected);
            Assert.Equal("EUR", clientAgreement.Agreement.Currency.Code);
            Assert.Equal("Fenix", clientAgreement.Agreement.Organization.Name);
            WorkplaceClientAgreement assigned = Assert.Single(card.CurrentWorkplace.WorkplaceClientAgreements);
            Assert.True(assigned.IsSelected);
            Assert.Equal("Workplace agreement", assigned.ClientAgreement.Agreement.Name);

            Assert.Null(card.Comment);
            Assert.Null(card.Manager);
            Assert.Null(card.MainManager);
            Assert.Null(card.MainManagerId);
            Assert.Empty(card.ClientManagers);
            Assert.Empty(card.ClientContractDocuments);
            Assert.Null(clientAgreement.Agreement.Pricing);
            Assert.Null(clientAgreement.Agreement.ProviderPricing);
            Assert.Null(clientAgreement.Agreement.PromotionalPricing);
            Assert.Empty(clientAgreement.ProductGroupDiscounts);
            Assert.Null(assigned.ClientAgreement.Agreement.Pricing);
            Client subClient = Assert.Single(card.SubClients).SubClient;
            Assert.Equal("Branch", subClient.Name);
            Assert.Null(subClient.Comment);
            Assert.Null(subClient.Manager);
        }
    }

    private static T Body<T>(IActionResult result) {
        return Assert.IsType<T>(Assert.IsAssignableFrom<IWebResponse>(Assert.IsType<OkObjectResult>(result).Value).Body);
    }

    private static Client ErpClientCard(Guid netId, Guid agreementNetId) {
        Client card = new() {
            NetUid = netId,
            Name = "Shop Buyer",
            MobileNumber = "0990000001",
            EmailAddress = "buyer@example.com",
            AccountBalance = 125.5m,
            Comment = "pays late, do not give more discount",
            Manager = "Internal manager note",
            MainManagerId = 15,
            MainManager = new User { Id = 15, LastName = "Manager", Email = "manager@erp.example" }
        };
        card.ClientManagers.Add(new ClientUserProfile { UserProfile = new User { Id = 16, Email = "second@erp.example" } });
        card.ClientContractDocuments.Add(new ClientContractDocument { Id = 4 });
        ClientAgreement clientAgreement = new() {
            NetUid = agreementNetId,
            AccountBalance = 77.25m,
            Agreement = PricedAgreement("Shop agreement")
        };
        clientAgreement.ProductGroupDiscounts.Add(new ProductGroupDiscount { Id = 3 });
        card.ClientAgreements.Add(clientAgreement);
        card.SubClients.Add(new ClientSubClient {
            SubClient = new Client { Name = "Branch", Comment = "branch note", Manager = "branch manager note" }
        });
        Workplace workplace = new();
        workplace.WorkplaceClientAgreements.Add(new WorkplaceClientAgreement {
            IsSelected = true,
            ClientAgreement = new ClientAgreement { NetUid = Guid.NewGuid(), Agreement = PricedAgreement("Workplace agreement") }
        });
        card.CurrentWorkplace = workplace;
        return card;
    }

    private static Agreement PricedAgreement(string name) {
        return new Agreement {
            Name = name,
            IsSelected = true,
            Currency = new Currency { Code = "EUR" },
            Organization = new Organization { Name = "Fenix" },
            Pricing = new Pricing { Id = 845, ExtraCharge = 30, BasePricingId = 840 },
            ProviderPricing = new ProviderPricing { Id = 2 },
            PromotionalPricing = new Pricing { Id = 846, ExtraCharge = 12 }
        };
    }
}
