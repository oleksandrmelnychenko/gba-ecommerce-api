using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using GBA.Common.Configuration;
using GBA.Common.Exceptions.CustomExceptions;
using GBA.Common.Helpers;
using GBA.Common.Models;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Domain.Entities;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Entities.Products;
using GBA.Domain.Entities.Sales;
using GBA.Domain.EntityHelpers.ProductAvailabilityModels;
using GBA.Domain.Entities.Sales.LifeCycleStatuses;
using GBA.Domain.Entities.Sales.PaymentStatuses;
using GBA.Domain.EntityHelpers;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Products.Contracts;
using GBA.Domain.Repositories.Sales.Contracts;
using GBA.Domain.Repositories.Users.Contracts;
using GBA.Services.Infrastructure;
using GBA.Services.Infrastructure.Checkout;
using GBA.Services.Services.Clients.Contracts;
using GBA.Services.Services.Offers.Contracts;
using Microsoft.Extensions.Http;

namespace GBA.Services.Services.Offers;

public sealed class OfferService : IOfferService {
    internal const string OfferCheckoutOperation = "ecommerce-offer-checkout-v1";

    private static readonly JsonSerializerOptions _jsonSerializerOptions = new() {
        PropertyNameCaseInsensitive = true
    };

    private readonly IClientRepositoriesFactory _clientRepositoriesFactory;

    private readonly IDbConnectionFactory _connectionFactory;

    private readonly IProductRepositoriesFactory _productRepositoriesFactory;

    private readonly ISaleRepositoriesFactory _saleRepositoriesFactory;

    private readonly IUserRepositoriesFactory _userRepositoriesFactory;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IClientResourceAccessService _clientResourceAccessService;
    private readonly ICheckoutExecutor _checkoutExecutor;

    public OfferService(
        IClientRepositoriesFactory clientRepositoriesFactory,
        ISaleRepositoriesFactory saleRepositoriesFactory,
        IProductRepositoriesFactory productRepositoriesFactory,
        IUserRepositoriesFactory userRepositoriesFactory,
        IDbConnectionFactory connectionFactory,
        IHttpClientFactory httpClientFactory,
        IClientResourceAccessService clientResourceAccessService,
        ICheckoutExecutor checkoutExecutor) {
        _clientRepositoriesFactory = clientRepositoriesFactory;

        _saleRepositoriesFactory = saleRepositoriesFactory;

        _productRepositoriesFactory = productRepositoriesFactory;

        _userRepositoriesFactory = userRepositoriesFactory;

        _connectionFactory = connectionFactory;
        _httpClientFactory = httpClientFactory;
        _clientResourceAccessService = clientResourceAccessService;
        _checkoutExecutor = checkoutExecutor;
    }

    public Task<ClientShoppingCart> GetOfferByNetId(Guid netId, Guid actorNetId) {
        using IDbConnection connection = _connectionFactory.NewSqlConnection();
        ClientShoppingCart offer = _clientRepositoriesFactory.NewClientShoppingCartRepository(connection).GetByNetId(netId);

        if (offer == null || !offer.IsOffer || offer.Deleted) throw new ShopRejectionException(ShopRejection.OfferNotFound);
        if (!_clientResourceAccessService.CanAccessClientOrAgreement(actorNetId, offer.ClientAgreement.NetUid))
            throw new UnauthorizedAccessException();

        if (offer.ValidUntil < DateTime.Now.Date) throw new ShopRejectionException(ShopRejection.OfferExpired);

        if (offer.IsOfferProcessed) throw new ShopRejectionException(ShopRejection.OfferProcessed);

        StampFirstView(connection, offer);

        PriceOfferLines(offer);

        return Task.FromResult(offer);
    }

    public Task<ClientShoppingCart> GetOfferForPublicLink(Guid netId) {
        // Manager-shared offer link: possession of the unguessable ClientShoppingCart.NetUID GUID
        // is the authorization (same trust model as the anonymous payment-upload links), so there
        // is no actor ownership check. Expiry/processed guards still apply — a dead link stays dead.
        using IDbConnection connection = _connectionFactory.NewSqlConnection();
        ClientShoppingCart offer = _clientRepositoriesFactory.NewClientShoppingCartRepository(connection).GetByNetId(netId);

        if (offer == null || !offer.IsOffer || offer.Deleted) throw new ShopRejectionException(ShopRejection.OfferNotFound);

        if (offer.ValidUntil < DateTime.Now.Date) throw new ShopRejectionException(ShopRejection.OfferExpired);

        if (offer.IsOfferProcessed) throw new ShopRejectionException(ShopRejection.OfferProcessed);

        StampFirstView(connection, offer);

        PriceOfferLines(offer);

        return Task.FromResult(offer);
    }

    // First successful read of a live offer = the client saw it; later reads keep the original stamp.
    private void StampFirstView(IDbConnection connection, ClientShoppingCart offer) {
        if (offer.ViewedAt.HasValue) return;

        _clientRepositoriesFactory.NewClientShoppingCartRepository(connection).SetViewedByNetId(offer.NetUid);
        offer.ViewedAt = DateTime.UtcNow;
    }

    public Task<List<ClientShoppingCart>> GetAllAvailableOffersByClientNetId(Guid netId) {
        using IDbConnection connection = _connectionFactory.NewSqlConnection();
        IClientShoppingCartRepository shoppingCartRepository = _clientRepositoriesFactory.NewClientShoppingCartRepository(connection);

        List<ClientShoppingCart> offers = shoppingCartRepository.GetAllAvailableOffersByClientNetId(netId);

        for (int i = 0; i < offers.Count; i++) {
            offers[i] = shoppingCartRepository.GetByNetId(offers[i].NetUid);

            PriceOfferLines(offers[i]);
        }

        return Task.FromResult(offers);
    }

    internal static void PriceOfferLines(ClientShoppingCart offer) {
        decimal totalAmount = 0m;
        decimal totalLocalAmount = 0m;

        foreach (OrderItem orderItem in offer.OrderItems) {
            decimal lineAmount = EcommerceLinePricing.UnroundedLine(orderItem.Product.CurrentPrice, orderItem.Qty);
            decimal lineLocalAmount = EcommerceLinePricing.UnroundedLine(orderItem.Product.CurrentLocalPrice, orderItem.Qty);

            orderItem.TotalAmount = EcommerceLinePricing.Amount(lineAmount);
            orderItem.TotalAmountLocal = EcommerceLinePricing.Amount(lineLocalAmount);
            orderItem.Product.CurrentLocalPrice = EcommerceLinePricing.Amount(orderItem.Product.CurrentLocalPrice);

            totalAmount += lineAmount;
            totalLocalAmount += lineLocalAmount;
        }

        offer.TotalAmount = EcommerceLinePricing.Amount(totalAmount);
        offer.TotalLocalAmount = EcommerceLinePricing.Amount(totalLocalAmount);
    }

    public Task<CheckoutResult> GenerateNewOrderAndSaleFromOffer(
        ClientShoppingCart clientShoppingCart,
        Guid clientNetId,
        bool addCurrentCartItems,
        CheckoutAttempt attempt) {
        if (clientShoppingCart == null || clientShoppingCart.NetUid == Guid.Empty)
            throw new ArgumentException("A valid offer selection is required.");

        CheckoutRequest request = new(OfferCheckoutOperation, attempt, clientNetId, clientNetId, addCurrentCartItems);

        return Task.FromResult(_checkoutExecutor.Execute(request, connection => {
            IClientShoppingCartRepository shoppingCartRepository = _clientRepositoriesFactory.NewClientShoppingCartRepository(connection);

            ClientShoppingCart offer = shoppingCartRepository.GetByNetId(clientShoppingCart.NetUid);

            if (offer == null)
                throw new ShopRejectionException(ShopRejection.OfferNotFound);
            if (!offer.IsOffer || offer.Deleted)
                throw new ShopRejectionException(ShopRejection.OfferNotFound);
            if (offer.IsOfferProcessed)
                throw new ShopRejectionException(ShopRejection.OfferProcessed);
            if (offer.ValidUntil < DateTime.Now.Date)
                throw new ShopRejectionException(ShopRejection.OfferExpired);
            if (!CheckoutTransaction.Suppressed(() =>
                    _clientResourceAccessService.CanAccessClientOrAgreement(clientNetId, offer.ClientAgreement.NetUid)))
                throw new UnauthorizedAccessException();

            List<(OrderItem Source, OrderItem Item)> selectedOrderItems = BuildCanonicalOfferItems(offer, clientShoppingCart);
            if (!shoppingCartRepository.TrySetProcessedByNetId(clientShoppingCart.NetUid))
                throw new ShopRejectionException(ShopRejection.OfferProcessed);

            ClientShoppingCart currentCart = addCurrentCartItems
                ? LockCurrentCart(connection, shoppingCartRepository, clientNetId, offer)
                : null;

            IReadOnlyList<StockReservationReconciliationRow> reconciliationBefore =
                CheckoutStockReconciliation.Snapshot(
                    _productRepositoriesFactory,
                    connection,
                    currentCart?.OrderItems.Select(item => item.Id) ?? Enumerable.Empty<long>());
            List<long> reservedOrderItemIds = new();

            Order order = new() {
                OrderSource = OrderSource.Offer,
                OrderStatus = OrderStatus.NewOrderCart,
                UserId = offer.CreatedById ?? _userRepositoriesFactory.NewUserRepository(connection).GetManagerOrGBAIdByClientNetId(clientNetId),
                ClientAgreement = offer.ClientAgreement,
                ClientShoppingCartId = offer.Id
            };

            if (order.ClientAgreement?.Agreement?.Organization == null)
                throw new ShopRejectionException(ShopRejection.AgreementRequired, ShopClientAgreements.RequiredMessage);

            order.ClientAgreementId = order.ClientAgreement.Id;

            order.Id = _saleRepositoriesFactory
                .NewOrderRepository(connection)
                .Add(order);

            IOrderItemRepository orderItemRepository = _saleRepositoriesFactory.NewOrderItemRepository(connection);
            IProductReservationRepository productReservationRepository = _productRepositoriesFactory.NewProductReservationRepository(connection);
            IProductAvailabilityRepository productAvailabilityRepository = _productRepositoriesFactory.NewProductAvailabilityRepository(connection);

            CheckoutLocks.LockProductStock(
                connection,
                selectedOrderItems.Select(selection => selection.Item.Product?.Id ?? selection.Item.ProductId));

            int orderedLines = 0;

            if (selectedOrderItems.Any()) {
                List<OrderItem> offeredOrderItems = new();

                foreach ((OrderItem fromOfferItem, OrderItem orderItem) in selectedOrderItems) {
                    orderItem.ClientShoppingCartId = null;
                    orderItem.OrderId = order.Id;
                    orderItem.ProductId = orderItem.Product.Id;
                    orderItem.UserId = order.UserId;

                    IEnumerable<ProductAvailability> productAvailabilities =
                        productAvailabilityRepository
                            .GetForEcommercePurchase(
                                orderItem.ProductId,
                                order.ClientAgreement.Agreement.Organization.Id
                            ).ToList();

                    if (productAvailabilities.Any()) {
                        double sellableQuantity = productAvailabilities.Sum(a => Math.Max(0d, a.Amount));
                        if (sellableQuantity <= 0d) continue;

                        orderItem.OrderedQty = orderItem.Qty;

                        if (sellableQuantity < orderItem.Qty) orderItem.Qty = sellableQuantity;

                        orderItem.FromOfferQty = fromOfferItem.Qty;

                        orderItem.IsFromOffer = true;

                        fromOfferItem.OfferProcessingStatus =
                            orderItem.Qty >= fromOfferItem.Qty ? OfferProcessingStatus.FullyProcessed : OfferProcessingStatus.PartiallyProcessed;

                        fromOfferItem.OrderedQty = orderItem.Qty;

                        offeredOrderItems.Add(fromOfferItem);

                        orderItem.Id = orderItemRepository.Add(orderItem);
                        reservedOrderItemIds.Add(orderItem.Id);
                        orderedLines++;

                        double toDecreaseQty = orderItem.Qty;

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

                        BackgroundSyncRunner.Run(async cancellationToken => {
                            string saleSyncCrmUrl;

                            if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                                EcommerceCrmConfig data = JsonSerializer.Deserialize<EcommerceCrmConfig>(
                                    File.ReadAllText(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath()),
                                    _jsonSerializerOptions);

                                saleSyncCrmUrl =
                                    $"{data?.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/products/sync/availability?netId={orderItem.Product.NetUid.ToString()}";
                            } else {
                                throw new InvalidOperationException("CRM endpoint is not configured.");
                            }

                            using HttpClient httpClient = _httpClientFactory.CreateClient(
                                EcommerceInternalHttpClientDefaults.ClientName);
                            await httpClient.PostAsync(saleSyncCrmUrl, null, cancellationToken);
                        }, "Offer product availability sync");
                    } else {
                        orderItem.OrderedQty = orderItem.Qty;
                        orderItem.IsFromOffer = true;

                        orderItem.Id = orderItemRepository.Add(orderItem);
                        orderedLines++;
                    }
                }

                orderItemRepository.SetOfferProcessingStatuses(offeredOrderItems);
            } else {
                offer.OfferProcessingStatus = OfferProcessingStatus.NotProcessed;
            }

            if (orderedLines == 0 && (currentCart == null || !currentCart.OrderItems.Any()))
                throw new CheckoutConflictException(CheckoutConflictException.OfferOutOfStockMessage);

            shoppingCartRepository.UpdateProcessingStatus(offer);

            if (currentCart != null && currentCart.OrderItems.Any())
                CheckoutLocks.ClaimCartItems(connection, currentCart, order.Id);

            Sale sale = new() {
                ClientAgreementId = order.ClientAgreementId,
                OrderId = order.Id,
                UserId = order.UserId,
                IsVatSale = offer.IsVatCart,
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
                reservedOrderItemIds.Concat(currentCart?.OrderItems.Select(item => item.Id) ?? Enumerable.Empty<long>()),
                "shop:" + OfferCheckoutOperation,
                attempt.IdempotencyKey,
                clientNetId);

            BackgroundSyncRunner.Run(async cancellationToken => {
                string saleSyncCrmUrl;

                if (File.Exists(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath())) {
                    EcommerceCrmConfig data = JsonSerializer.Deserialize<EcommerceCrmConfig>(
                        File.ReadAllText(NoltFolderManager.GetEcommerceCrmConfigJsonFilePath()),
                        _jsonSerializerOptions);

                    saleSyncCrmUrl = $"{data?.CrmServerUrl}/api/v1/{CultureInfo.CurrentCulture}/sales/sync/new?netId={createdSale.NetUid.ToString()}";
                } else {
                    throw new InvalidOperationException("CRM endpoint is not configured.");
                }

                using HttpClient httpClient = _httpClientFactory.CreateClient(
                    EcommerceInternalHttpClientDefaults.ClientName);
                await httpClient.PostAsync(saleSyncCrmUrl, null, cancellationToken);
            }, "Offer sale sync");

            return CheckoutSaleResponse.From(createdSale);
        }));
    }

    private ClientShoppingCart LockCurrentCart(
        IDbConnection connection,
        IClientShoppingCartRepository shoppingCartRepository,
        Guid clientNetId,
        ClientShoppingCart offer) {
        ClientAgreement cartAgreement;
        Workplace workplace;

        try {
            (cartAgreement, workplace) = ShopClientAgreements.ResolveWithWorkplace(
                clientNetId,
                _clientRepositoriesFactory.NewClientAgreementRepository(connection),
                _clientRepositoriesFactory.NewWorkplaceRepository(connection));
        } catch (ShopRejectionException) {
            return null;
        }

        bool isVatCart = cartAgreement.Agreement.WithVATAccounting;
        if (cartAgreement.Id != offer.ClientAgreementId || isVatCart != offer.IsVatCart) return null;

        return CheckoutLocks.LockShoppingCart(
            connection,
            shoppingCartRepository.GetByClientAgreementNetId(cartAgreement.NetUid, isVatCart, workplace?.Id),
            () => shoppingCartRepository.GetByClientAgreementNetId(cartAgreement.NetUid, isVatCart, workplace?.Id));
    }

    private static List<(OrderItem Source, OrderItem Item)> BuildCanonicalOfferItems(
        ClientShoppingCart offer,
        ClientShoppingCart requestedCart) {
        if (requestedCart?.OrderItems == null ||
            requestedCart.OrderItems.Count is < 1 or > 100)
            throw new ArgumentException("A valid offer selection is required.");

        Dictionary<Guid, OrderItem> offerItems = offer.OrderItems
            .Where(item => item.NetUid != Guid.Empty)
            .ToDictionary(item => item.NetUid);
        HashSet<Guid> selectedNetIds = new();
        List<(OrderItem Source, OrderItem Item)> selected = new(requestedCart.OrderItems.Count);

        foreach (OrderItem requested in requestedCart.OrderItems) {
            if (requested == null ||
                requested.NetUid == Guid.Empty ||
                !selectedNetIds.Add(requested.NetUid) ||
                !offerItems.TryGetValue(requested.NetUid, out OrderItem offered) ||
                double.IsNaN(requested.Qty) ||
                double.IsInfinity(requested.Qty) ||
                requested.Qty <= 0 ||
                requested.Qty > offered.Qty)
                throw new ArgumentException("A valid offer selection is required.");

            selected.Add((offered, new OrderItem {
                ProductId = offered.ProductId,
                Product = offered.Product,
                Qty = requested.Qty,
                OverLordQty = requested.Qty,
                Comment = offered.Comment,
                IsValidForCurrentSale = offered.IsValidForCurrentSale,
                PricePerItem = offered.PricePerItem,
                PricePerItemWithoutVat = offered.PricePerItemWithoutVat,
                ExchangeRateAmount = offered.ExchangeRateAmount,
                Vat = offered.Vat,
                AssignedSpecificationId = offered.AssignedSpecificationId,
                IsFromReSale = offered.IsFromReSale,
                MisplacedSaleId = offered.MisplacedSaleId,
                IsFromShiftedItem = offered.IsFromShiftedItem
            }));
        }

        return selected;
    }

    public Task<Order> DynamicallyCalculateTotalPrices(Order order) {
        decimal totalAmount = 0m;
        decimal totalAmountLocal = 0m;

        foreach (OrderItem orderItem in order.OrderItems) {
            decimal lineAmount = EcommerceLinePricing.UnroundedLine(orderItem.Product.CurrentPrice, orderItem.ChangedQty);
            decimal lineAmountLocal = EcommerceLinePricing.UnroundedLine(orderItem.Product.CurrentLocalPrice, orderItem.ChangedQty);

            orderItem.TotalAmount = EcommerceLinePricing.Amount(lineAmount);
            orderItem.TotalAmountLocal = EcommerceLinePricing.Amount(lineAmountLocal);
            orderItem.Product.CurrentLocalPrice = EcommerceLinePricing.Amount(orderItem.Product.CurrentLocalPrice);

            totalAmount += lineAmount;
            totalAmountLocal += lineAmountLocal;
        }

        order.TotalAmount = EcommerceLinePricing.Amount(totalAmount);
        order.TotalAmountLocal = EcommerceLinePricing.Amount(totalAmountLocal);

        return Task.FromResult(order);
    }
}
