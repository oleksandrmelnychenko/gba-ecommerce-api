using System.Data;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using GBA.Common.Exceptions.CustomExceptions;
using GBA.Common.Exceptions.GlobalHandler;
using GBA.Common.ResponseBuilder;
using GBA.Common.ResponseBuilder.Contracts;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities.Agreements;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Entities.Products;
using GBA.Domain.Entities.Sales;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Products.Contracts;
using GBA.Domain.Repositories.Sales.Contracts;
using GBA.Domain.Repositories.Users.Contracts;
using GBA.Ecommerce.Controllers;
using GBA.Services.Infrastructure;
using GBA.Services.Infrastructure.Checkout;
using GBA.Services.Services.Clients.Contracts;
using GBA.Services.Services.Offers;
using GBA.Services.Services.Offers.Contracts;
using GBA.Services.Services.Orders;
using GBA.Services.Services.Orders.Contracts;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class ShopRejectionTests {
    public static TheoryData<string, int, string> Catalogue => new() {
        { "offer_not_found", 404, "Такої пропозиції не існує" },
        { "offer_expired", 410, "Пропозиція вже не активна" },
        { "offer_processed", 410, "Пропозиція вже оброблена" },
        { "product_not_available", 400, "Цей товар зараз недоступний для замовлення на сайті" },
        { "product_not_priced", 400, "Для цього товару не встановлено ціну за вашим договором, тому його неможливо замовити" },
        { "cart_line_not_found", 400, "Цієї позиції вже немає у вашому кошику. Оновіть кошик і спробуйте ще раз" },
        { "agreement_required", 400, "Не знайдено чинного договору для оформлення замовлень. Зверніться до вашого менеджера" },
        { "delivery_recipient_invalid", 400, "Отримувача не знайдено. Оберіть отримувача ще раз" },
        { "delivery_address_invalid", 400, "Адресу доставки не знайдено. Оберіть адресу ще раз" },
        { "pre_order_invalid", 400, "Не вдалося оформити передзамовлення: не вказано товар" },
        { "quantity_invalid", 400, "Кількість товару вказано неправильно" }
    };

    [Theory]
    [MemberData(nameof(Catalogue))]
    public async Task A_rejection_is_answered_with_its_status_code_and_ukrainian_text(
        string code,
        int status,
        string text) {
        ShopRejection rejection = Declared().Single(candidate => candidate.Code == code);

        (int statusCode, JsonElement root) = await HandleAsync(
            new ShopRejectionException(rejection, "internal-detail-for-the-log"));

        Assert.Equal(status, statusCode);
        Assert.Equal(status, (int)rejection.StatusCode);
        Assert.Equal(text, root.GetProperty(nameof(ErrorResponse.Message)).GetString());
        JsonElement body = root.GetProperty(nameof(ErrorResponse.Body));
        Assert.Equal(code, body.GetProperty("Code").GetString());
        Assert.False(body.GetProperty("Retryable").GetBoolean());
        Assert.False(body.GetProperty("OrderCreated").GetBoolean());
        Assert.False(body.TryGetProperty("Subject", out _));
        Assert.DoesNotContain("internal-detail-for-the-log", root.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_catalogue_lists_every_declared_rejection() {
        Assert.Equal(
            Catalogue.Select(row => (string)row[0]).OrderBy(code => code, StringComparer.Ordinal),
            Declared().Select(rejection => rejection.Code).OrderBy(code => code, StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_rejection_names_the_line_it_is_about() {
        Guid productNetUid = Guid.NewGuid();

        (_, JsonElement root) = await HandleAsync(
            new ShopRejectionException(ShopRejection.ProductNotPriced, subject: productNetUid.ToString()));

        Assert.Equal(
            productNetUid.ToString(),
            root.GetProperty(nameof(ErrorResponse.Body)).GetProperty("Subject").GetString());
    }

    [Fact]
    public async Task An_expired_offer_reaches_the_shopper_as_a_typed_rejection_through_the_real_pipeline() {
        Mock<IOfferService> offers = new();
        offers
            .Setup(service => service.GetOfferByNetId(It.IsAny<Guid>(), It.IsAny<Guid>()))
            .ThrowsAsync(new ShopRejectionException(ShopRejection.OfferExpired, "internal-detail-for-the-log"));
        await using ShopPipelineHost host = await ShopPipelineHost.StartAsync(services => {
            services.AddScoped(_ => offers.Object);
            services.AddScoped(_ => Mock.Of<IOrderService>());
            services.AddHttpClient();
        });

        using HttpResponseMessage response = await host.SendAsync(
            HttpMethod.Get,
            $"/api/v1/uk/orders/offer/get?netId={Guid.NewGuid()}",
            ShopPipelineHost.CustomerToken());

        string payload = await response.Content.ReadAsStringAsync();
        using JsonDocument document = JsonDocument.Parse(payload);
        Assert.Equal(HttpStatusCode.Gone, response.StatusCode);
        Assert.Equal("Пропозиція вже не активна", document.RootElement.GetProperty("Message").GetString());
        Assert.Equal("offer_expired", document.RootElement.GetProperty("Body").GetProperty("Code").GetString());
        Assert.DoesNotContain("internal-detail-for-the-log", payload, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing", "offer_not_found")]
    [InlineData("withdrawn", "offer_not_found")]
    [InlineData("expired", "offer_expired")]
    [InlineData("processed", "offer_processed")]
    public async Task An_offer_that_cannot_be_opened_is_rejected_with_its_reason(string state, string code) {
        ClientShoppingCart offer = new() {
            NetUid = Guid.NewGuid(),
            IsOffer = true,
            Deleted = state == "withdrawn",
            IsOfferProcessed = state == "processed",
            ValidUntil = DateTime.Now.Date.AddDays(state == "expired" ? -1 : 3),
            ClientAgreement = new ClientAgreement { NetUid = Guid.NewGuid(), Agreement = new Agreement() }
        };
        Mock<IClientShoppingCartRepository> carts = new();
        carts
            .Setup(repository => repository.GetByNetId(offer.NetUid))
            .Returns(state == "missing" ? null! : offer);
        OfferService service = OfferServiceWith(carts);

        ShopRejectionException own = await Assert.ThrowsAsync<ShopRejectionException>(() =>
            service.GetOfferByNetId(offer.NetUid, Guid.NewGuid()));
        ShopRejectionException link = await Assert.ThrowsAsync<ShopRejectionException>(() =>
            service.GetOfferForPublicLink(offer.NetUid));

        Assert.Equal(code, own.Rejection.Code);
        Assert.Equal(code, link.Rejection.Code);
    }

    [Fact]
    public async Task A_dead_offer_link_is_answered_404_and_a_failure_behind_it_is_not_disguised_as_one() {
        Mock<IOfferService> offers = new();
        Guid dead = Guid.NewGuid();
        Guid broken = Guid.NewGuid();
        offers
            .Setup(service => service.GetOfferForPublicLink(dead))
            .ThrowsAsync(new ShopRejectionException(ShopRejection.OfferExpired));
        offers
            .Setup(service => service.GetOfferForPublicLink(broken))
            .ThrowsAsync(new InvalidOperationException("database is unavailable"));
        PublicOffersController controller = new(
            offers.Object,
            NullLogger<PublicOffersController>.Instance,
            new ResponseFactory());

        NotFoundObjectResult notFound = Assert.IsType<NotFoundObjectResult>(await controller.GetByLinkAsync(dead));

        Assert.Equal("offer_unavailable", Assert.IsAssignableFrom<IWebResponse>(notFound.Value).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.GetByLinkAsync(broken));
    }

    [Fact]
    public void A_shopper_without_a_usable_agreement_is_rejected_with_agreement_required() {
        CartServiceMocks mocks = new(withAgreement: false);

        ShopRejectionException rejection = Assert.Throws<ShopRejectionException>(() =>
            ShopClientAgreements.ResolveWithWorkplace(
                mocks.ActorNetId,
                mocks.Agreements.Object,
                mocks.Workplaces.Object));

        Assert.Same(ShopRejection.AgreementRequired, rejection.Rejection);
    }

    [Fact]
    public async Task A_cart_without_a_usable_agreement_still_reads_as_empty() {
        CartServiceMocks mocks = new(withAgreement: false);

        Assert.Empty(await mocks.Service().GetAllItemsFromCurrentShoppingCartByClientNetId(mocks.ActorNetId, false));
        await mocks.Service().DeleteAllItemsFromShoppingCartByClientNetId(mocks.ActorNetId, false);
    }

    [Theory]
    [InlineData(false, "product_not_available")]
    [InlineData(true, "product_not_priced")]
    public async Task Adding_a_product_the_shop_cannot_sell_is_rejected_with_the_reason_and_the_product(
        bool published,
        string code) {
        CartServiceMocks mocks = new();
        Guid productNetUid = Guid.NewGuid();
        mocks.Products
            .Setup(repository => repository.GetProductByNetId(
                productNetUid,
                mocks.Agreement.NetUid,
                false,
                mocks.Agreement.Agreement.CurrencyId,
                mocks.Agreement.Agreement.OrganizationId))
            .Returns(published ? new Product { NetUid = productNetUid, IsForWeb = true, CurrentPrice = 0m } : null!);

        ShopRejectionException rejection = await Assert.ThrowsAsync<ShopRejectionException>(() =>
            mocks.Service().Add(
                new OrderItem { Product = new Product { NetUid = productNetUid }, Qty = 1 },
                mocks.ActorNetId,
                withVat: false));

        Assert.Equal(code, rejection.Rejection.Code);
        Assert.Equal(productNetUid.ToString(), rejection.Subject);
    }

    [Fact]
    public async Task Changing_a_line_that_is_not_in_the_cart_is_rejected_with_cart_line_not_found() {
        CartServiceMocks mocks = new();

        ShopRejectionException rejection = await Assert.ThrowsAsync<ShopRejectionException>(() =>
            mocks.Service().Update(new OrderItem { Id = 41, Qty = 2 }, mocks.ActorNetId, withVat: false));

        Assert.Same(ShopRejection.CartLineNotFound, rejection.Rejection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pre_order_without_a_product_is_rejected_with_pre_order_invalid(bool withEntity) {
        PreOrderService service = new(
            Mock.Of<IDbConnectionFactory>(),
            Mock.Of<ISaleRepositoriesFactory>(),
            Mock.Of<IClientRepositoriesFactory>(),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<PreOrderService>.Instance);

        ShopRejectionException rejection = await Assert.ThrowsAsync<ShopRejectionException>(() =>
            service.AddNewPreOrder(withEntity ? new PreOrder() : null!, Guid.NewGuid()));

        Assert.Same(ShopRejection.PreOrderInvalid, rejection.Rejection);
    }

    private static IEnumerable<ShopRejection> Declared() {
        return typeof(ShopRejection)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => field.GetValue(null))
            .OfType<ShopRejection>();
    }

    private static async Task<(int StatusCode, JsonElement Root)> HandleAsync(Exception exception) {
        ServiceCollection services = new();
        services.AddLogging();
        services.AddLocalization(options => options.ResourcesPath = "Resources");
        await using ServiceProvider provider = services.BuildServiceProvider();
        DefaultHttpContext context = new() { RequestServices = provider };
        context.Response.Body = new MemoryStream();
        CultureInfo previous = CultureInfo.CurrentUICulture;

        try {
            CultureInfo.CurrentUICulture = new CultureInfo("uk");
            await new GlobalExceptionHandler().HandleException(
                context,
                new ExceptionHandlerFeature { Error = exception });
        } finally {
            CultureInfo.CurrentUICulture = previous;
        }

        context.Response.Body.Position = 0;
        using JsonDocument document = await JsonDocument.ParseAsync(context.Response.Body);

        return (context.Response.StatusCode, document.RootElement.Clone());
    }

    private static OfferService OfferServiceWith(Mock<IClientShoppingCartRepository> carts) {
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
