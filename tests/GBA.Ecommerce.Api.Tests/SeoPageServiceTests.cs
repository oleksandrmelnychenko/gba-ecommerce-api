using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities.Ecommerce;
using GBA.Domain.EntityHelpers;
using GBA.Domain.Repositories.Ecommerce.Contracts;
using GBA.Domain.Repositories.PaymentOrders.Contracts;
using GBA.Domain.Repositories.Pricings.Contracts;
using GBA.Services.Services.Ecommerce;
using Moq;
using Xunit;

namespace GBA.Ecommerce.Api.Tests;

public sealed class SeoPageServiceTests {
    [Fact]
    public async Task Incomplete_locale_returns_available_pages_without_throwing() {
        SeoPage homePage = new() { PageName = "HomePage" };
        SeoPage productsPage = new() { PageName = "ProductsPage" };

        FullSeoPageModel result = await CreateService(homePage, productsPage).GetAll(Locale);

        Assert.Same(homePage, result.HomePage);
        Assert.Same(productsPage, result.ProductsPage);
        Assert.Null(result.AboutCompanyPage);
        Assert.Null(result.PhotoGalleryPage);
        Assert.Null(result.ContactsPage);
    }

    [Fact]
    public async Task Pages_are_matched_by_name_whatever_order_and_extra_rows_the_table_holds() {
        SeoPage stray = new() { PageName = "PageNameUkraine1" };
        SeoPage homePage = new() { PageName = "HomePage" };
        SeoPage productsPage = new() { PageName = "ProductsPage" };
        SeoPage aboutCompanyPage = new() { PageName = "AboutCompanyPage" };
        SeoPage photoGalleryPage = new() { PageName = "PhotoGalleryPage" };
        SeoPage contactsPage = new() { PageName = "ContactsPage" };

        FullSeoPageModel result = await CreateService(
            stray,
            contactsPage,
            homePage,
            photoGalleryPage,
            productsPage,
            aboutCompanyPage).GetAll(Locale);

        Assert.Same(homePage, result.HomePage);
        Assert.Same(productsPage, result.ProductsPage);
        Assert.Same(aboutCompanyPage, result.AboutCompanyPage);
        Assert.Same(photoGalleryPage, result.PhotoGalleryPage);
        Assert.Same(contactsPage, result.ContactsPage);
    }

    private const string Locale = "uk";

    private static SeoPageService CreateService(params SeoPage[] pages) {
        Mock<IDbConnection> connection = new();
        Mock<IDbConnectionFactory> connectionFactory = new();
        connectionFactory
            .Setup(factory => factory.NewSqlConnection())
            .Returns(connection.Object);

        Mock<IEcommercePageRepository> pageRepository = new();
        pageRepository
            .Setup(repository => repository.GetAll(Locale))
            .Returns(pages.ToList());

        Mock<IEcommerceAdminPanelRepositoriesFactory> ecommerceRepositoriesFactory = new();
        ecommerceRepositoriesFactory
            .Setup(factory => factory.NewEcommercePageRepository(connection.Object))
            .Returns(pageRepository.Object);
        ecommerceRepositoriesFactory
            .Setup(factory => factory.NewEcommerceContactsRepository(connection.Object))
            .Returns(Mock.Of<IEcommerceContactsRepository>());
        ecommerceRepositoriesFactory
            .Setup(factory => factory.NewEcommerceContactInfoRepository(connection.Object))
            .Returns(Mock.Of<IEcommerceContactInfoRepository>());
        ecommerceRepositoriesFactory
            .Setup(factory => factory.NewEcommercePaymentTypeRepository(connection.Object))
            .Returns(Mock.Of<IEcommerceRetailPaymentTypeTranslateRepository>());

        Mock<IPaymentOrderRepositoriesFactory> paymentRepositoriesFactory = new();
        paymentRepositoriesFactory
            .Setup(factory => factory.NewPaymentRegisterRepository(connection.Object))
            .Returns(Mock.Of<IPaymentRegisterRepository>());

        return new SeoPageService(
            connectionFactory.Object,
            ecommerceRepositoriesFactory.Object,
            Mock.Of<IPricingRepositoriesFactory>(),
            paymentRepositoriesFactory.Object);
    }
}
