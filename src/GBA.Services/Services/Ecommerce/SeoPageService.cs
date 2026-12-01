using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using GBA.Common;
using GBA.Common.Helpers;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities.Ecommerce;
using GBA.Domain.Entities.PaymentOrders;
using GBA.Domain.Entities.Pricings;
using GBA.Domain.EntityHelpers;
using GBA.Domain.Repositories.Ecommerce.Contracts;
using GBA.Domain.Repositories.PaymentOrders.Contracts;
using GBA.Domain.Repositories.Pricings.Contracts;
using GBA.Services.Services.Ecommerce.Contracts;

namespace GBA.Services.Services.Ecommerce;

public sealed class SeoPageService : ISeoPageService {
    private static readonly JsonSerializerOptions _jsonSerializerOptions = new() {
        PropertyNameCaseInsensitive = true
    };

    private readonly IEcommerceAdminPanelRepositoriesFactory _adminPanelRepositoriesFactory;
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly IPaymentOrderRepositoriesFactory _paymentOrderRepositoriesFactory;
    private readonly IPricingRepositoriesFactory _pricingRepositoriesFactory;

    public SeoPageService(
        IDbConnectionFactory connectionFactory,
        IEcommerceAdminPanelRepositoriesFactory adminPanelRepositoriesFactory,
        IPricingRepositoriesFactory pricingRepositoriesFactory,
        IPaymentOrderRepositoriesFactory paymentOrderRepositoriesFactory) {
        _connectionFactory = connectionFactory;
        _adminPanelRepositoriesFactory = adminPanelRepositoriesFactory;
        _pricingRepositoriesFactory = pricingRepositoriesFactory;
        _paymentOrderRepositoriesFactory = paymentOrderRepositoriesFactory;
    }

    public Task FillDbIfNoData() {
        using IDbConnection connection = _connectionFactory.NewSqlConnection();
            IEcommercePageRepository pageRepository = _adminPanelRepositoriesFactory.NewEcommercePageRepository(connection);
            IEcommerceContactInfoRepository contactInfoRepository = _adminPanelRepositoriesFactory.NewEcommerceContactInfoRepository(connection);
            IEcommerceDefaultPricingRepository defaultPricingRepository = _adminPanelRepositoriesFactory.NewEcommerceDefaultPricingRepository(connection);
            IPricingRepository pricingRepository = _pricingRepositoriesFactory.NewPricingRepository(connection);
            IEcommerceRetailPaymentTypeTranslateRepository retailPaymentTypeTranslateRepository = _adminPanelRepositoriesFactory.NewEcommercePaymentTypeRepository(connection);

            if (!pageRepository.GetAll(SharedStrings.UK).Any()) {
                using StreamReader reader = new(NoltFolderManager.GetPagesLocalePath());
                string json = reader.ReadToEnd();
                List<SeoPage> seoPage = JsonSerializer.Deserialize<List<SeoPage>>(json, _jsonSerializerOptions) ?? new List<SeoPage>();
                pageRepository.AddList(seoPage);
            }

            if (contactInfoRepository.GetLast() == null) {
                using StreamReader reader = new(NoltFolderManager.GetContactInfoPath());
                string json = reader.ReadToEnd();
                List<EcommerceContactInfo> contactInfos = JsonSerializer.Deserialize<List<EcommerceContactInfo>>(json, _jsonSerializerOptions) ?? new List<EcommerceContactInfo>();
                foreach (EcommerceContactInfo contactInfo in contactInfos) contactInfoRepository.Add(contactInfo);
            }

            if (!pageRepository.GetAll(SharedStrings.UK).Any()) {
                using StreamReader reader = new(NoltFolderManager.GetPagesLocalePath());
                string json = reader.ReadToEnd();
                List<SeoPage> ecommercePages = JsonSerializer.Deserialize<List<SeoPage>>(json, _jsonSerializerOptions) ?? new List<SeoPage>();
                pageRepository.AddList(ecommercePages);
            }

            if (retailPaymentTypeTranslateRepository.GetLast() == null) {
                retailPaymentTypeTranslateRepository.Add(new RetailPaymentTypeTranslate {
                    CultureCode = SharedStrings.UK
                });
                retailPaymentTypeTranslateRepository.Add(new RetailPaymentTypeTranslate {
                    CultureCode = SharedStrings.RU
                });
            }

            if (defaultPricingRepository.GetLast() == null) {
                Pricing pricing = pricingRepository.GetPricingByCurrentCultureWithHighestExtraCharge();

                if (pricing != null) {
                    long id = pricing.Id;

                    defaultPricingRepository.Add(new EcommerceDefaultPricing {
                        PricingId = id,
                        PromotionalPricingId = id
                    });
                }
            }

        return Task.CompletedTask;
    }

    public Task<SeoPageModel> GetAll() {
        using IDbConnection connection = _connectionFactory.NewSqlConnection();
            IEcommerceContactsRepository contactsRepository = _adminPanelRepositoriesFactory.NewEcommerceContactsRepository(connection);
            IEcommercePageRepository pageRepository = _adminPanelRepositoriesFactory.NewEcommercePageRepository(connection);
            IEcommerceContactInfoRepository contactInfoRepository = _adminPanelRepositoriesFactory.NewEcommerceContactInfoRepository(connection);

            SeoPageModel pageModel = new();
            //pageModel.EcommercePages = pageRepository.GetAll();
            pageModel.EcommerceContactsList = contactsRepository.GetAll();
            pageModel.EcommerceContactInfo = contactInfoRepository.GetLast();

            return Task.FromResult(pageModel);
    }

    public Task<FullSeoPageModel> GetAll(string locale) {
        using IDbConnection connection = _connectionFactory.NewSqlConnection();
            IEcommerceContactsRepository contactsRepository = _adminPanelRepositoriesFactory.NewEcommerceContactsRepository(connection);
            IEcommercePageRepository pageRepository = _adminPanelRepositoriesFactory.NewEcommercePageRepository(connection);
            IEcommerceContactInfoRepository contactInfoRepository = _adminPanelRepositoriesFactory.NewEcommerceContactInfoRepository(connection);
            IEcommerceRetailPaymentTypeTranslateRepository paymentTypeTranslateRepository = _adminPanelRepositoriesFactory.NewEcommercePaymentTypeRepository(connection);
            IPaymentRegisterRepository paymentRegisterRepository = _paymentOrderRepositoriesFactory.NewPaymentRegisterRepository(connection);

            FullSeoPageModel pageModel = new();

            List<SeoPage> seoPages = pageRepository.GetAll(locale);

            pageModel.HomePage = PageNamed(seoPages, nameof(FullSeoPageModel.HomePage));
            pageModel.ProductsPage = PageNamed(seoPages, nameof(FullSeoPageModel.ProductsPage));
            pageModel.AboutCompanyPage = PageNamed(seoPages, nameof(FullSeoPageModel.AboutCompanyPage));
            pageModel.PhotoGalleryPage = PageNamed(seoPages, nameof(FullSeoPageModel.PhotoGalleryPage));
            pageModel.ContactsPage = PageNamed(seoPages, nameof(FullSeoPageModel.ContactsPage));

            pageModel.EcommerceContactsList = contactsRepository.GetAll();
            pageModel.EcommerceContactInfo = contactInfoRepository.GetLast(locale);
            pageModel.RetailPaymentTypeTranslate = paymentTypeTranslateRepository.GetByCultureCode(locale);

            PaymentRegister paymentRegister = paymentRegisterRepository.GetIsSelected();

            if (paymentRegister == null) return Task.FromResult(pageModel);

            pageModel.PaymentCard = new PaymentCard {
                NetUid = paymentRegister.NetUid,
                Id = paymentRegister.Id,
                Number = paymentRegister.AccountNumber
            };

            return Task.FromResult(pageModel);
    }

    private static SeoPage PageNamed(IEnumerable<SeoPage> pages, string name) {
        return pages.FirstOrDefault(page => string.Equals(page.PageName, name, StringComparison.Ordinal));
    }
}
