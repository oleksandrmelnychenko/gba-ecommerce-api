using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Data;
using System.Dynamic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using GBA.Common.Configuration;
using GBA.Common.Exceptions.CustomExceptions;
using GBA.Common.Helpers;
using GBA.Common.Models;
using GBA.Common.ResourceNames;
using GBA.Common.Search;
using GBA.Domain;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Entities.Delivery;
using GBA.Domain.Entities.Products;
using GBA.Domain.Entities.Sales;
using GBA.Domain.EntityHelpers.ProductAvailabilityModels;
using GBA.Domain.Entities.Sales.LifeCycleStatuses;
using GBA.Domain.Entities.Sales.PaymentStatuses;
using GBA.Domain.Entities.Transporters;
using GBA.Domain.EntityHelpers;
using GBA.Domain.EntityHelpers.SalesModels.Models;
using GBA.Domain.Repositories.Agreements.Contracts;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Clients.RetailClients.Contracts;
using GBA.Domain.Repositories.Currencies.Contracts;
using GBA.Domain.Repositories.Delivery.Contracts;
using GBA.Domain.Repositories.ExchangeRates.Contracts;
using GBA.Domain.Repositories.Products.Contracts;
using GBA.Domain.Repositories.Sales.Contracts;
using GBA.Domain.Repositories.Storages.Contracts;
using GBA.Domain.Repositories.Transporters;
using GBA.Domain.Repositories.Transporters.Contracts;
using GBA.Domain.Repositories.Users.Contracts;
using GBA.Services.Infrastructure;
using GBA.Services.Infrastructure.Checkout;
using GBA.Services.Services.Clients.Contracts;
using GBA.Services.Services.Messengers.Contracts;
using GBA.Services.Services.Orders.Contracts;
using Microsoft.Extensions.Http;

namespace GBA.Services.Services.Orders;

public sealed class OrderService : IOrderService {
    internal const string CartCheckoutOperation = "ecommerce-cart-checkout-v1";
    internal const string InvoiceCheckoutOperation = "ecommerce-invoice-checkout-v1";
    internal const string QuickCheckoutOperation = "ecommerce-quick-checkout-v1";

    private const decimal MaxCashOnDeliveryAmount = 100000000m;

    private static readonly JsonSerializerOptions _jsonSerializerOptions = new() {
        PropertyNameCaseInsensitive = true
    };

    private readonly IAgreementRepositoriesFactory _agreementRepositoriesFactory;
    private readonly IClientRepositoriesFactory _clientRepositoriesFactory;
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly ICurrencyRepositoriesFactory _currencyRepositoriesFactory;
    private readonly IDeliveryRepositoriesFactory _deliveryRepositoriesFactory;
    private readonly IExchangeRateRepositoriesFactory _exchangeRateRepositoriesFactory;
    private readonly IPaymentLinkService _paymentLinkService;
    private readonly IProductRepositoriesFactory _productRepositoriesFactory;
    private readonly IRetailClientRepositoriesFactory _retailClientRepositoriesFactory;
    private readonly ISaleRepositoriesFactory _saleRepositoriesFactory;
    private readonly IStorageRepositoryFactory _storageRepositoryFactory;
    private readonly ITransporterRepositoriesFactory _transporterRepositoriesFactory;
    private readonly IUserRepositoriesFactory _userRepositoriesFactory;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISearchReindexSignal _reindexSignal;
    private readonly IClientResourceAccessService _clientResourceAccessService;
    private readonly ICheckoutExecutor _checkoutExecutor;

    public OrderService(
        ISaleRepositoriesFactory saleRepositoriesFactory,
        IClientRepositoriesFactory clientRepositoriesFactory,
        IUserRepositoriesFactory userRepositoriesFactory,
        IProductRepositoriesFactory productRepositoriesFactory,
        IAgreementRepositoriesFactory agreementRepositoriesFactory,
        IStorageRepositoryFactory storageRepositoryFactory,
        IExchangeRateRepositoriesFactory exchangeRateRepositoriesFactory,
        ICurrencyRepositoriesFactory currencyRepositoriesFactory,
        IDeliveryRepositoriesFactory deliveryRepositoriesFactory,
        IRetailClientRepositoriesFactory retailClientRepositoriesFactory,
        IDbConnectionFactory connectionFactory,
        IPaymentLinkService paymentLinkService,
        IHttpClientFactory httpClientFactory,
        IClientResourceAccessService clientResourceAccessService,
        ISearchReindexSignal reindexSignal,
        ICheckoutExecutor checkoutExecutor,
        ITransporterRepositoriesFactory transporterRepositoriesFactory = null) {
        _transporterRepositoriesFactory = transporterRepositoriesFactory ?? new TransporterRepositoriesFactory();
        _saleRepositoriesFactory = saleRepositoriesFactory;
        _reindexSignal = reindexSignal;
        _clientRepositoriesFactory = clientRepositoriesFactory;
        _userRepositoriesFactory = userRepositoriesFactory;
        _productRepositoriesFactory = productRepositoriesFactory;
        _agreementRepositoriesFactory = agreementRepositoriesFactory;
        _storageRepositoryFactory = storageRepositoryFactory;
        _exchangeRateRepositoriesFactory = exchangeRateRepositoriesFactory;
        _currencyRepositoriesFactory = currencyRepositoriesFactory;
        _deliveryRepositoriesFactory = deliveryRepositoriesFactory;
        _retailClientRepositoriesFactory = retailClientRepositoriesFactory;
        _connectionFactory = connectionFactory;
        _paymentLinkService = paymentLinkService;
        _httpClientFactory = httpClientFactory;
        _clientResourceAccessService = clientResourceAccessService;
        _checkoutExecutor = checkoutExecutor;
    }

    internal static void ValidateSaleComment(Sale sale) {
        if (sale?.Comment?.Length > Sale.CommentMaxLength)
            throw new ArgumentException(
                $"Sale comment cannot exceed {Sale.CommentMaxLength} characters.",
                nameof(sale));
    }

    private Transporter ResolveRequestedTransporter(IDbConnection connection, Sale requested) {
        Guid netId = requested.Transporter?.NetUid ?? Guid.Empty;
        long id = requested.Transporter?.Id > 0
            ? requested.Transporter.Id
            : netId == Guid.Empty && requested.TransporterId > 0
                ? requested.TransporterId.Value
                : 0;
        if (netId == Guid.Empty && id <= 0) return null;

        Transporter transporter = _transporterRepositoriesFactory
            .NewTransporterRepository(connection)
            .GetForEcommerceCheckout(id > 0 ? id : null, netId == Guid.Empty ? null : netId);
        if (transporter == null)
            throw new ArgumentException("Transporter is invalid.");

        return new Transporter {
            Id = transporter.Id,
            NetUid = transporter.NetUid,
            Name = transporter.Name
        };
    }

    private static Sale NewShopSale(string comment) {
        return new Sale {
            Comment = comment,
            UserId = null,
            DeliveryRecipientId = null,
            DeliveryRecipientAddressId = null,
            TransporterId = null,
            ParentNetId = null,
            IsMerged = false,
            SaleInvoiceDocumentId = null,
            IsCashOnDelivery = false,
            HasDocuments = false,
            CashOnDeliveryAmount = 0m,
            ShippingAmount = 0m,
            IsPrintedPaymentInvoice = false,
            IsAcceptedToPacking = false,
            RetailClientId = null,
            IsFullPayment = false,
            MisplacedSaleId = null,
            WorkplaceId = null,
            CustomersOwnTtnId = null
        };
    }

    private static DeliveryRecipient NewDeliveryRecipient(DeliveryRecipient requested) {
        return requested == null
            ? null
            : new DeliveryRecipient {
                FullName = requested.FullName,
                MobilePhone = requested.MobilePhone
            };
    }

    private static DeliveryRecipientAddress NewDeliveryRecipientAddress(DeliveryRecipientAddress requested) {
        return requested == null
            ? null
            : new DeliveryRecipientAddress {
                Value = requested.Value,
                Department = requested.Department,
                City = requested.City
            };
    }

    private decimal ResolveLiveProductExchangeRate(
        IDbConnection connection,
        Product product,
        long currencyId,
        bool withVat,
        bool isFromReSale) {
        decimal exchangeRateAmount = _exchangeRateRepositoriesFactory
            .NewExchangeRateRepository(connection)
            .GetEuroExchangeRateByCurrentCultureFiltered(
                product.NetUid,
                withVat,
                isFromReSale,
                currencyId);

        if (exchangeRateAmount <= 0m)
            throw new InvalidOperationException(
                $"A valid exchange rate is not configured for product {product.NetUid} and currency {currencyId}.");

        return exchangeRateAmount;
    }

    private ClientAgreement GetRetailAgreement(
        IDbConnection connection,
        Storage storage,
        bool withVat) {
        Client retailClient = _clientRepositoriesFactory
            .NewClientRepository(connection)
            .GetRetailClient();
        if (retailClient == null)
            throw new InvalidOperationException("Retail client is not configured.");

        ClientAgreement retailAgreement = _clientRepositoriesFactory
            .NewClientAgreementRepository(connection)
            .GetByClientNetIdWithOrWithoutVat(
                retailClient.NetUid,
                storage.OrganizationId.Value,
                withVat);
        if (retailAgreement?.Agreement?.Currency == null ||
            !retailAgreement.Agreement.CurrencyId.HasValue)
            throw new InvalidOperationException("Retail agreement currency is not configured.");

        return retailAgreement;
    }

    internal static Guid ResolveProductNetId(
        IGetSingleProductRepository productRepository,
        OrderItem orderItem) {
        if (orderItem == null) return Guid.Empty;

        Guid productNetId = orderItem.Product?.NetUid ?? Guid.Empty;
        if (productNetId != Guid.Empty) return productNetId;

        // Cart mutations accept ProductId, while persisted guest carts can fall back to the
        // vendor code. Translate every supported shape to the canonical NetUid, then use the
        // same authoritative pricing lookup as a NetUid request.
        long productId = orderItem.ProductId > 0
            ? orderItem.ProductId
            : orderItem.Product?.Id ?? 0;

        Product product = productId > 0
            ? productRepository.GetById(productId)
            : !string.IsNullOrWhiteSpace(orderItem.Product?.VendorCode)
                ? productRepository.GetProductByVendorCode(orderItem.Product.VendorCode.Trim())
                : null;

        return product?.NetUid ?? Guid.Empty;
    }

    private static bool HasProductReference(OrderItem orderItem) {
        return orderItem != null &&
               ((orderItem.Product != null && orderItem.Product.NetUid != Guid.Empty) ||
                orderItem.ProductId > 0 ||
                orderItem.Product?.Id > 0 ||
                !string.IsNullOrWhiteSpace(orderItem.Product?.VendorCode));
    }

    private OrderItem ApplyAuthoritativeRetailProduct(
        IDbConnection connection,
        Storage storage,
        ClientAgreement retailAgreement,
        OrderItem orderItem) {
        if (orderItem == null || !double.IsFinite(orderItem.Qty) ||
            orderItem.Qty <= 0 || orderItem.Qty > 100000)
            throw new ArgumentException("Order item quantity is invalid.");

        bool withVat = retailAgreement.Agreement.WithVATAccounting;
        IGetSingleProductRepository productRepository = _productRepositoriesFactory
            .NewGetSingleProductRepository(connection);
        Guid productNetId = ResolveProductNetId(productRepository, orderItem);
        if (productNetId == Guid.Empty)
            throw new ArgumentException("Every order item must reference a valid product.");

        Product product = productRepository.GetByNetIdForRetail(
            productNetId,
            storage.Id,
            storage.OrganizationId.Value,
            withVat);
        if (!EcommercePurchasability.IsPurchasable(product))
            throw new ShopRejectionException(
                ShopRejection.ProductNotAvailable,
                EcommercePurchasability.NotAvailableMessage,
                productNetId.ToString());
        if (!EcommercePurchasability.HasSellablePrice(product))
            throw new ShopRejectionException(
                ShopRejection.ProductNotPriced,
                EcommercePurchasability.NotPricedMessage,
                productNetId.ToString());

        decimal exchangeRateAmount = ResolveLiveProductExchangeRate(
            connection,
            product,
            retailAgreement.Agreement.CurrencyId.Value,
            withVat,
            false);
        product.CurrentPrice = EcommerceLinePricing.Unit(product.CurrentPrice);
        product.CurrentLocalPrice = EcommerceLinePricing.UnitLocal(product.CurrentPrice, exchangeRateAmount);

        // All commercial fields are server-authoritative. The browser only selects
        // the product capability and quantity.
        orderItem.Product = product;
        orderItem.ProductId = product.Id;
        orderItem.PricePerItem = product.CurrentPrice;
        orderItem.ExchangeRateAmount = exchangeRateAmount;
        orderItem.TotalAmount = EcommerceLinePricing.Line(product.CurrentPrice, orderItem.Qty);
        orderItem.TotalAmountLocal = EcommerceLinePricing.LineLocal(product.CurrentPrice, exchangeRateAmount, orderItem.Qty);
        orderItem.OverLordQty = orderItem.Qty;
        orderItem.OrderedQty = orderItem.Qty;
        orderItem.OneTimeDiscount = 0;
        orderItem.Discount = 0;
        orderItem.DiscountAmount = 0;
        orderItem.PricePerItemWithoutVat = 0;
        orderItem.FromOfferQty = 0;
        orderItem.IsFromOffer = false;
        orderItem.IsFromReSale = false;
        orderItem.AssignedSpecificationId = null;
        orderItem.MisplacedSaleId = null;
        orderItem.IsMisplacedItem = false;
        orderItem.IsValidForCurrentSale = true;
        orderItem.Vat = withVat
            ? LegacyNumeric.ToDecimal(storage.Organization?.VatRate?.Value ?? 0)
            : 0;

        return orderItem;
    }

    private OrderItem ApplyAuthoritativeClientProduct(
        IDbConnection connection,
        ClientAgreement clientAgreement,
        OrderItem orderItem) {
        if (orderItem == null || !double.IsFinite(orderItem.Qty) ||
            orderItem.Qty <= 0 || orderItem.Qty > 100000)
            throw new ArgumentException("Order item is invalid.");

        IGetSingleProductRepository productRepository = _productRepositoriesFactory
            .NewGetSingleProductRepository(connection);
        Guid productNetId = ResolveProductNetId(productRepository, orderItem);
        if (productNetId == Guid.Empty)
            throw new ArgumentException("Every order item must reference a valid product.");

        Product product = productRepository.GetProductByNetId(
            productNetId,
            clientAgreement.NetUid,
            clientAgreement.Agreement.WithVATAccounting,
            clientAgreement.Agreement.CurrencyId,
            clientAgreement.Agreement.OrganizationId);
        if (!EcommercePurchasability.IsPurchasable(product))
            throw new ShopRejectionException(
                ShopRejection.ProductNotAvailable,
                EcommercePurchasability.NotAvailableMessage,
                productNetId.ToString());
        if (!EcommercePurchasability.HasSellablePrice(product))
            throw new ShopRejectionException(
                ShopRejection.ProductNotPriced,
                EcommercePurchasability.NotPricedMessage,
                productNetId.ToString());

        decimal exchangeRateAmount = ResolveLiveProductExchangeRate(
            connection,
            product,
            clientAgreement.Agreement.CurrencyId ??
            throw new InvalidOperationException("Client agreement currency is not configured."),
            clientAgreement.Agreement.WithVATAccounting,
            false);
        product.CurrentPrice = EcommerceLinePricing.Unit(product.CurrentPrice);
        product.CurrentLocalPrice = EcommerceLinePricing.UnitLocal(product.CurrentPrice, exchangeRateAmount);

        orderItem.Product = product;
        orderItem.ProductId = product.Id;
        orderItem.PricePerItem = product.CurrentPrice;
        orderItem.ExchangeRateAmount = exchangeRateAmount;
        orderItem.TotalAmount = EcommerceLinePricing.Line(product.CurrentPrice, orderItem.Qty);
        orderItem.TotalAmountLocal = EcommerceLinePricing.LineLocal(product.CurrentPrice, exchangeRateAmount, orderItem.Qty);
        orderItem.OneTimeDiscount = 0;
        orderItem.Discount = 0;
        orderItem.DiscountAmount = 0;
        orderItem.PricePerItemWithoutVat = 0;
        orderItem.FromOfferQty = 0;
        orderItem.IsFromOffer = false;
        orderItem.IsFromReSale = false;
        orderItem.AssignedSpecificationId = null;
        orderItem.MisplacedSaleId = null;
        orderItem.IsValidForCurrentSale = true;
        orderItem.Vat = clientAgreement.Agreement.WithVATAccounting
            ? LegacyNumeric.ToDecimal(clientAgreement.Agreement.Organization?.VatRate?.Value ?? 0)
            : 0;

        return orderItem;
    }

    internal static HttpRequestMessage CreateEcommerceSaleUpdateRequest(
        string crmApiUrl,
        string payload,
        Guid operationNetUid) {
        if (operationNetUid == Guid.Empty)
            throw new ArgumentException("A valid CRM operation identity is required.", nameof(operationNetUid));

        HttpRequestMessage requestMessage = new(HttpMethod.Post, crmApiUrl) {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        requestMessage.Headers.Add("Idempotency-Key", operationNetUid.ToString("D"));
        return requestMessage;
    }

    private void QueueEcommerceSaleUpdate(string crmApiUrl, string payload, string operationName) {
        Guid operationNetUid = Guid.NewGuid();
        BackgroundSyncRunner.Run(async cancellationToken => {
            using HttpClient httpClient = _httpClientFactory.CreateClient(
                EcommerceInternalHttpClientDefaults.ClientName);
            using HttpRequestMessage requestMessage =
                CreateEcommerceSaleUpdateRequest(crmApiUrl, payload, operationNetUid);

            HttpResponseMessage responseMessage =
                await httpClient.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if (responseMessage.IsSuccessStatusCode) return;

            using (responseMessage) {
                string responseContent = await responseMessage.Content.ReadAsStringAsync(cancellationToken);
                string responseErrorMessage = ExtractErrorMessage(responseContent);
                throw new Exception(responseErrorMessage);
            }
        }, operationName);
    }

    public Task<CheckoutResult> GenerateNewOrderAndSaleFromClientShoppingCart(
        Guid clientNetId,
        bool withVat,
        CheckoutAttempt attempt) {
        CheckoutRequest request = new(CartCheckoutOperation, attempt, clientNetId, clientNetId, withVat);

        return Task.FromResult(_checkoutExecutor.Execute(request, connection => {
            IClientShoppingCartRepository shoppingCartRepository =
                _clientRepositoriesFactory.NewClientShoppingCartRepository(connection);

            (ClientAgreement selectedClientAgreement, Workplace workplace) = ShopClientAgreements.ResolveWithWorkplace(
                clientNetId,
                _clientRepositoriesFactory.NewClientAgreementRepository(connection),
                _clientRepositoriesFactory.NewWorkplaceRepository(connection));
            bool isVatCart = selectedClientAgreement.Agreement.WithVATAccounting;

            ClientShoppingCart clientShoppingCart = CheckoutLocks.LockShoppingCart(
                connection,
                shoppingCartRepository.GetByClientAgreementNetId(selectedClientAgreement.NetUid, isVatCart, workplace?.Id),
                () => shoppingCartRepository.GetByClientAgreementNetId(selectedClientAgreement.NetUid, isVatCart, workplace?.Id));

            if (clientShoppingCart == null || !clientShoppingCart.OrderItems.Any())
                throw new ArgumentException("You need to add products first.");

            Guid managedClientNetId = workplace == null
                ? clientNetId
                : _clientRepositoriesFactory.NewClientRepository(connection).GetByIdWithRegionCode(workplace.MainClientId)?.NetUid
                  ?? clientNetId;

            IReadOnlyList<StockReservationReconciliationRow> reconciliationBefore =
                CheckoutStockReconciliation.Snapshot(_productRepositoriesFactory, connection, clientShoppingCart.OrderItems.Select(item => item.Id));

            Order order = new() {
                OrderSource = OrderSource.Shop,
                OrderStatus = OrderStatus.NewOrderCart,
                UserId = _userRepositoriesFactory.NewUserRepository(connection).GetManagerOrGBAIdByClientNetId(managedClientNetId),
                ClientAgreement = _clientRepositoriesFactory
                    .NewClientAgreementRepository(connection)
                    .GetByIdWithAgreementAndOrganization(clientShoppingCart.ClientAgreementId)
            };

            if (order.ClientAgreement?.Agreement?.Organization == null)
                throw new ShopRejectionException(ShopRejection.AgreementRequired, ShopClientAgreements.RequiredMessage);

            order.ClientAgreementId = order.ClientAgreement.Id;

            order.Id = _saleRepositoriesFactory
                .NewOrderRepository(connection)
                .Add(order);

            CheckoutLocks.ClaimCartItems(connection, clientShoppingCart, order.Id);

            Sale sale = new() {
                ClientAgreementId = order.ClientAgreementId,
                OrderId = order.Id,
                UserId = order.UserId,
                IsVatSale = clientShoppingCart.IsVatCart,
                WorkplaceId = workplace?.Id,
                BaseLifeCycleStatusId =
                    _saleRepositoriesFactory
                        .NewBaseLifeCycleStatusRepository(connection)
                        .Add(
                            new BaseLifeCycleStatus {
                                SaleLifeCycleType = SaleLifeCycleType.New
                            }
                        ),
                BaseSalePaymentStatusId =
                    _saleRepositoriesFactory
                        .NewBaseSalePaymentStatusRepository(connection)
                        .Add(
                            new BaseSalePaymentStatus {
                                SalePaymentStatusType = SalePaymentStatusType.NotPaid
                            }
                        )
            };

            sale.SaleNumberId = CheckoutSaleNumbers.Add(
                connection,
                _saleRepositoriesFactory.NewSaleNumberRepository(connection),
                order.ClientAgreement.Agreement.Organization);

            ISaleRepository saleRepository = _saleRepositoriesFactory.NewSaleRepository(connection);

            sale.Id = saleRepository.Add(sale);

            Sale createdSale = saleRepository.GetById(sale.Id);

            CheckoutStockReconciliation.Verify(
                _productRepositoriesFactory,
                _connectionFactory,
                connection,
                reconciliationBefore,
                CheckoutStockReconciliation.OrderItemIds(_productRepositoriesFactory, connection, order.Id),
                "shop:" + CartCheckoutOperation,
                attempt.IdempotencyKey,
                clientNetId);

            BackgroundSyncRunner.Run(async cancellationToken => {
                string saleSyncCrmUrl;

                if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                    EcommerceCrmConfig data = ReadEcommerceCrmConfig();

#if DEBUG
                    saleSyncCrmUrl = $"{data.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/sales/sync/new?netId={createdSale.NetUid.ToString()}";
#else
                    saleSyncCrmUrl = $"{data.CrmServerUrlRelease}/api/v1/{CultureInfo.CurrentCulture}/sales/sync/new?netId={createdSale.NetUid.ToString()}";
#endif
                } else {
                    throw new InvalidOperationException("CRM endpoint is not configured.");
                }

                using HttpClient httpClient = _httpClientFactory.CreateClient(
                    EcommerceInternalHttpClientDefaults.ClientName);
                await httpClient.PostAsync(saleSyncCrmUrl, null, cancellationToken);
            }, "Order sale sync");

            return CheckoutSaleResponse.From(createdSale);
        }));
    }

    /// <summary>
    /// Totals for the cart / checkout preview. The endpoint that calls this is anonymous, so every
    /// price in the request body is untrusted input and is discarded: each line is re-resolved from
    /// the database through the same authoritative path checkout uses - the retail
    /// storage/agreement for anonymous callers, the caller's own agreement when signed in. The
    /// browser only chooses the product and the quantity, never the price, discount, VAT or FX rate.
    /// The running totals also start from zero so a caller cannot seed them.
    /// </summary>
    public Task<Order> DynamicallyCalculateTotalPrices(Order order, Guid clientNetId) {
        if (order?.OrderItems == null || order.OrderItems.Count == 0)
            throw new ArgumentException("Order must contain between 1 and 100 items.");
        if (order.OrderItems.Count > 100)
            throw new ArgumentException("Order must contain between 1 and 100 items.");
        if (order.OrderItems.Any(orderItem => !HasProductReference(orderItem)))
            throw new ArgumentException("Every order item must reference a valid product.");

        using IDbConnection connection = _connectionFactory.NewSqlConnection();

        IClientAgreementRepository clientAgreementRepository =
            _clientRepositoriesFactory.NewClientAgreementRepository(connection);

        ClientAgreement clientAgreement = clientNetId == Guid.Empty
            ? null
            : ShopClientAgreements.Resolve(clientAgreementRepository, clientNetId);

        Storage storage = null;
        ClientAgreement retailAgreement = null;
        bool withVat = false;

        if (clientAgreement == null) {
            storage = _storageRepositoryFactory
                .NewStorageRepository(connection)
                .GetWithHighestPriority();
            if (storage == null || !storage.OrganizationId.HasValue)
                throw new InvalidOperationException("Retail storage is not configured.");

            withVat = storage.ForVatProducts;
            retailAgreement = GetRetailAgreement(connection, storage, withVat);
        }

        decimal totalAmount = 0m;
        decimal totalAmountLocal = 0m;
        decimal overLordTotalAmount = 0m;
        decimal overLordTotalAmountLocal = 0m;

        foreach (OrderItem orderItem in order.OrderItems) {
            if (retailAgreement != null)
                ApplyAuthoritativeRetailProduct(connection, storage, retailAgreement, orderItem);
            else
                ApplyAuthoritativeClientProduct(connection, clientAgreement, orderItem);

            if (orderItem.OverLordQty <= 0) orderItem.OverLordQty = orderItem.Qty;

            orderItem.OverLordTotalAmount = EcommerceLinePricing.Amount(
                EcommerceLinePricing.UnroundedLine(orderItem.PricePerItem, orderItem.OverLordQty));
            orderItem.OverLordTotalAmountLocal = EcommerceLinePricing.Amount(
                EcommerceLinePricing.UnroundedLine(orderItem.Product.CurrentLocalPrice, orderItem.OverLordQty));

            totalAmount += EcommerceLinePricing.UnroundedLine(orderItem.PricePerItem, orderItem.Qty);
            totalAmountLocal += EcommerceLinePricing.UnroundedLine(orderItem.Product.CurrentLocalPrice, orderItem.Qty);
            overLordTotalAmount += EcommerceLinePricing.UnroundedLine(orderItem.PricePerItem, orderItem.OverLordQty);
            overLordTotalAmountLocal += EcommerceLinePricing.UnroundedLine(orderItem.Product.CurrentLocalPrice, orderItem.OverLordQty);
        }

        order.TotalAmount = EcommerceLinePricing.Amount(totalAmount);
        order.TotalAmountLocal = EcommerceLinePricing.Amount(totalAmountLocal);
        order.OverLordTotalAmount = EcommerceLinePricing.Amount(overLordTotalAmount);
        order.OverLordTotalAmountLocal = EcommerceLinePricing.Amount(overLordTotalAmountLocal);

        return Task.FromResult(order);
    }

    public CheckoutResult FindInvoiceCheckoutReplay(Guid clientNetId, bool withVat, CheckoutAttempt attempt) {
        return _checkoutExecutor.FindReplay(
            new CheckoutRequest(InvoiceCheckoutOperation, attempt, clientNetId, clientNetId, withVat));
    }

    public Task<CheckoutResult> GenerateNewSaleWithInvoice(
        Sale requestedSale,
        Guid clientNetId,
        bool isWorkplace,
        bool withVatRequested,
        CheckoutAttempt attempt) {
        ValidateSaleComment(requestedSale);

        CheckoutRequest request = new(InvoiceCheckoutOperation, attempt, clientNetId, clientNetId, withVatRequested);
        Func<Sale> nextSale = CheckoutRetry.AttemptInput(requestedSale);

        return Task.FromResult(_checkoutExecutor.Execute(request, connection => {
            Sale requested = nextSale();
            IOrderItemRepository orderItemRepository = _saleRepositoriesFactory.NewOrderItemRepository(connection);
            IProductAvailabilityRepository productAvailabilityRepository = _productRepositoriesFactory.NewProductAvailabilityRepository(connection);
            IProductReservationRepository productReservationRepository = _productRepositoriesFactory.NewProductReservationRepository(connection);

            ClientAgreement selectedClientAgreement = isWorkplace
                ? _clientRepositoriesFactory.NewClientAgreementRepository(connection).GetSelectedByWorkplaceNetId(clientNetId)
                : ShopClientAgreements.Resolve(_clientRepositoriesFactory.NewClientAgreementRepository(connection), clientNetId);
            if (selectedClientAgreement?.Agreement?.Organization == null)
                throw new ShopRejectionException(ShopRejection.AgreementRequired, ShopClientAgreements.RequiredMessage);

            bool withVat = selectedClientAgreement.Agreement.WithVATAccounting;

            if (requested?.Order?.OrderItems == null ||
                requested.Order.OrderItems.Count == 0 ||
                requested.Order.OrderItems.Count > 100)
                throw new ArgumentException("Order must contain between 1 and 100 items.");

            decimal cashOnDeliveryAmount = requested.IsCashOnDelivery ? requested.CashOnDeliveryAmount : 0m;
            if (cashOnDeliveryAmount < 0m || cashOnDeliveryAmount > MaxCashOnDeliveryAmount)
                throw new ArgumentException("Cash on delivery amount is invalid.");

            Sale sale = NewShopSale(requested.Comment);
            sale.IsCashOnDelivery = requested.IsCashOnDelivery;
            sale.CashOnDeliveryAmount = cashOnDeliveryAmount;
            sale.HasDocuments = requested.HasDocuments;
            sale.Order = new Order();

            if (requested.DeliveryRecipient != null && requested.DeliveryRecipient.NetUid != Guid.Empty) {
                if (!CheckoutTransaction.Suppressed(() =>
                        _clientResourceAccessService.CanAccessDeliveryRecipient(clientNetId, requested.DeliveryRecipient.NetUid)))
                    throw new ShopRejectionException(ShopRejection.DeliveryRecipientInvalid, "Delivery recipient is invalid.");

                DeliveryRecipient recipient = _deliveryRepositoriesFactory
                    .NewDeliveryRecipientRepository(connection)
                    .GetByNetId(requested.DeliveryRecipient.NetUid);
                sale.DeliveryRecipient = recipient;
                sale.DeliveryRecipientId = recipient.Id;
            } else if (requested.DeliveryRecipientId.HasValue) {
                throw new ShopRejectionException(ShopRejection.DeliveryRecipientInvalid, "Delivery recipient is invalid.");
            } else {
                sale.DeliveryRecipient = NewDeliveryRecipient(requested.DeliveryRecipient);
            }

            if (requested.DeliveryRecipientAddress != null && requested.DeliveryRecipientAddress.NetUid != Guid.Empty) {
                if (!CheckoutTransaction.Suppressed(() =>
                        _clientResourceAccessService.CanAccessDeliveryRecipientAddress(clientNetId, requested.DeliveryRecipientAddress.NetUid)))
                    throw new ShopRejectionException(ShopRejection.DeliveryAddressInvalid, "Delivery recipient address is invalid.");

                DeliveryRecipientAddress address = _deliveryRepositoriesFactory
                    .NewDeliveryRecipientAddressRepository(connection)
                    .GetByNetId(requested.DeliveryRecipientAddress.NetUid);
                if (sale.DeliveryRecipient == null ||
                    address.DeliveryRecipientId != sale.DeliveryRecipient.Id)
                    throw new ShopRejectionException(ShopRejection.DeliveryAddressInvalid, "Delivery recipient address is invalid.");

                sale.DeliveryRecipientAddress = address;
                sale.DeliveryRecipientAddressId = address.Id;
            } else if (requested.DeliveryRecipientAddressId.HasValue) {
                throw new ShopRejectionException(ShopRejection.DeliveryAddressInvalid, "Delivery recipient address is invalid.");
            } else {
                sale.DeliveryRecipientAddress = NewDeliveryRecipientAddress(requested.DeliveryRecipientAddress);
            }

            sale.Transporter = ResolveRequestedTransporter(connection, requested);
            sale.TransporterId = sale.Transporter?.Id;

            Order order = new() {
                OrderSource = OrderSource.Shop,
                OrderStatus = OrderStatus.NewOrderCart,
                ClientAgreement = selectedClientAgreement
            };

            order.ClientAgreementId = order.ClientAgreement.Id;

            Workplace workplace = null;

            if (isWorkplace) workplace = _clientRepositoriesFactory.NewWorkplaceRepository(connection).GetByNetIdWithClient(clientNetId);

            Client client = isWorkplace
                ? workplace.MainClient
                : _clientRepositoriesFactory.NewClientRepository(connection).GetByNetIdWithRegionCode(clientNetId);


            IClientShoppingCartRepository shoppingCartRepository =
                _clientRepositoriesFactory.NewClientShoppingCartRepository(connection);

            ClientShoppingCart currentCart = CheckoutLocks.LockShoppingCart(
                connection,
                shoppingCartRepository.GetByClientAgreementNetId(
                    selectedClientAgreement.NetUid,
                    withVat,
                    workplace?.Id),
                () => shoppingCartRepository.GetByClientAgreementNetId(
                    selectedClientAgreement.NetUid,
                    withVat,
                    workplace?.Id));

            if (currentCart == null || currentCart.OrderItems.Count == 0)
                throw new ArgumentException("The current shopping cart is empty.");

            IReadOnlyList<StockReservationReconciliationRow> reconciliationBefore =
                CheckoutStockReconciliation.Snapshot(_productRepositoriesFactory, connection, currentCart.OrderItems.Select(item => item.Id));

            Dictionary<Guid, double> observedCartQuantities = currentCart.OrderItems
                .GroupBy(item => item.NetUid)
                .ToDictionary(group => group.Key, group => group.First().Qty);

            HashSet<Guid> requestedItemNetIds = new();
            List<OrderItem> authorizedOrderItems = new();
            foreach (OrderItem requestedItem in requested.Order.OrderItems) {
                if (requestedItem == null || requestedItem.NetUid == Guid.Empty ||
                    !requestedItemNetIds.Add(requestedItem.NetUid))
                    throw new ArgumentException("Order item is invalid.");

                OrderItem cartItem = currentCart.OrderItems
                    .SingleOrDefault(item => item.NetUid == requestedItem.NetUid);
                if (cartItem == null)
                    throw new ShopRejectionException(ShopRejection.CartLineNotFound, "Order item is not part of the current shopping cart.");

                ApplyAuthoritativeClientProduct(connection, selectedClientAgreement, cartItem);
                authorizedOrderItems.Add(cartItem);
            }

            sale.Order.OrderItems = authorizedOrderItems.ToHashSet();

            CheckoutLocks.LockProductStock(connection, sale.Order.OrderItems.Select(item => item.ProductId));

            order.Id = _saleRepositoriesFactory
                .NewOrderRepository(connection)
                .Add(order);

            foreach (OrderItem orderItem in sale.Order.OrderItems.Where(i => !i.IsNew() && i.Qty > 0))
                if (currentCart.OrderItems.Any(i => i.Id.Equals(orderItem.Id))) {
                    OrderItem fromCartItem = currentCart.OrderItems.First(i => i.Id.Equals(orderItem.Id));

                    orderItem.ClientShoppingCartId = null;
                    orderItem.OrderId = order.Id;

                    if (!observedCartQuantities.TryGetValue(orderItem.NetUid, out double observedQty))
                        throw new CheckoutConflictException(CheckoutConflictException.CartChangedMessage);

                    CheckoutLocks.ClaimCartItem(connection, currentCart.Id, orderItem, observedQty, order.Id);

                    if (fromCartItem.Qty.Equals(orderItem.Qty)) {
                        orderItemRepository.Update(orderItem);
                    } else {
                        if (fromCartItem.Qty > orderItem.Qty) {
                            double toDecreaseAmount = fromCartItem.Qty - orderItem.Qty;

                            fromCartItem.Qty -= orderItem.Qty;

                            orderItemRepository.Update(fromCartItem);

                            IEnumerable<ProductReservation> reservations =
                                productReservationRepository
                                    .GetAllByOrderItemIdWithAvailability(
                                        fromCartItem.Id
                                    );

                            List<Tuple<ProductReservation, double>> usedReservations = new();

                            foreach (ProductReservation reservation in reservations) {
                                if (toDecreaseAmount.Equals(0d)) break;

                                if (reservation.Qty >= toDecreaseAmount) {
                                    usedReservations.Add(new Tuple<ProductReservation, double>(reservation, toDecreaseAmount));

                                    reservation.Qty -= toDecreaseAmount;

                                    toDecreaseAmount = 0d;

                                    if (reservation.Qty > 0)
                                        productReservationRepository.Update(reservation);
                                    else
                                        productReservationRepository.Delete(reservation.NetUid);
                                } else {
                                    usedReservations.Add(new Tuple<ProductReservation, double>(reservation, reservation.Qty));

                                    toDecreaseAmount -= reservation.Qty;

                                    productReservationRepository.Delete(reservation.NetUid);
                                }
                            }

                            orderItem.Id = orderItemRepository.Add(orderItem);

                            foreach ((ProductReservation productReservation, double usedQty) in usedReservations) {
                                ProductReservation reservation =
                                    productReservationRepository
                                        .GetByOrderItemAndProductAvailabilityIds(
                                            orderItem.Id,
                                            productReservation.ProductAvailabilityId
                                        );

                                if (reservation != null) {
                                    reservation.Qty += usedQty;

                                    productReservationRepository.Update(reservation);
                                } else {
                                    productReservationRepository.Add(new ProductReservation {
                                        ProductAvailabilityId = productReservation.ProductAvailabilityId,
                                        OrderItemId = orderItem.Id,
                                        Qty = usedQty
                                    });
                                }
                            }
                        } else {
                            IEnumerable<ProductAvailability> productAvailabilities =
                                productAvailabilityRepository
                                    .GetForEcommercePurchase(
                                        orderItem.ProductId,
                                        order.ClientAgreement.Agreement.Organization.Id);

                            double toDecreaseAmount = orderItem.Qty - fromCartItem.Qty;

                            fromCartItem.Qty = 0d;

                            orderItemRepository.Update(fromCartItem);

                            double sellableQuantity = productAvailabilities.Sum(a => Math.Max(0d, a.Amount));
                            if (sellableQuantity < toDecreaseAmount) {
                                orderItem.Qty -= toDecreaseAmount - sellableQuantity;

                                toDecreaseAmount = sellableQuantity;
                            }

                            orderItem.Id = orderItemRepository.Add(orderItem);

                            IEnumerable<ProductReservation> reservations =
                                productReservationRepository
                                    .GetAllByOrderItemIdWithAvailability(
                                        fromCartItem.Id
                                    );

                            foreach (ProductReservation reservation in reservations) {
                                reservation.OrderItemId = orderItem.Id;

                                productReservationRepository.Update(reservation);
                            }

                            foreach (ProductAvailability productAvailability in productAvailabilities.Where(a => a.Amount > 0)) {
                                if (toDecreaseAmount.Equals(0d)) break;

                                double amountBefore = productAvailability.Amount;

                                ProductReservation reservation =
                                    productReservationRepository
                                        .GetByOrderItemAndProductAvailabilityIds(
                                            orderItem.Id,
                                            productAvailability.Id
                                        );

                                if (productAvailability.Amount >= toDecreaseAmount) {
                                    productAvailability.Amount -= toDecreaseAmount;

                                    if (reservation != null) {
                                        reservation.Qty += toDecreaseAmount;

                                        productReservationRepository.Update(reservation);
                                    } else {
                                        productReservationRepository.Add(new ProductReservation {
                                            ProductAvailabilityId = productAvailability.Id,
                                            OrderItemId = orderItem.Id,
                                            Qty = toDecreaseAmount
                                        });
                                    }

                                    toDecreaseAmount = 0d;
                                } else {
                                    if (reservation != null) {
                                        reservation.Qty += productAvailability.Amount;

                                        productReservationRepository.Update(reservation);
                                    } else {
                                        productReservationRepository.Add(new ProductReservation {
                                            ProductAvailabilityId = productAvailability.Id,
                                            OrderItemId = orderItem.Id,
                                            Qty = productAvailability.Amount,
                                            RegionCode = client.RegionCode != null ? client.RegionCode.Value : string.Empty
                                        });
                                    }

                                    toDecreaseAmount -= productAvailability.Amount;

                                    productAvailability.Amount = 0d;
                                }

                                productAvailabilityRepository.DecreaseAmount(productAvailability, amountBefore - productAvailability.Amount);
                            }
                        }
                    }
                } else {
                    orderItem.ClientShoppingCartId = null;
                    orderItem.OrderId = order.Id;

                    orderItemRepository.Update(orderItem);
                }

            foreach (OrderItem orderItem in sale.Order.OrderItems.Where(i => i.IsNew())) {
                orderItem.ClientShoppingCartId = null;
                orderItem.OrderId = order.Id;
                orderItem.ProductId = orderItem.Product.Id;

                IEnumerable<ProductAvailability> productAvailabilities =
                    productAvailabilityRepository
                        .GetForEcommercePurchase(
                            orderItem.ProductId,
                            order.ClientAgreement.Agreement.Organization.Id);

                if (!productAvailabilities.Any()) continue;

                double sellableQuantity = productAvailabilities.Sum(a => Math.Max(0d, a.Amount));
                if (sellableQuantity < orderItem.Qty) orderItem.Qty = sellableQuantity;

                double toDecreaseQty = orderItem.Qty;

                orderItem.Id = orderItemRepository.Add(orderItem);

                foreach (ProductAvailability productAvailability in productAvailabilities.Where(a => a.Amount > 0)) {
                    if (toDecreaseQty.Equals(0d)) break;

                    double amountBefore = productAvailability.Amount;

                    if (productAvailability.Amount >= toDecreaseQty) {
                        productReservationRepository
                            .Add(new ProductReservation {
                                OrderItemId = orderItem.Id,
                                ProductAvailabilityId = productAvailability.Id,
                                Qty = toDecreaseQty
                            });

                        productAvailability.Amount -= toDecreaseQty;

                        toDecreaseQty = 0d;
                    } else {
                        productReservationRepository
                            .Add(new ProductReservation {
                                OrderItemId = orderItem.Id,
                                ProductAvailabilityId = productAvailability.Id,
                                Qty = productAvailability.Amount
                            });

                        toDecreaseQty -= productAvailability.Amount;

                        productAvailability.Amount = 0d;
                    }

                    productAvailabilityRepository.DecreaseAmount(productAvailability, amountBefore - productAvailability.Amount);
                }

                _reindexSignal.Request(orderItem.ProductId);

                BackgroundSyncRunner.Run(async cancellationToken => {
                    string saleSyncCrmUrl;

                    if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                        EcommerceCrmConfig data = ReadEcommerceCrmConfig();

#if DEBUG
                        saleSyncCrmUrl =
                            $"{data.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/products/sync/availability?netId={orderItem.Product.NetUid.ToString()}";
#else
                                saleSyncCrmUrl =
 $"{data.CrmServerUrlRelease}/api/v1/{CultureInfo.CurrentCulture}/products/sync/availability?netId={orderItem.Product.NetUid.ToString()}";
#endif
                    } else {
                        throw new InvalidOperationException("CRM endpoint is not configured.");
                    }

                    using HttpClient httpClient = _httpClientFactory.CreateClient(
                        EcommerceInternalHttpClientDefaults.ClientName);
                    await httpClient.PostAsync(saleSyncCrmUrl, null, cancellationToken);
                }, "Order invoice product availability sync");
            }

            sale.ClientAgreementId = order.ClientAgreementId;
            sale.OrderId = order.Id;
            sale.IsVatSale = currentCart.IsVatCart;
            sale.ChangedToInvoice = null;

            sale.BaseLifeCycleStatusId =
                _saleRepositoriesFactory
                    .NewBaseLifeCycleStatusRepository(connection)
                    .Add(
                        new BaseLifeCycleStatus {
                            SaleLifeCycleType = SaleLifeCycleType.New
                        }
                    );

            sale.BaseSalePaymentStatusId =
                _saleRepositoriesFactory
                    .NewBaseSalePaymentStatusRepository(connection)
                    .Add(
                        new BaseSalePaymentStatus {
                            SalePaymentStatusType = SalePaymentStatusType.NotPaid
                        }
                    );

            sale.SaleNumberId = CheckoutSaleNumbers.Add(
                connection,
                _saleRepositoriesFactory.NewSaleNumberRepository(connection),
                order.ClientAgreement.Agreement.Organization);

            if (isWorkplace) sale.WorkplaceId = workplace.Id;

            ISaleRepository saleRepository = _saleRepositoriesFactory.NewSaleRepository(connection);

            if (requested.CustomersOwnTtn != null && !requested.CustomersOwnTtn.IsEmpty())
                sale.CustomersOwnTtnId = saleRepository.AddCustomersOwnTtn(new CustomersOwnTtn {
                    Number = requested.CustomersOwnTtn.Number,
                    TtnPDFPath = requested.CustomersOwnTtn.TtnPDFPath
                });

            sale.Id = saleRepository.Add(sale);

            Sale createdSale = saleRepository.GetByIdWithCalculatedDynamicPrices(sale.Id);

            CheckoutStockReconciliation.Verify(
                _productRepositoriesFactory,
                _connectionFactory,
                connection,
                reconciliationBefore,
                CheckoutStockReconciliation.OrderItemIds(_productRepositoriesFactory, connection, order.Id)
                    .Concat(currentCart.OrderItems.Select(item => item.Id)),
                "shop:" + InvoiceCheckoutOperation,
                attempt.IdempotencyKey,
                clientNetId);

            BackgroundSyncRunner.Run(async cancellationToken => {
                string saleSyncCrmUrl;

                if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                    EcommerceCrmConfig data = ReadEcommerceCrmConfig();
#if DEBUG
                    saleSyncCrmUrl = $"{data.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/sales/sync/new?netId={createdSale.NetUid.ToString()}";
#else
                            saleSyncCrmUrl = $"{data.CrmServerUrlRelease}/api/v1/{CultureInfo.CurrentCulture}/sales/sync/new?netId={createdSale.NetUid.ToString()}";
#endif
                } else {
                    throw new InvalidOperationException("CRM endpoint is not configured.");
                }

                using HttpClient httpClient = _httpClientFactory.CreateClient(
                    EcommerceInternalHttpClientDefaults.ClientName);
                await httpClient.PostAsync(saleSyncCrmUrl, null, cancellationToken);
            }, "Order invoice sale sync");

            createdSale.DeliveryRecipient = sale.DeliveryRecipient;
            createdSale.DeliveryRecipientAddress = sale.DeliveryRecipientAddress;
            createdSale.Transporter = sale.Transporter;

            string crmApiUrl;

            if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                EcommerceCrmConfig data = ReadEcommerceCrmConfig();
#if DEBUG
                crmApiUrl = $"{data.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/sales/update/ecommerce";
#else
                        crmApiUrl = $"{data.CrmServerUrlRelease}/api/v1/{CultureInfo.CurrentCulture}/sales/update/ecommerce";
#endif
            } else {
                throw new InvalidOperationException("CRM endpoint is not configured.");
            }

            string payload = JsonSerializer.Serialize(createdSale);

            QueueEcommerceSaleUpdate(crmApiUrl, payload, "Order invoice sale update");

            return CheckoutSaleResponse.From(createdSale);
        }));
    }

    public async Task<RetailCheckoutResult> GenerateNewRetailSale(
        Sale requestedSale,
        Guid retailClientNetId,
        bool fullPayment,
        CheckoutAttempt attempt) {
        ValidateSaleComment(requestedSale);

        if (retailClientNetId == Guid.Empty)
            throw new ArgumentException("A valid retail client is required.");
        if (requestedSale?.Order?.OrderItems == null || requestedSale.Order.OrderItems.Count == 0 || requestedSale.Order.OrderItems.Count > 100)
            throw new ArgumentException("Order must contain between 1 and 100 items.");

        CheckoutRequest request = new(QuickCheckoutOperation, attempt, retailClientNetId, retailClientNetId, fullPayment);
        Func<Sale> nextSale = CheckoutRetry.AttemptInput(requestedSale);

        CheckoutResult result = _checkoutExecutor.Execute(request, connection => {
            Sale requested = nextSale();
            IOrderItemRepository orderItemRepository = _saleRepositoriesFactory.NewOrderItemRepository(connection);
            IProductAvailabilityRepository productAvailabilityRepository = _productRepositoriesFactory.NewProductAvailabilityRepository(connection);
            IProductReservationRepository productReservationRepository = _productRepositoriesFactory.NewProductReservationRepository(connection);
            IClientRepository clientRepository = _clientRepositoriesFactory.NewClientRepository(connection);
            IClientAgreementRepository clientAgreementRepository = _clientRepositoriesFactory.NewClientAgreementRepository(connection);
            IStorageRepository storageRepository = _storageRepositoryFactory.NewStorageRepository(connection);
            IMisplacedSaleRepository misplacedSaleRepository = _saleRepositoriesFactory.NewMisplacedSaleRepository(connection);
            IRetailClientRepository retailClientRepository = _retailClientRepositoriesFactory.NewRetailClientRepository(connection);

            Client clientForRetail = clientRepository.GetRetailClient();
            RetailClient retailClient = retailClientRepository.GetByNetId(retailClientNetId);
            if (retailClient == null)
                throw new ArgumentException("A valid retail client is required.");

            Storage storage = storageRepository
                .GetWithHighestPriority();
            if (storage == null || !storage.OrganizationId.HasValue)
                throw new InvalidOperationException("Retail storage is not configured.");

            Sale sale = NewShopSale(requested.Comment);
            sale.DeliveryRecipient = NewDeliveryRecipient(requested.DeliveryRecipient);
            sale.DeliveryRecipientAddress = NewDeliveryRecipientAddress(requested.DeliveryRecipientAddress);
            sale.Transporter = ResolveRequestedTransporter(connection, requested);
            sale.TransporterId = sale.Transporter?.Id;

            List<OrderItem> misplacedOrderItems = new();

            ClientAgreement clientAgreement =
                clientAgreementRepository.GetByClientNetIdWithOrWithoutVat(clientForRetail.NetUid, storage.OrganizationId.Value, storage.ForVatProducts);

            bool withVat = clientAgreement.Agreement.WithVATAccounting;

            Order order = new() {
                OrderSource = OrderSource.Shop,
                OrderStatus = OrderStatus.NewOrderCart,
                ClientAgreement = clientAgreement,
                ClientAgreementId = clientAgreement.Id
            };

            List<OrderItem> requestedOrderItems = requested.Order.OrderItems
                .Where(i => i.Qty > 0)
                .Select(ShopOrderLines.FromRequest)
                .ToList();

            foreach (OrderItem orderItem in requestedOrderItems)
                ApplyAuthoritativeRetailProduct(connection, storage, clientAgreement, orderItem);

            CheckoutLocks.LockProductStock(connection, requestedOrderItems.Select(item => item.ProductId));

            order.Id = _saleRepositoriesFactory
                .NewOrderRepository(connection)
                .Add(order);

            foreach (OrderItem orderItem in requestedOrderItems) {
                ProductAvailability productAvailability =
                    productAvailabilityRepository.GetByProductAndStorageIds(orderItem.ProductId, storage.Id);

                if (productAvailability == null || productAvailability.Amount <= 0) {
                    orderItem.IsMisplacedItem = true;
                    misplacedOrderItems.Add(orderItem);
                    continue;
                }

                if (productAvailability.Amount < orderItem.Qty) {
                    misplacedOrderItems.Add(new OrderItem {
                        IsValidForCurrentSale = true,
                        Product = orderItem.Product,
                        ProductId = orderItem.ProductId,
                        IsMisplacedItem = true,
                        Qty = orderItem.Qty - productAvailability.Amount,
                        OverLordQty = orderItem.Qty - productAvailability.Amount,
                        OrderedQty = orderItem.Qty - productAvailability.Amount,
                        PricePerItem = orderItem.PricePerItem,
                        ExchangeRateAmount = orderItem.ExchangeRateAmount,
                        TotalAmount = orderItem.PricePerItem * LegacyNumeric.ToDecimal(orderItem.Qty - productAvailability.Amount),
                        TotalAmountLocal = orderItem.Product.CurrentLocalPrice * LegacyNumeric.ToDecimal(orderItem.Qty - productAvailability.Amount),
                        Vat = orderItem.Vat
                    });

                    orderItem.Qty = productAvailability.Amount;
                }

                orderItem.ClientShoppingCartId = null;
                orderItem.OrderId = order.Id;
                orderItem.ProductId = orderItem.Product.Id;

                double toDecreaseQty = orderItem.Qty;

                orderItem.Id = orderItemRepository.Add(orderItem);

                if (productAvailability.Amount > 0 && !toDecreaseQty.Equals(0d)) {
                    double amountBefore = productAvailability.Amount;

                    if (productAvailability.Amount >= toDecreaseQty) {
                        productReservationRepository
                            .Add(new ProductReservation {
                                OrderItemId = orderItem.Id,
                                ProductAvailabilityId = productAvailability.Id,
                                Qty = toDecreaseQty
                            });

                        productAvailability.Amount -= toDecreaseQty;
                    } else {
                        productReservationRepository
                            .Add(new ProductReservation {
                                OrderItemId = orderItem.Id,
                                ProductAvailabilityId = productAvailability.Id,
                                Qty = productAvailability.Amount
                            });

                        productAvailability.Amount = 0d;
                    }

                    productAvailabilityRepository.DecreaseAmount(productAvailability, amountBefore - productAvailability.Amount);
                }

                _reindexSignal.Request(orderItem.ProductId);

                BackgroundSyncRunner.Run(async cancellationToken => {
                    string saleSyncCrmUrl;

                    if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                        EcommerceCrmConfig data = ReadEcommerceCrmConfig();

#if DEBUG
                        saleSyncCrmUrl =
                            $"{data.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/products/sync/availability?netId={orderItem.Product.NetUid.ToString()}";
#else
                                saleSyncCrmUrl =
 $"{data.CrmServerUrlRelease}/api/v1/{CultureInfo.CurrentCulture}/products/sync/availability?netId={orderItem.Product.NetUid.ToString()}";
#endif
                    } else {
                        throw new InvalidOperationException("CRM endpoint is not configured.");
                    }

                    using HttpClient httpClient = _httpClientFactory.CreateClient(
                        EcommerceInternalHttpClientDefaults.ClientName);
                    await httpClient.PostAsync(saleSyncCrmUrl, null, cancellationToken);
                }, "Retail sale product availability sync");
            }

            sale.ClientAgreementId = order.ClientAgreementId;
            sale.OrderId = order.Id;
            sale.IsVatSale = withVat;
            sale.IsFullPayment = fullPayment;
            sale.ChangedToInvoice = null;
            sale.RetailClientId = retailClient.Id;

            sale.BaseLifeCycleStatusId =
                _saleRepositoriesFactory
                    .NewBaseLifeCycleStatusRepository(connection)
                    .Add(
                        new BaseLifeCycleStatus {
                            SaleLifeCycleType = SaleLifeCycleType.New
                        }
                    );

            sale.BaseSalePaymentStatusId =
                _saleRepositoriesFactory
                    .NewBaseSalePaymentStatusRepository(connection)
                    .Add(
                        new BaseSalePaymentStatus {
                            SalePaymentStatusType = SalePaymentStatusType.NotPaid
                        }
                    );

            sale.SaleNumberId = CheckoutSaleNumbers.Add(
                connection,
                _saleRepositoriesFactory.NewSaleNumberRepository(connection),
                order.ClientAgreement.Agreement.Organization);

            ISaleRepository saleRepository = _saleRepositoriesFactory.NewSaleRepository(connection);

            sale.Id = saleRepository.Add(sale);

            Sale createdSale = saleRepository.GetByIdWithCalculatedDynamicPrices(sale.Id);

            CheckoutStockReconciliation.Verify(
                _productRepositoriesFactory,
                _connectionFactory,
                connection,
                Array.Empty<StockReservationReconciliationRow>(),
                CheckoutStockReconciliation.OrderItemIds(_productRepositoriesFactory, connection, order.Id),
                "shop:" + QuickCheckoutOperation,
                attempt.IdempotencyKey,
                retailClientNetId);

            if (misplacedOrderItems.Any()) {
                long misplacedSaleId = misplacedSaleRepository.Add(new MisplacedSale { RetailClientId = retailClient.Id });

                misplacedOrderItems.ForEach(o => {
                    o.MisplacedSaleId = misplacedSaleId;
                    o.ProductId = o.Product.Id;
                });

                orderItemRepository.Add(misplacedOrderItems);

                MisplacedSale misplacedSale = misplacedSaleRepository.GetById(misplacedSaleId);

                misplacedSale.SaleId = sale.Id;
                createdSale.MisplacedSaleId = misplacedSaleId;

                misplacedSaleRepository.Update(misplacedSale);
                saleRepository.Update(createdSale);
            }

            BackgroundSyncRunner.Run(async cancellationToken => {
                string saleSyncCrmUrl;

                if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                    EcommerceCrmConfig data = ReadEcommerceCrmConfig();

#if DEBUG
                    saleSyncCrmUrl = $"{data.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/sales/sync/new?netId={createdSale.NetUid.ToString()}";
#else
                            saleSyncCrmUrl = $"{data.CrmServerUrlRelease}/api/v1/{CultureInfo.CurrentCulture}/sales/sync/new?netId={createdSale.NetUid.ToString()}";
#endif
                } else {
                    throw new InvalidOperationException("CRM endpoint is not configured.");
                }

                using HttpClient httpClient = _httpClientFactory.CreateClient(
                    EcommerceInternalHttpClientDefaults.ClientName);
                await httpClient.PostAsync(saleSyncCrmUrl, null, cancellationToken);
            }, "Retail sale sync");

            createdSale.DeliveryRecipient = sale.DeliveryRecipient;
            createdSale.DeliveryRecipientAddress = sale.DeliveryRecipientAddress;
            createdSale.Transporter = sale.Transporter;

            string crmApiUrl;

            if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                EcommerceCrmConfig data = ReadEcommerceCrmConfig();

#if DEBUG
                //crmApiUrl = $"http://localhost:35981/api/v1/{CultureInfo.CurrentCulture}/sales/update/ecommerce";
                crmApiUrl = $"{data.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/sales/update/ecommerce";
#else
                        crmApiUrl = $"{data.CrmServerUrlRelease}/api/v1/{CultureInfo.CurrentCulture}/sales/update/ecommerce";
#endif
            } else {
                throw new InvalidOperationException("CRM endpoint is not configured.");
            }

            string payload = JsonSerializer.Serialize(createdSale);


            QueueEcommerceSaleUpdate(crmApiUrl, payload, "Retail sale update");

            long statusId = _retailClientRepositoriesFactory.NewRetailPaymentStatusRepository(connection).Add(new RetailPaymentStatus {
                RetailPaymentStatusType = RetailPaymentStatusType.New
            });

            _retailClientRepositoriesFactory.NewRetailClientPaymentImageRepository(connection)
                .Add(new RetailClientPaymentImage {
                    RetailClientId = retailClient.Id,
                    SaleId = sale.Id,
                    RetailPaymentStatusId = statusId
                });

            return CheckoutSaleResponse.From(createdSale);
        });

        return new RetailCheckoutResult(
            await _paymentLinkService.GenerateSalePaymentInfoMessage(retailClientNetId, result.Sale.NetUid),
            result.IsReplay);
    }

    // Old 
    public async Task<string> GenerateNewQuickSaleWithInvoice(Sale sale, Guid retailClientNetId, bool fullPayment) {
        using IDbConnection connection = _connectionFactory.NewSqlConnection();
            IOrderItemRepository orderItemRepository = _saleRepositoriesFactory.NewOrderItemRepository(connection);
            IProductAvailabilityRepository productAvailabilityRepository = _productRepositoriesFactory.NewProductAvailabilityRepository(connection);
            IProductReservationRepository productReservationRepository = _productRepositoriesFactory.NewProductReservationRepository(connection);
            IClientRepository clientRepository = _clientRepositoriesFactory.NewClientRepository(connection);
            IClientAgreementRepository clientAgreementRepository = _clientRepositoriesFactory.NewClientAgreementRepository(connection);
            IStorageRepository storageRepository = _storageRepositoryFactory.NewStorageRepository(connection);
            IMisplacedSaleRepository misplacedSaleRepository = _saleRepositoriesFactory.NewMisplacedSaleRepository(connection);
            IRetailClientRepository retailClientRepository = _retailClientRepositoriesFactory.NewRetailClientRepository(connection);

            Client clientForRetail = clientRepository.GetRetailClient();
            RetailClient retailClient = retailClientRepository.GetByNetId(retailClientNetId);

            Storage storage = storageRepository
                .GetWithHighestPriority();

            ClientAgreement clientAgreement =
                clientAgreementRepository.GetByClientNetIdWithOrWithoutVat(clientForRetail.NetUid, storage.OrganizationId.Value, retailClient.EcommerceRegion.IsLocalPayment);

            bool withVat = clientAgreement.Agreement.WithVATAccounting;

            Order order = new() {
                OrderSource = OrderSource.Shop,
                OrderStatus = OrderStatus.NewOrderCart,
                ClientAgreement = clientAgreement
            };

            order.ClientAgreementId = order.ClientAgreement.Id;

            order.Id = _saleRepositoriesFactory
                .NewOrderRepository(connection)
                .Add(order);

            List<Storage> allStorages = storageRepository.GetAllNonDefectiveByCurrentLocale().ToList();

            List<Storage> storages = new(allStorages.Where(s => s.AvailableForReSale));
            storages.AddRange(allStorages.Where(e => e.OrganizationId.Equals(clientAgreement.Agreement.OrganizationId)));

            List<OrderItem> misplacedOrderItems = new();

            foreach (OrderItem orderItem in sale.Order.OrderItems) {
                if (!orderItem.IsMisplacedItem) continue;

                misplacedOrderItems.Add(orderItem);
            }

            sale.Order.OrderItems = sale.Order.OrderItems.Where(o => !o.IsMisplacedItem).ToImmutableHashSet();

            foreach (OrderItem orderItem in sale.Order.OrderItems.Where(i => i.IsNew() && i.Qty > 0)) {
                orderItem.ClientShoppingCartId = null;
                orderItem.OrderId = order.Id;
                orderItem.ProductId = orderItem.Product.Id;

                IEnumerable<ProductAvailability> productAvailabilities;

                if (withVat)
                    productAvailabilities =
                        productAvailabilityRepository
                            .GetByProductAndOrganizationIds(
                                orderItem.ProductId,
                                order.ClientAgreement.Agreement.Organization.Id,
                                true
                            );
                else
                    productAvailabilities = productAvailabilityRepository
                        .GetAllByProductAndStorageIds(
                            orderItem.ProductId,
                            storages.Select(e => e.Id).ToList());

                if (!productAvailabilities.Any()) continue;

                if (productAvailabilities.Sum(a => a.Amount) < orderItem.Qty) orderItem.Qty = productAvailabilities.Sum(a => a.Amount);

                double toDecreaseQty = orderItem.Qty;

                orderItem.Id = orderItemRepository.Add(orderItem);

                foreach (ProductAvailability productAvailability in productAvailabilities.Where(a => a.Amount > 0)) {
                    if (toDecreaseQty.Equals(0d)) break;

                    double amountBefore = productAvailability.Amount;

                    if (productAvailability.Amount >= toDecreaseQty) {
                        productReservationRepository
                            .Add(new ProductReservation {
                                OrderItemId = orderItem.Id,
                                ProductAvailabilityId = productAvailability.Id,
                                Qty = toDecreaseQty
                            });

                        productAvailability.Amount -= toDecreaseQty;

                        toDecreaseQty = 0d;
                    } else {
                        productReservationRepository
                            .Add(new ProductReservation {
                                OrderItemId = orderItem.Id,
                                ProductAvailabilityId = productAvailability.Id,
                                Qty = productAvailability.Amount
                            });

                        toDecreaseQty -= productAvailability.Amount;

                        productAvailability.Amount = 0d;
                    }

                    productAvailabilityRepository.DecreaseAmount(productAvailability, amountBefore - productAvailability.Amount);
                }

                _reindexSignal.Request(orderItem.ProductId);

                BackgroundSyncRunner.Run(async cancellationToken => {
                    string saleSyncCrmUrl;

                    if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                        EcommerceCrmConfig data = ReadEcommerceCrmConfig();

#if DEBUG
                        saleSyncCrmUrl =
                            $"{data.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/products/sync/availability?netId={orderItem.Product.NetUid.ToString()}";
#else
                                saleSyncCrmUrl =
 $"{data.CrmServerUrlRelease}/api/v1/{CultureInfo.CurrentCulture}/products/sync/availability?netId={orderItem.Product.NetUid.ToString()}";
#endif
                    } else {
                        throw new InvalidOperationException("CRM endpoint is not configured.");
                    }

                    using HttpClient httpClient = _httpClientFactory.CreateClient(
                        EcommerceInternalHttpClientDefaults.ClientName);
                    await httpClient.PostAsync(saleSyncCrmUrl, null, cancellationToken);
                }, "Quick sale product availability sync");
            }

            sale.ClientAgreementId = order.ClientAgreementId;
            sale.OrderId = order.Id;
            sale.IsVatSale = withVat;
            sale.IsFullPayment = fullPayment;
            sale.ChangedToInvoice = null;
            sale.RetailClientId = retailClient.Id;

            sale.BaseLifeCycleStatusId =
                _saleRepositoriesFactory
                    .NewBaseLifeCycleStatusRepository(connection)
                    .Add(
                        new BaseLifeCycleStatus {
                            SaleLifeCycleType = SaleLifeCycleType.New
                        }
                    );

            sale.BaseSalePaymentStatusId =
                _saleRepositoriesFactory
                    .NewBaseSalePaymentStatusRepository(connection)
                    .Add(
                        new BaseSalePaymentStatus {
                            SalePaymentStatusType = SalePaymentStatusType.NotPaid
                        }
                    );

            ISaleNumberRepository saleNumberRepository = _saleRepositoriesFactory.NewSaleNumberRepository(connection);

            SaleNumber lastSaleNumber = saleNumberRepository.GetLastRecordByOrganizationNetId(order.ClientAgreement.Agreement.Organization.NetUid);
            SaleNumber saleNumber;

            string currentMonth = MonthCodesResourceNames.GetCurrentMonthCode();

            try {
                if (lastSaleNumber != null && DateTime.Now.Year.Equals(lastSaleNumber.Created.Year)) {
                    saleNumber = new SaleNumber {
                        OrganizationId = order.ClientAgreement.Agreement.Organization.Id,
                        Value = $"{order.ClientAgreement.Agreement.Organization.Code}{currentMonth}"
                    };

                    saleNumber.Value +=
                        string.Format("{0:D8}",
                            Convert.ToInt32(
                                lastSaleNumber.Value.Substring(
                                    lastSaleNumber.Organization.Code.Length + currentMonth.Length,
                                    lastSaleNumber.Value.Length - (lastSaleNumber.Organization.Code.Length + currentMonth.Length)))
                            + 1);
                } else {
                    saleNumber = new SaleNumber {
                        OrganizationId = order.ClientAgreement.Agreement.Organization.Id,
                        Value = $"{order.ClientAgreement.Agreement.Organization.Code}{currentMonth}{string.Format("{0:D8}", 1)}"
                    };
                }
            } catch (FormatException) {
                saleNumber = new SaleNumber {
                    OrganizationId = order.ClientAgreement.Agreement.Organization.Id,
                    Value = $"{order.ClientAgreement.Agreement.Organization.Code}{currentMonth}{string.Format("{0:D8}", 1)}"
                };
            }

            sale.SaleNumberId = saleNumberRepository.Add(saleNumber);

            ISaleRepository saleRepository = _saleRepositoriesFactory.NewSaleRepository(connection);

            sale.Id = saleRepository.Add(sale);

            Sale createdSale = saleRepository.GetByIdWithCalculatedDynamicPrices(sale.Id);

            if (misplacedOrderItems.Any()) {
                long misplacedSaleId = misplacedSaleRepository.Add(new MisplacedSale { RetailClientId = retailClient.Id });

                misplacedOrderItems.ForEach(o => {
                    o.MisplacedSaleId = misplacedSaleId;
                    o.ProductId = o.Product.Id;
                });

                orderItemRepository.Add(misplacedOrderItems);

                MisplacedSale misplacedSale = misplacedSaleRepository.GetById(misplacedSaleId);

                misplacedSale.SaleId = sale.Id;
                createdSale.MisplacedSaleId = misplacedSaleId;

                misplacedSaleRepository.Update(misplacedSale);
                saleRepository.Update(createdSale);
            }

            BackgroundSyncRunner.Run(async cancellationToken => {
                string saleSyncCrmUrl;

                if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                    EcommerceCrmConfig data = ReadEcommerceCrmConfig();

#if DEBUG
                    saleSyncCrmUrl = $"{data.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/sales/sync/new?netId={createdSale.NetUid.ToString()}";
#else
                            saleSyncCrmUrl = $"{data.CrmServerUrlRelease}/api/v1/{CultureInfo.CurrentCulture}/sales/sync/new?netId={createdSale.NetUid.ToString()}";
#endif
                } else {
                    throw new InvalidOperationException("CRM endpoint is not configured.");
                }

                using HttpClient httpClient = _httpClientFactory.CreateClient(
                    EcommerceInternalHttpClientDefaults.ClientName);
                await httpClient.PostAsync(saleSyncCrmUrl, null, cancellationToken);
            }, "Quick sale sync");

            createdSale.DeliveryRecipient = sale.DeliveryRecipient;
            createdSale.DeliveryRecipientAddress = sale.DeliveryRecipientAddress;
            createdSale.Transporter = sale.Transporter;

            string crmApiUrl;

            if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                EcommerceCrmConfig data = ReadEcommerceCrmConfig();

#if DEBUG
                //crmApiUrl = $"http://localhost:35981/api/v1/{CultureInfo.CurrentCulture}/sales/update/ecommerce";
                crmApiUrl = $"{data.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/sales/update/ecommerce";
#else
                        crmApiUrl = $"{data.CrmServerUrlRelease}/api/v1/{CultureInfo.CurrentCulture}/sales/update/ecommerce";
#endif
            } else {
                throw new InvalidOperationException("CRM endpoint is not configured.");
            }

            string payload = JsonSerializer.Serialize(createdSale);


            QueueEcommerceSaleUpdate(crmApiUrl, payload, "Quick sale update");

            // sale = saleRepository.GetByNetId(createdSale.NetUid);

            long statusId = _retailClientRepositoriesFactory.NewRetailPaymentStatusRepository(connection).Add(new RetailPaymentStatus {
                RetailPaymentStatusType = RetailPaymentStatusType.New
            });

            _retailClientRepositoriesFactory.NewRetailClientPaymentImageRepository(connection)
                .Add(new RetailClientPaymentImage {
                    RetailClientId = retailClient.Id,
                    SaleId = sale.Id,
                    RetailPaymentStatusId = statusId
                });

            return await _paymentLinkService.GenerateSalePaymentInfoMessage(retailClientNetId, createdSale.NetUid);
    }

    public Task<List<OrderItem>> RemoveUnavailableProducts(List<OrderItem> orderItems, long retailClientId) {
        using IDbConnection connection = _connectionFactory.NewSqlConnection();
            IProductAvailabilityRepository productAvailabilityRepository = _productRepositoriesFactory.NewProductAvailabilityRepository(connection);
            IStorageRepository storageRepository = _storageRepositoryFactory.NewStorageRepository(connection);

            Storage storage = storageRepository
                .GetWithHighestPriority();
            if (storage == null || !storage.OrganizationId.HasValue)
                throw new InvalidOperationException("Retail storage is not configured.");

            ClientAgreement retailAgreement = GetRetailAgreement(
                connection,
                storage,
                storage.ForVatProducts);

            _ = retailClientId;

            foreach (OrderItem orderItem in orderItems) {
                ApplyAuthoritativeRetailProduct(connection, storage, retailAgreement, orderItem);

                ProductAvailability productAvailability = productAvailabilityRepository.GetByProductAndStorageIds(orderItem.ProductId, storage.Id);

                if (productAvailability == null || productAvailability.Amount <= 0)
                    orderItem.IsMisplacedItem = true;
            }

            return Task.FromResult(orderItems);
    }

    public async Task SendPaymentImageToCrm(Guid saleNetId, Guid clientNetId, PaymentConfirmationImageModel paymentImage) {
        if (saleNetId == Guid.Empty || clientNetId == Guid.Empty)
            throw new ArgumentException("A valid checkout is required.");

        using (IDbConnection authorizationConnection = _connectionFactory.NewSqlConnection()) {
            Sale sale = _saleRepositoriesFactory.NewSaleRepository(authorizationConnection).GetByNetId(saleNetId);
            if (sale?.RetailClient?.NetUid != clientNetId)
                throw new ArgumentException("A valid checkout is required.");
        }

        UriBuilder crmApiUrl;

            // URI

            if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                EcommerceCrmConfig data = ReadEcommerceCrmConfig();
#if DEBUG
                //crmApiUrl = new UriBuilder($"http://localhost:35981/api/v1/{CultureInfo.CurrentCulture}/sales/payment/save");
                crmApiUrl = new UriBuilder($"{data.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/sales/payment/save");
#else
                        crmApiUrl = new UriBuilder($"{data.CrmServerUrlRelease}/api/v1/{CultureInfo.CurrentCulture}/sales/payment/save");
#endif
            } else {
                throw new InvalidOperationException("CRM endpoint is not configured.");
            }

            crmApiUrl.Query = $"saleNetId={saleNetId}&clientNetId={clientNetId}";

            string payload = JsonSerializer.Serialize(paymentImage);

        using HttpClient httpClient = _httpClientFactory.CreateClient(
            EcommerceInternalHttpClientDefaults.ClientName);
        using HttpRequestMessage requestMessage = new(HttpMethod.Post, crmApiUrl.Uri) {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        using HttpResponseMessage responseMessage =
            await httpClient.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead);

        if (!responseMessage.IsSuccessStatusCode) {
            string responseContent = await responseMessage.Content.ReadAsStringAsync();
            string responseErrorMessage = ExtractErrorMessage(responseContent);
            throw new Exception(responseErrorMessage);
        }
    }

    public Task<SaleStatistic> GetSaleByNetId(Guid netId) {
        using IDbConnection connection = _connectionFactory.NewSqlConnection();
        ISaleRepository saleRepository = _saleRepositoriesFactory.NewSaleRepository(connection);

        Sale saleFromDb = saleRepository.GetByNetId(netId);

        CalculatePricingsForSaleWithDynamicPrices(saleFromDb, _exchangeRateRepositoriesFactory.NewExchangeRateRepository(connection),
            _currencyRepositoriesFactory.NewCurrencyRepository(connection));

        dynamic[] toReturnData = new dynamic[LifeCycleLineStatuses.STATUSES.Length];

        FormLifeCycleLine(saleRepository, saleFromDb.NetUid, toReturnData);

        List<SaleExchangeRate> saleExchangeRates = _saleRepositoriesFactory.NewSaleExchangeRateRepository(connection).GetAllBySaleNetId(saleFromDb.NetUid);

        SaleStatistic saleInfo = new() {
            Sale = saleFromDb,
            LifeCycleLine = toReturnData.ToList(),
            SaleExchangeRates = saleExchangeRates
        };

        return Task.FromResult(saleInfo);
    }

    private static EcommerceCrmConfig ReadEcommerceCrmConfig() {
        try {
            string configPath = NoltFolderManager.GetEcommerceCrmConfigJsonFilePath();
            if (!File.Exists(configPath)) {
                return new EcommerceCrmConfig();
            }

            return JsonSerializer.Deserialize<EcommerceCrmConfig>(File.ReadAllText(configPath), _jsonSerializerOptions)
                   ?? new EcommerceCrmConfig();
        } catch {
            return new EcommerceCrmConfig();
        }
    }

    private static string ExtractErrorMessage(string responseContent) {
        try {
            using JsonDocument document = JsonDocument.Parse(responseContent);
            if (document.RootElement.TryGetProperty("Message", out JsonElement messageElement)) {
                return messageElement.GetString() ?? "Request failed";
            }

            if (document.RootElement.TryGetProperty("message", out messageElement)) {
                return messageElement.GetString() ?? "Request failed";
            }
        } catch {
            // ignore parse errors and fallback to default message
        }

        return "Request failed";
    }

    private static void CalculatePricingsForSaleWithDynamicPrices(
        Sale sale,
        IExchangeRateRepository exchangeRateRepository,
        ICurrencyRepository currencyRepository) {
        decimal vatRate = LegacyNumeric.ToDecimal(sale.ClientAgreement.Agreement.Organization.VatRate?.Value ?? 0) / 100;

        Currency uah = currencyRepository.GetUAHCurrencyIfExists();

        decimal currentExchangeRateEurToUah = exchangeRateRepository.GetExchangeRateToEuroCurrency(uah);

        if (sale.BaseLifeCycleStatus.SaleLifeCycleType.Equals(SaleLifeCycleType.New))
            foreach (OrderItem orderItem in sale.Order.OrderItems) {
                orderItem.TotalAmount = decimal.Round(orderItem.Product.CurrentPrice * LegacyNumeric.ToDecimal(orderItem.Qty), 14, MidpointRounding.AwayFromZero);
                orderItem.TotalAmountLocal = orderItem.Product.CurrentLocalPrice * LegacyNumeric.ToDecimal(orderItem.Qty);

                orderItem.Product.CurrentPrice = decimal.Round(orderItem.Product.CurrentPrice, 14, MidpointRounding.AwayFromZero);
                orderItem.Product.CurrentLocalPrice = decimal.Round(orderItem.Product.CurrentLocalPrice, 14, MidpointRounding.AwayFromZero);
                orderItem.Product.CurrentPriceEurToUah = orderItem.Product.CurrentPrice * currentExchangeRateEurToUah;

                orderItem.TotalAmountEurToUah = orderItem.Product.CurrentPriceEurToUah * LegacyNumeric.ToDecimal(orderItem.Qty);

                orderItem.TotalAmount = decimal.Round(orderItem.TotalAmount, 14, MidpointRounding.AwayFromZero);
                orderItem.TotalAmountLocal = decimal.Round(orderItem.TotalAmountLocal, 14, MidpointRounding.AwayFromZero);
                orderItem.TotalAmountEurToUah = decimal.Round(orderItem.TotalAmountEurToUah, 14, MidpointRounding.AwayFromZero);

                if (sale.IsVatSale)
                    orderItem.TotalVat =
                        decimal.Round(
                            orderItem.TotalAmountLocal * (vatRate / (vatRate + 1)),
                            14,
                            MidpointRounding.AwayFromZero);
                ;
            }
        else
            foreach (OrderItem orderItem in sale.Order.OrderItems) {
                orderItem.TotalAmount =
                    decimal.Round(orderItem.PricePerItem * LegacyNumeric.ToDecimal(orderItem.Qty), 14, MidpointRounding.AwayFromZero);
                orderItem.TotalAmountLocal =
                    decimal.Round(
                        decimal.Round(orderItem.PricePerItem * LegacyNumeric.ToDecimal(orderItem.Qty), 14, MidpointRounding.AwayFromZero)
                        * orderItem.ExchangeRateAmount,
                        14,
                        MidpointRounding.AwayFromZero
                    );

                orderItem.Product.CurrentPriceEurToUah = orderItem.Product.CurrentPrice * currentExchangeRateEurToUah;
                orderItem.TotalAmountEurToUah = decimal.Round(orderItem.TotalAmountEurToUah, 14, MidpointRounding.AwayFromZero);
                orderItem.TotalAmountEurToUah = orderItem.Product.CurrentPriceEurToUah * LegacyNumeric.ToDecimal(orderItem.Qty);

                if (sale.IsVatSale)
                    orderItem.TotalVat =
                        decimal.Round(
                            orderItem.TotalAmountLocal * (vatRate / (vatRate + 1)),
                            14,
                            MidpointRounding.AwayFromZero);

                orderItem.Product.CurrentPrice = decimal.Round(orderItem.PricePerItem, 14, MidpointRounding.AwayFromZero);
                orderItem.Product.CurrentLocalPrice = decimal.Round(orderItem.Product.CurrentLocalPrice, 14, MidpointRounding.AwayFromZero);
            }

        sale.Order.TotalAmount = decimal.Round(sale.Order.OrderItems.Sum(o => o.TotalAmount), 14, MidpointRounding.AwayFromZero);
        sale.Order.TotalAmountLocal = decimal.Round(sale.Order.OrderItems.Sum(o => o.TotalAmountLocal), 14, MidpointRounding.AwayFromZero);
        sale.Order.TotalAmountEurToUah = decimal.Round(sale.Order.OrderItems.Sum(o => o.TotalAmountEurToUah), 14, MidpointRounding.AwayFromZero);
        sale.Order.TotalCount = sale.Order.OrderItems.Sum(o => o.Qty);

        if (sale.IsVatSale)
            sale.Order.TotalVat = sale.Order.TotalAmountLocal * (vatRate / (vatRate + 1));

        if (sale.SaleInvoiceDocument != null) {
            sale.SaleInvoiceDocument.ShippingAmount =
                decimal.Round(
                    sale.SaleInvoiceDocument.ShippingAmountEur * sale.SaleInvoiceDocument.ExchangeRateAmount,
                    14,
                    MidpointRounding.AwayFromZero
                );
            sale.SaleInvoiceDocument.ShippingAmountWithoutVat =
                decimal.Round(
                    sale.SaleInvoiceDocument.ShippingAmountEurWithoutVat * sale.SaleInvoiceDocument.ExchangeRateAmount,
                    14,
                    MidpointRounding.AwayFromZero
                );

            sale.SaleInvoiceDocument.ShippingAmountEur = decimal.Round(sale.SaleInvoiceDocument.ShippingAmountEur, 14, MidpointRounding.AwayFromZero);

            sale.Order.TotalAmount =
                decimal.Round(sale.Order.TotalAmount + sale.SaleInvoiceDocument.ShippingAmountEur, 14, MidpointRounding.AwayFromZero);
            sale.Order.TotalAmountLocal =
                decimal.Round(sale.Order.TotalAmountLocal + sale.SaleInvoiceDocument.ShippingAmount, 14, MidpointRounding.AwayFromZero);
        }

        sale.TotalAmount = sale.Order.TotalAmount;
        sale.TotalAmountLocal = sale.Order.TotalAmountLocal;
        sale.TotalCount = sale.Order.TotalCount;
        sale.TotalAmountEurToUah = sale.Order.TotalAmountEurToUah;
    }

    private static void FormLifeCycleLine(
        ISaleRepository saleRepository,
        Guid saleNetId,
        IList<dynamic> toReturnData) {
        List<dynamic> lifeCycleLine = saleRepository.GetSaleLifeCycleLine(saleNetId);

        for (int index = 0; index < LifeCycleLineStatuses.STATUSES.Length; index++) {
            dynamic result = new ExpandoObject();

            result.Name = nameof(SaleLifeCycleType);
            result.Value = LifeCycleLineStatuses.STATUSES[index];

            if (lifeCycleLine != null && lifeCycleLine.Any()) {
                if (lifeCycleLine.First()?.Value != null && lifeCycleLine.Any(i => i.Value.Equals(LifeCycleLineStatuses.STATUSES[index]))) {
                    dynamic fromList = lifeCycleLine.First(i => i.Value.Equals(LifeCycleLineStatuses.STATUSES[index]));

                    result.Updated = fromList.Updated;
                    result.IsActive = true;
                }
            } else {
                result.Updated = null;
                result.IsActive = false;
            }

            toReturnData[index] = result;
        }
    }
}
