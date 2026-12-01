using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Dapper;
using GBA.Common.ResourceNames;
using GBA.Common.Search;
using GBA.Domain.Entities;
using GBA.Domain.Entities.Agreements;
using GBA.Domain.Entities.Clients;
using GBA.Domain.Entities.Delivery;
using GBA.Domain.Entities.Products;
using GBA.Domain.Entities.Sales;
using GBA.Domain.Entities.Transporters;
using GBA.Domain.Repositories.Agreements;
using GBA.Domain.Repositories.Clients;
using GBA.Domain.Repositories.Clients.Contracts;
using GBA.Domain.Repositories.Clients.RetailClients;
using GBA.Domain.Repositories.Currencies;
using GBA.Domain.Repositories.Delivery;
using GBA.Domain.Repositories.ExchangeRates;
using GBA.Domain.Repositories.Pricings;
using GBA.Domain.Repositories.Products;
using GBA.Domain.Repositories.Sales;
using GBA.Domain.Repositories.Sales.Contracts;
using GBA.Domain.Repositories.Storages;
using GBA.Domain.Repositories.Transporters;
using GBA.Domain.Repositories.Users;
using GBA.Domain.Repositories.Users.Contracts;
using GBA.Services.Infrastructure.Checkout;
using GBA.Services.Services.Clients;
using GBA.Services.Services.Messengers;
using GBA.Services.Services.Offers;
using GBA.Services.Services.Orders;
using Microsoft.Data.SqlClient;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

[Collection(CheckoutSqlCollection.Name)]
public sealed class CheckoutSqlServiceTests(CheckoutSqlFixture fixture) {
    private static readonly object ScenarioGate = new();
    private static CheckoutScenario? _scenario;
    private static TwoCartScenario? _twoCartScenario;
    private static bool _twoCartScenarioSearched;
    private static RetailScenario? _retailScenario;

    private readonly RecordingCrmHandler _crm = new();

    [Fact]
    public async Task Invoice_checkout_moves_the_cart_into_one_order_once_and_replays_the_same_sale() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem item = await AddFreshCartItem(scenario, 0);
        CartItemState before = ReadItem(item.NetUid);
        CheckoutAttempt attempt = NewAttempt();
        Watermark watermark = CurrentWatermark();
        (Guid recipientNetUid, Guid addressNetUid) = CreateDeliveryRecipient(scenario);

        CheckoutResult first = await NewOrderService().GenerateNewSaleWithInvoice(
            InvoiceFor(item, recipientNetUid, addressNetUid), scenario.ClientNetUid, false, scenario.WithVat, attempt);

        Assert.False(first.IsReplay);
        Assert.Equal((recipientNetUid, addressNetUid), SaleDelivery(first.Sale.Id));
        CartItemState moved = ReadItem(item.NetUid);
        Assert.Null(moved.ClientShoppingCartId);
        Assert.False(moved.Deleted);
        Assert.Equal(SaleOrderId(first.Sale.Id), moved.OrderId);
        Assert.Equal(before.ReservedQty, moved.ReservedQty);
        Assert.Equal(1, OrdersCreatedSince(scenario, watermark));
        Assert.True(ReceiptCompleted(attempt.IdempotencyKey));
        Assert.True(await _crm.WaitForAsync("sales/sync/new", 1, TimeSpan.FromSeconds(5)));
        Assert.True(await _crm.WaitForAsync("sales/update/ecommerce", 1, TimeSpan.FromSeconds(5)));

        CheckoutResult replay = await NewOrderService().GenerateNewSaleWithInvoice(
            InvoiceFor(item, recipientNetUid, addressNetUid), scenario.ClientNetUid, false, scenario.WithVat, attempt);

        Assert.True(replay.IsReplay);
        Assert.Equal(first.Sale.Id, replay.Sale.Id);
        Assert.Equal(first.Sale.NetUid, replay.Sale.NetUid);
        Assert.Equal(first.Sale.SaleNumber?.Value, replay.Sale.SaleNumber?.Value);
        Assert.Equal(1, OrdersCreatedSince(scenario, watermark));
        await Task.Delay(500);
        Assert.Equal(1, _crm.Count("sales/sync/new"));

        using SqlConnection connection = fixture.Open();
        Assert.False(new OrderItemRepository(connection).RemoveFromShoppingCart(item.NetUid, before.ClientShoppingCartId!.Value));
        Assert.False(ReadItem(item.NetUid).Deleted);
    }

    [Fact]
    public async Task A_failure_after_the_sale_insert_leaves_the_cart_and_stock_untouched() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem item = await AddFreshCartItem(scenario, 1);
        CartItemState before = ReadItem(item.NetUid);
        CheckoutAttempt attempt = NewAttempt();
        Watermark watermark = CurrentWatermark();
        double availableBefore = AvailableStock(item.ProductId, scenario.OrganizationId);

        fixture.RemoveCrmConfiguration();
        try {
            InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                NewOrderService().GenerateNewSaleWithInvoice(
                    InvoiceFor(item), scenario.ClientNetUid, false, scenario.WithVat, attempt));
            Assert.Equal("CRM endpoint is not configured.", failure.Message);
        } finally {
            fixture.WriteCrmConfiguration();
        }

        CartItemState after = ReadItem(item.NetUid);
        Assert.Equal(before.ClientShoppingCartId, after.ClientShoppingCartId);
        Assert.Null(after.OrderId);
        Assert.False(after.Deleted);
        Assert.Equal(before.ReservedQty, after.ReservedQty);
        Assert.Equal(availableBefore, AvailableStock(item.ProductId, scenario.OrganizationId));
        Assert.Equal(0, OrdersCreatedSince(scenario, watermark));
        Assert.Equal(0, SalesCreatedSince(scenario, watermark));
        Assert.False(ReceiptExists(attempt.IdempotencyKey));
        await Task.Delay(500);
        Assert.Empty(_crm.Paths);

        CheckoutResult retried = await NewOrderService().GenerateNewSaleWithInvoice(
            InvoiceFor(item), scenario.ClientNetUid, false, scenario.WithVat, attempt);

        Assert.False(retried.IsReplay);
        Assert.Equal(SaleOrderId(retried.Sale.Id), ReadItem(item.NetUid).OrderId);
    }

    [Fact]
    public async Task Simultaneous_invoice_submissions_with_one_key_create_one_order() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem item = await AddFreshCartItem(scenario, 2);
        CheckoutAttempt attempt = NewAttempt();
        Watermark watermark = CurrentWatermark();

        CheckoutResult[] results = await SettleSameKeyRace(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            NewOrderService().GenerateNewSaleWithInvoice(
                InvoiceFor(item), scenario.ClientNetUid, false, scenario.WithVat, attempt))));
        CheckoutResult replay = await NewOrderService().GenerateNewSaleWithInvoice(
            InvoiceFor(item), scenario.ClientNetUid, false, scenario.WithVat, attempt);

        Assert.Single(results, result => !result.IsReplay);
        Assert.True(replay.IsReplay);
        Assert.All(results, result => Assert.Equal(replay.Sale.NetUid, result.Sale.NetUid));
        Assert.Equal(1, OrdersCreatedSince(scenario, watermark));
        Assert.Equal(SaleOrderId(replay.Sale.Id), ReadItem(item.NetUid).OrderId);
        Assert.True(await _crm.WaitForAsync("sales/sync/new", 1, TimeSpan.FromSeconds(5)));
        await Task.Delay(500);
        Assert.Equal(1, _crm.Count("sales/sync/new"));
    }

    [Fact]
    public async Task Two_tabs_checking_out_the_same_cart_with_different_keys_order_the_items_once() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem item = await AddFreshCartItem(scenario, 0);
        Watermark watermark = CurrentWatermark();

        Task<CheckoutResult>[] attempts = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            NewOrderService().GenerateNewSaleWithInvoice(
                InvoiceFor(item), scenario.ClientNetUid, false, scenario.WithVat, NewAttempt()))).ToArray();

        await Task.WhenAll(attempts.Select(task => task.ContinueWith(_ => { })));

        Assert.Equal(1, attempts.Count(task => task.IsCompletedSuccessfully));
        Exception rejected = attempts.Single(task => task.IsFaulted).Exception!.InnerException!;
        Assert.True(rejected is CheckoutConflictException or ArgumentException, rejected.ToString());
        Assert.Equal(1, OrdersCreatedSince(scenario, watermark));
        Assert.Equal(1, SalesCreatedSince(scenario, watermark));
        Assert.NotNull(ReadItem(item.NetUid).OrderId);
    }

    [Fact]
    public async Task Offer_acceptance_is_atomic_and_idempotent() {
        if (!Ready(out CheckoutScenario scenario)) return;

        long productId = OfferScopeProduct(scenario, 0);
        (Guid offerNetUid, Guid offerItemNetUid) = CreateOffer(scenario, productId, 2);
        double availableBefore = OfferScopeStock(productId, scenario);
        CheckoutAttempt attempt = NewAttempt();
        Watermark watermark = CurrentWatermark();

        CheckoutResult[] results = await SettleSameKeyRace(Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            NewOfferService().GenerateNewOrderAndSaleFromOffer(
                OfferSelection(offerNetUid, offerItemNetUid, 2), scenario.ClientNetUid, false, attempt))));
        CheckoutResult replay = await NewOfferService().GenerateNewOrderAndSaleFromOffer(
            OfferSelection(offerNetUid, offerItemNetUid, 2), scenario.ClientNetUid, false, attempt);

        Assert.Single(results, result => !result.IsReplay);
        Assert.True(replay.IsReplay);
        Assert.All(results, result => Assert.Equal(replay.Sale.NetUid, result.Sale.NetUid));
        Assert.Equal(1, OrdersCreatedSince(scenario, watermark));
        Assert.True(OfferProcessed(offerNetUid));
        double reserved = ReservedForOrder(SaleOrderId(replay.Sale.Id));
        Assert.Equal(2, reserved);
        Assert.Equal(availableBefore - 2, OfferScopeStock(productId, scenario));
        Assert.True(await _crm.WaitForAsync("sales/sync/new", 1, TimeSpan.FromSeconds(5)));
        await Task.Delay(500);
        Assert.Equal(1, _crm.Count("sales/sync/new"));
    }

    [Fact]
    public async Task Offer_acceptance_failing_after_the_stock_writes_leaves_the_offer_cart_and_stock_untouched() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem cartItem = await AddFreshCartItem(scenario, 2);
        CartItemState cartBefore = ReadItem(cartItem.NetUid);
        long productId = OfferScopeProduct(scenario, 1);
        (Guid offerNetUid, Guid offerItemNetUid) = CreateOffer(scenario, productId, 1);
        double availableBefore = OfferScopeStock(productId, scenario);
        CheckoutAttempt attempt = NewAttempt();
        Watermark watermark = CurrentWatermark();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NewOfferService(FailingSaleInsertFactory()).GenerateNewOrderAndSaleFromOffer(
                OfferSelection(offerNetUid, offerItemNetUid, 1), scenario.ClientNetUid, true, attempt));

        Assert.False(OfferProcessed(offerNetUid));
        Assert.Equal(availableBefore, OfferScopeStock(productId, scenario));
        Assert.Equal(0, OrdersCreatedSince(scenario, watermark));
        Assert.Equal(0, SalesCreatedSince(scenario, watermark));
        Assert.False(ReceiptExists(attempt.IdempotencyKey));
        CartItemState cartAfter = ReadItem(cartItem.NetUid);
        Assert.Equal(cartBefore.ClientShoppingCartId, cartAfter.ClientShoppingCartId);
        Assert.Null(cartAfter.OrderId);
        await Task.Delay(500);
        Assert.Empty(_crm.Paths);

        CheckoutResult retried = await NewOfferService().GenerateNewOrderAndSaleFromOffer(
            OfferSelection(offerNetUid, offerItemNetUid, 1), scenario.ClientNetUid, true, attempt);

        Assert.False(retried.IsReplay);
        Assert.True(OfferProcessed(offerNetUid));
        Assert.Equal(availableBefore - 1, OfferScopeStock(productId, scenario));
        Assert.Equal(SaleOrderId(retried.Sale.Id), ReadItem(cartItem.NetUid).OrderId);
    }

    [Fact]
    public async Task Offer_acceptance_moves_the_current_cart_items_into_the_same_order() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem cartItem = await AddFreshCartItem(scenario, 0);
        (Guid offerNetUid, Guid offerItemNetUid) = CreateOffer(scenario, OfferScopeProduct(scenario, 2), 1);

        CheckoutResult result = await NewOfferService().GenerateNewOrderAndSaleFromOffer(
            OfferSelection(offerNetUid, offerItemNetUid, 1), scenario.ClientNetUid, true, NewAttempt());

        CartItemState moved = ReadItem(cartItem.NetUid);
        Assert.Equal(SaleOrderId(result.Sale.Id), moved.OrderId);
        Assert.Null(moved.ClientShoppingCartId);
    }

    [Fact]
    public async Task Different_carts_of_one_client_check_out_at_the_same_time_without_waiting_for_each_other() {
        if (!Ready(out CheckoutScenario scenario)) return;

        await PrepareCart(scenario, scenario.ProductNetUids[0]);
        (_, Guid workplaceNetUid) = CreateWorkplace(scenario, scenario.ClientAgreementId);
        await NewCartService().Add(NewCartLine(scenario.ProductNetUids[1]), workplaceNetUid, scenario.WithVat);

        using Barrier bothInsideTheirTransactions = new(2);
        Mock<IUserRepositoriesFactory> users = new();
        users
            .Setup(factory => factory.NewUserRepository(It.IsAny<IDbConnection>()))
            .Returns<IDbConnection>(connection => {
                if (!bothInsideTheirTransactions.SignalAndWait(TimeSpan.FromSeconds(20)))
                    throw new TimeoutException("The two cart checkouts blocked each other.");
                return new UserRepository(connection);
            });

        CheckoutResult[] results = await Task.WhenAll(
            Task.Run(() => NewOrderService(users.Object).GenerateNewOrderAndSaleFromClientShoppingCart(
                scenario.ClientNetUid, scenario.WithVat, NewAttempt())),
            Task.Run(() => NewOrderService(users.Object).GenerateNewOrderAndSaleFromClientShoppingCart(
                workplaceNetUid, scenario.WithVat, NewAttempt())));

        Assert.All(results, result => Assert.False(result.IsReplay));
        Assert.NotEqual(results[0].Sale.OrderId, results[1].Sale.OrderId);
    }


    [Fact]
    public async Task Offer_acceptance_continues_the_month_coded_sequence_whatever_other_numbers_the_organization_has() {
        if (!Ready(out CheckoutScenario scenario)) return;

        string prefix = MonthPrefix(scenario);
        long current = HighestGeneratedSequence(scenario, prefix);
        string code = OrganizationCode(scenario);
        AddSaleNumber(scenario, prefix + (current + 1000).ToString("D8", CultureInfo.InvariantCulture));
        AddSaleNumber(scenario, code + "0000000099");
        AddSaleNumber(scenario, "1C");
        (Guid offerNetUid, Guid offerItemNetUid) = CreateOffer(scenario, OfferScopeProduct(scenario, 0), 1);

        CheckoutResult result = await NewOfferService().GenerateNewOrderAndSaleFromOffer(
            OfferSelection(offerNetUid, offerItemNetUid, 1), scenario.ClientNetUid, false, NewAttempt());

        Assert.Equal(
            prefix + (current + 1001).ToString("D8", CultureInfo.InvariantCulture),
            SaleNumberValue(result.Sale.Id));
    }

    [Fact]
    public async Task A_gba_server_number_allocation_in_flight_makes_the_shop_wait_and_take_the_next_number() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem item = await AddFreshCartItem(scenario, 0);
        string prefix = MonthPrefix(scenario);
        using ManualResetEventSlim held = new();
        using ManualResetEventSlim release = new();

        Task<string> gbaServer = Task.Run(() => AllocateLikeGbaServer(scenario, prefix, held, release));
        Assert.True(held.Wait(TimeSpan.FromSeconds(30)));

        Task<CheckoutResult> shop = Task.Run(() => NewOrderService().GenerateNewSaleWithInvoice(
            InvoiceFor(item), scenario.ClientNetUid, false, scenario.WithVat, NewAttempt()));
        await Task.Delay(TimeSpan.FromSeconds(2));
        bool shopWaited = !shop.IsCompleted;
        release.Set();

        string gbaServerNumber = await gbaServer;
        CheckoutResult shopResult = await shop;

        Assert.True(shopWaited);
        Assert.Equal(
            GeneratedSaleNumberPolicy.GetNextValue(prefix, gbaServerNumber, CheckoutSaleNumbers.SequenceWidth),
            SaleNumberValue(shopResult.Sale.Id));
    }

    [Fact]
    public async Task A_shop_number_allocation_in_flight_makes_gba_server_wait_and_take_the_next_number() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem item = await AddFreshCartItem(scenario, 1);
        string prefix = MonthPrefix(scenario);
        using ManualResetEventSlim shopHoldsNumber = new();
        using ManualResetEventSlim releaseShop = new();
        ISaleRepositoriesFactory pausingSales = SaleFactory(connection => {
            shopHoldsNumber.Set();
            releaseShop.Wait(TimeSpan.FromSeconds(30));
            return new SaleRepository(connection);
        });

        Task<CheckoutResult> shop = Task.Run(() => NewOrderService(sales: pausingSales).GenerateNewSaleWithInvoice(
            InvoiceFor(item), scenario.ClientNetUid, false, scenario.WithVat, NewAttempt()));
        Assert.True(shopHoldsNumber.Wait(TimeSpan.FromSeconds(60)));

        Task<string> gbaServer = Task.Run(() => AllocateLikeGbaServer(scenario, prefix, null, null));
        await Task.Delay(TimeSpan.FromSeconds(2));
        bool gbaServerWaited = !gbaServer.IsCompleted;
        releaseShop.Set();

        CheckoutResult shopResult = await shop;
        string gbaServerNumber = await gbaServer;

        Assert.True(gbaServerWaited);
        Assert.Equal(
            GeneratedSaleNumberPolicy.GetNextValue(prefix, SaleNumberValue(shopResult.Sale.Id), CheckoutSaleNumbers.SequenceWidth),
            gbaServerNumber);
    }

    [Fact]
    public async Task Quick_checkout_creates_one_sale_and_replays_its_payment_link() {
        if (!Ready(out _)) return;

        RetailScenario retail = Retail();
        Guid retailClientNetUid = CreateRetailClient();
        double stockBefore = RetailStock(retail);
        CheckoutAttempt attempt = NewAttempt();

        RetailCheckoutResult[] results = await SettleSameKeyRace(Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            NewOrderService().GenerateNewRetailSale(QuickSale(retail), retailClientNetUid, false, attempt))));
        RetailCheckoutResult replay = await NewOrderService().GenerateNewRetailSale(
            QuickSale(retail), retailClientNetUid, false, attempt);

        Assert.Single(results, result => !result.IsReplay);
        Assert.True(replay.IsReplay);
        Assert.All(results, result => Assert.Equal(replay.PaymentInfo, result.PaymentInfo));
        Assert.StartsWith($"/uk/upload/payment/{retailClientNetUid}/", replay.PaymentInfo);
        Assert.Equal(1, RetailSales(retailClientNetUid));
        Assert.Equal(1, RetailPaymentImages(retailClientNetUid));
        Assert.Equal(stockBefore - 2, RetailStock(retail));
        Assert.True(await _crm.WaitForAsync("sales/sync/new", 1, TimeSpan.FromSeconds(5)));
        await Task.Delay(500);
        Assert.Equal(1, _crm.Count("sales/sync/new"));
    }

    [Fact]
    public async Task A_quick_checkout_failing_after_its_writes_leaves_no_sale_and_no_stock_change() {
        if (!Ready(out _)) return;

        RetailScenario retail = Retail();
        Guid retailClientNetUid = CreateRetailClient();
        double stockBefore = RetailStock(retail);
        CheckoutAttempt attempt = NewAttempt();

        fixture.RemoveCrmConfiguration();
        try {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                NewOrderService().GenerateNewRetailSale(QuickSale(retail), retailClientNetUid, false, attempt));
        } finally {
            fixture.WriteCrmConfiguration();
        }

        Assert.Equal(0, RetailSales(retailClientNetUid));
        Assert.Equal(0, RetailPaymentImages(retailClientNetUid));
        Assert.Equal(stockBefore, RetailStock(retail));
        Assert.False(ReceiptExists(attempt.IdempotencyKey));
        await Task.Delay(500);
        Assert.Empty(_crm.Paths);

        RetailCheckoutResult retried = await NewOrderService().GenerateNewRetailSale(
            QuickSale(retail), retailClientNetUid, false, attempt);

        Assert.False(retried.IsReplay);
        Assert.Equal(1, RetailSales(retailClientNetUid));
        Assert.Equal(stockBefore - 2, RetailStock(retail));
    }

    [Fact]
    public async Task A_quick_order_line_that_is_out_of_stock_cannot_name_another_order_or_cart() {
        if (!Ready(out CheckoutScenario scenario)) return;

        RetailScenario retail = Retail();
        Guid retailClientNetUid = CreateRetailClient();
        OrderItem victimCartItem = await AddFreshCartItem(scenario, 0);
        long victimCartId = ReadItem(victimCartItem.NetUid).ClientShoppingCartId!.Value;
        long victimOrderId = LatestOrderId();
        long lineWatermark = LatestOrderItemId();
        double stockBefore = RetailStock(retail);

        SetRetailStock(retail, 0);
        try {
            Sale sale = QuickSale(retail);
            OrderItem posted = sale.Order.OrderItems.Single();
            posted.OrderId = victimOrderId;
            posted.ClientShoppingCartId = victimCartId;
            posted.UserId = AnyUserId();
            posted.Comment = "posted by the caller";

            await NewOrderService().GenerateNewRetailSale(sale, retailClientNetUid, false, NewAttempt());

            StoredLine line = Assert.Single(LinesCreatedSince(lineWatermark, retail.ProductId));
            Assert.Null(line.OrderId);
            Assert.Null(line.ClientShoppingCartId);
            Assert.Null(line.UserId);
            Assert.Null(line.Comment);
            Assert.NotNull(line.MisplacedSaleId);
        } finally {
            SetRetailStock(retail, stockBefore);
            DetachLinesCreatedSince(lineWatermark, retail.ProductId);
        }
    }

    [Fact]
    public async Task A_quick_order_line_in_stock_stores_only_the_product_and_quantity_the_caller_chose() {
        if (!Ready(out _)) return;

        RetailScenario retail = Retail();
        Guid retailClientNetUid = CreateRetailClient();
        long lineWatermark = LatestOrderItemId();
        Sale sale = QuickSale(retail);
        OrderItem posted = sale.Order.OrderItems.Single();
        posted.OrderId = LatestOrderId();
        posted.UserId = AnyUserId();
        posted.Comment = "posted by the caller";
        posted.IsFromShiftedItem = true;

        await NewOrderService().GenerateNewRetailSale(sale, retailClientNetUid, false, NewAttempt());

        StoredLine line = Assert.Single(LinesCreatedSince(lineWatermark, retail.ProductId));
        Assert.Equal(SaleOrderId(RetailSaleId(retailClientNetUid)), line.OrderId);
        Assert.Null(line.ClientShoppingCartId);
        Assert.Null(line.UserId);
        Assert.Null(line.Comment);
        Assert.False(line.IsFromShiftedItem);
        Assert.Null(line.MisplacedSaleId);
        Assert.Equal(2d, line.Qty);
    }

    [Fact]
    public async Task An_invoice_checkout_line_stays_the_cart_row_whatever_the_caller_posts_on_it() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem item = await AddFreshCartItem(scenario, 0);
        StoredLine before = ReadLine(item.NetUid);
        Sale invoice = InvoiceFor(item);
        OrderItem posted = invoice.Order.OrderItems.Single();
        posted.Id = before.Id;
        posted.OrderId = LatestOrderId();
        posted.UserId = AnyUserId();
        posted.Comment = "posted by the caller";
        posted.PricePerItem = 0.01m;
        posted.IsFromShiftedItem = true;
        posted.Qty = 50;

        CheckoutResult result = await NewOrderService().GenerateNewSaleWithInvoice(
            invoice, scenario.ClientNetUid, false, scenario.WithVat, NewAttempt());

        StoredLine after = ReadLine(item.NetUid);
        Assert.Equal(SaleOrderId(result.Sale.Id), after.OrderId);
        Assert.Null(after.ClientShoppingCartId);
        Assert.Null(after.UserId);
        Assert.Null(after.Comment);
        Assert.False(after.IsFromShiftedItem);
        Assert.Equal(before.PricePerItem, after.PricePerItem);
        Assert.Equal(before.Qty, after.Qty);
    }

    [Fact]
    public async Task An_offer_order_line_is_copied_from_the_offer_whatever_the_caller_posts_on_it() {
        if (!Ready(out CheckoutScenario scenario)) return;

        long productId = OfferScopeProduct(scenario, 0);
        (Guid offerNetUid, Guid offerItemNetUid) = CreateOffer(scenario, productId, 2);
        long lineWatermark = LatestOrderItemId();
        ClientShoppingCart selection = OfferSelection(offerNetUid, offerItemNetUid, 2);
        OrderItem posted = selection.OrderItems.Single();
        posted.OrderId = LatestOrderId();
        posted.ProductId = OfferScopeProduct(scenario, 1);
        posted.Comment = "posted by the caller";
        posted.PricePerItem = 0.01m;
        posted.IsFromShiftedItem = true;

        CheckoutResult result = await NewOfferService().GenerateNewOrderAndSaleFromOffer(
            selection, scenario.ClientNetUid, false, NewAttempt());

        StoredLine line = Assert.Single(LinesCreatedSince(lineWatermark, productId));
        long orderId = SaleOrderId(result.Sale.Id);
        Assert.Equal(orderId, line.OrderId);
        Assert.Null(line.ClientShoppingCartId);
        Assert.Equal(OrderUserId(orderId), line.UserId);
        Assert.Null(line.Comment);
        Assert.False(line.IsFromShiftedItem);
        Assert.Equal(1.25m, line.PricePerItem);
        Assert.Empty(LinesCreatedSince(lineWatermark, OfferScopeProduct(scenario, 1)));
    }

    [Fact]
    public async Task A_quick_order_sale_takes_only_the_comment_and_the_delivery_choice_from_the_caller() {
        if (!Ready(out CheckoutScenario scenario)) return;

        RetailScenario retail = Retail();
        Guid retailClientNetUid = CreateRetailClient();
        (Guid foreignRecipientNetUid, Guid foreignAddressNetUid) = CreateDeliveryRecipient(scenario);
        (long foreignRecipientId, long foreignAddressId) = DeliveryIds(foreignRecipientNetUid, foreignAddressNetUid);
        ForeignLinks links = CreateForeignLinks(scenario);
        Sale sale = QuickSale(retail);
        sale.UserId = AnyUserId();
        sale.IsAcceptedToPacking = true;
        sale.IsMerged = true;
        sale.ParentNetId = Guid.NewGuid();
        sale.IsCashOnDelivery = true;
        sale.CashOnDeliveryAmount = 999m;
        sale.ShippingAmount = 77m;
        sale.HasDocuments = true;
        sale.IsPrintedPaymentInvoice = true;
        sale.RetailClientId = links.RetailClientId;
        sale.MisplacedSaleId = links.MisplacedSaleId;
        sale.SaleInvoiceDocumentId = links.InvoiceDocumentId;
        sale.CustomersOwnTtnId = links.OwnTtnId;
        sale.WorkplaceId = links.WorkplaceId;
        sale.DeliveryRecipientId = foreignRecipientId;
        sale.DeliveryRecipientAddressId = foreignAddressId;
        sale.DeliveryRecipient.Id = foreignRecipientId;
        sale.DeliveryRecipient.NetUid = foreignRecipientNetUid;
        sale.DeliveryRecipient.ClientId = scenario.ClientId;
        sale.DeliveryRecipientAddress.Id = foreignAddressId;
        sale.DeliveryRecipientAddress.NetUid = foreignAddressNetUid;
        sale.DeliveryRecipientAddress.DeliveryRecipientId = foreignRecipientId;

        await NewOrderService().GenerateNewRetailSale(sale, retailClientNetUid, true, NewAttempt());

        StoredSale stored = ReadSale(RetailSaleId(retailClientNetUid));
        Assert.Null(stored.UserId);
        Assert.False(stored.IsAcceptedToPacking);
        Assert.False(stored.IsMerged);
        Assert.Null(stored.ParentNetId);
        Assert.False(stored.IsCashOnDelivery);
        Assert.Equal(0m, stored.CashOnDeliveryAmount);
        Assert.Equal(0m, stored.ShippingAmount);
        Assert.False(stored.HasDocuments);
        Assert.False(stored.IsPrintedPaymentInvoice);
        Assert.Null(stored.MisplacedSaleId);
        Assert.Null(stored.SaleInvoiceDocumentId);
        Assert.Null(stored.CustomersOwnTtnId);
        Assert.Null(stored.WorkplaceId);
        Assert.Null(stored.DeliveryRecipientId);
        Assert.Null(stored.DeliveryRecipientAddressId);
        Assert.Null(stored.TransporterId);
        Assert.Equal("quick checkout atomicity test", stored.Comment);
        Assert.True(stored.IsFullPayment);
        Assert.NotEqual(links.RetailClientId, stored.RetailClientId);

        Assert.True(await _crm.WaitForAsync("sales/update/ecommerce", 1, TimeSpan.FromSeconds(5)));
        using JsonDocument payload = JsonDocument.Parse(_crm.Body("sales/update/ecommerce"));
        JsonElement recipient = payload.RootElement.GetProperty("DeliveryRecipient");
        Assert.Equal(0, recipient.GetProperty("Id").GetInt64());
        Assert.Equal(Guid.Empty, recipient.GetProperty("NetUid").GetGuid());
        Assert.Equal(0, recipient.GetProperty("ClientId").GetInt64());
        Assert.Equal("Retail Buyer", recipient.GetProperty("FullName").GetString());
        Assert.Equal("+380000000001", recipient.GetProperty("MobilePhone").GetString());
        JsonElement address = payload.RootElement.GetProperty("DeliveryRecipientAddress");
        Assert.Equal(0, address.GetProperty("Id").GetInt64());
        Assert.Equal(Guid.Empty, address.GetProperty("NetUid").GetGuid());
        Assert.Equal(0, address.GetProperty("DeliveryRecipientId").GetInt64());
        Assert.Equal("Test street 2", address.GetProperty("Value").GetString());
        Assert.Equal("Kyiv", address.GetProperty("City").GetString());
    }

    [Fact]
    public async Task A_quick_order_stores_the_transporter_the_shop_offers_and_rejects_any_other() {
        if (!Ready(out _)) return;

        RetailScenario retail = Retail();
        (long transporterId, Guid transporterNetUid, string transporterName) = SelectableTransporter();
        Guid retailClientNetUid = CreateRetailClient();
        Sale chosen = QuickSale(retail);
        chosen.Transporter = new Transporter { NetUid = transporterNetUid, Name = "posted by the caller" };

        await NewOrderService().GenerateNewRetailSale(chosen, retailClientNetUid, false, NewAttempt());

        Assert.Equal(transporterId, ReadSale(RetailSaleId(retailClientNetUid)).TransporterId);
        Assert.True(await _crm.WaitForAsync("sales/update/ecommerce", 1, TimeSpan.FromSeconds(5)));
        using (JsonDocument payload = JsonDocument.Parse(_crm.Body("sales/update/ecommerce"))) {
            JsonElement transporter = payload.RootElement.GetProperty("Transporter");
            Assert.Equal(transporterId, transporter.GetProperty("Id").GetInt64());
            Assert.Equal(transporterName, transporter.GetProperty("Name").GetString());
        }

        Guid rejectedRetailClientNetUid = CreateRetailClient();
        double stockBefore = RetailStock(retail);
        Sale removed = QuickSale(retail);
        removed.TransporterId = DeletedTransporterId();
        Sale unknown = QuickSale(retail);
        unknown.Transporter = new Transporter { NetUid = Guid.NewGuid() };
        Sale mismatched = QuickSale(retail);
        mismatched.Transporter = new Transporter { Id = transporterId, NetUid = Guid.NewGuid() };

        foreach (Sale rejected in new[] { removed, unknown, mismatched })
            await Assert.ThrowsAsync<ArgumentException>(() =>
                NewOrderService().GenerateNewRetailSale(rejected, rejectedRetailClientNetUid, false, NewAttempt()));

        Assert.Equal(0, RetailSales(rejectedRetailClientNetUid));
        Assert.Equal(stockBefore, RetailStock(retail));
    }

    [Fact]
    public async Task An_invoice_checkout_sale_takes_only_what_the_shopper_may_choose() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem item = await AddFreshCartItem(scenario, 0);
        (Guid recipientNetUid, Guid addressNetUid) = CreateDeliveryRecipient(scenario);
        (long recipientId, long addressId) = DeliveryIds(recipientNetUid, addressNetUid);
        (long transporterId, Guid transporterNetUid, string transporterName) = SelectableTransporter();
        ForeignLinks links = CreateForeignLinks(scenario);
        Sale invoice = InvoiceFor(item, recipientNetUid, addressNetUid);
        invoice.UserId = AnyUserId();
        invoice.IsAcceptedToPacking = true;
        invoice.IsMerged = true;
        invoice.ParentNetId = Guid.NewGuid();
        invoice.ShippingAmount = 77m;
        invoice.IsPrintedPaymentInvoice = true;
        invoice.IsFullPayment = true;
        invoice.RetailClientId = links.RetailClientId;
        invoice.MisplacedSaleId = links.MisplacedSaleId;
        invoice.SaleInvoiceDocumentId = links.InvoiceDocumentId;
        invoice.CustomersOwnTtnId = links.OwnTtnId;
        invoice.WorkplaceId = links.WorkplaceId;
        invoice.IsCashOnDelivery = true;
        invoice.CashOnDeliveryAmount = 150.5m;
        invoice.HasDocuments = true;
        invoice.TransporterId = transporterId;
        invoice.Transporter = new Transporter { Id = transporterId, NetUid = transporterNetUid, Name = "posted by the caller" };

        CheckoutResult result = await NewOrderService().GenerateNewSaleWithInvoice(
            invoice, scenario.ClientNetUid, false, scenario.WithVat, NewAttempt());

        StoredSale stored = ReadSale(result.Sale.Id);
        Assert.Null(stored.UserId);
        Assert.False(stored.IsAcceptedToPacking);
        Assert.False(stored.IsMerged);
        Assert.Null(stored.ParentNetId);
        Assert.Equal(0m, stored.ShippingAmount);
        Assert.False(stored.IsPrintedPaymentInvoice);
        Assert.False(stored.IsFullPayment);
        Assert.Null(stored.RetailClientId);
        Assert.Null(stored.MisplacedSaleId);
        Assert.Null(stored.SaleInvoiceDocumentId);
        Assert.Null(stored.CustomersOwnTtnId);
        Assert.Null(stored.WorkplaceId);
        Assert.True(stored.IsCashOnDelivery);
        Assert.Equal(150.5m, stored.CashOnDeliveryAmount);
        Assert.True(stored.HasDocuments);
        Assert.Equal(transporterId, stored.TransporterId);
        Assert.Equal(recipientId, stored.DeliveryRecipientId);
        Assert.Equal(addressId, stored.DeliveryRecipientAddressId);
        Assert.Equal("checkout atomicity test", stored.Comment);

        Assert.True(await _crm.WaitForAsync("sales/update/ecommerce", 1, TimeSpan.FromSeconds(5)));
        using JsonDocument payload = JsonDocument.Parse(_crm.Body("sales/update/ecommerce"));
        JsonElement transporter = payload.RootElement.GetProperty("Transporter");
        Assert.Equal(transporterId, transporter.GetProperty("Id").GetInt64());
        Assert.Equal(transporterName, transporter.GetProperty("Name").GetString());
    }

    [Fact]
    public async Task An_invoice_checkout_rejects_a_transporter_the_shop_does_not_offer_and_a_negative_cash_on_delivery() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem item = await AddFreshCartItem(scenario, 0);
        CartItemState before = ReadItem(item.NetUid);
        Watermark watermark = CurrentWatermark();
        (long transporterId, _, _) = SelectableTransporter();
        Sale removed = InvoiceFor(item);
        removed.TransporterId = DeletedTransporterId();
        Sale unknown = InvoiceFor(item);
        unknown.Transporter = new Transporter { NetUid = Guid.NewGuid() };
        Sale mismatched = InvoiceFor(item);
        mismatched.Transporter = new Transporter { Id = transporterId, NetUid = Guid.NewGuid() };
        Sale negative = InvoiceFor(item);
        negative.IsCashOnDelivery = true;
        negative.CashOnDeliveryAmount = -1m;

        foreach (Sale rejected in new[] { removed, unknown, mismatched, negative })
            await Assert.ThrowsAsync<ArgumentException>(() =>
                NewOrderService().GenerateNewSaleWithInvoice(
                    rejected, scenario.ClientNetUid, false, scenario.WithVat, NewAttempt()));

        CartItemState after = ReadItem(item.NetUid);
        Assert.Equal(before.ClientShoppingCartId, after.ClientShoppingCartId);
        Assert.Null(after.OrderId);
        Assert.Equal(0, SalesCreatedSince(scenario, watermark));
    }

    [Fact]
    public async Task An_invoice_checkout_forwards_a_typed_in_recipient_as_a_new_record() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem item = await AddFreshCartItem(scenario, 0);
        (Guid foreignRecipientNetUid, Guid foreignAddressNetUid) = CreateDeliveryRecipient(scenario);
        (long foreignRecipientId, long foreignAddressId) = DeliveryIds(foreignRecipientNetUid, foreignAddressNetUid);
        Sale invoice = InvoiceFor(item);
        invoice.DeliveryRecipient = new DeliveryRecipient {
            Id = foreignRecipientId,
            ClientId = scenario.ClientId + 1,
            FullName = "Typed Buyer",
            MobilePhone = "+380000000009"
        };
        invoice.DeliveryRecipientAddress = new DeliveryRecipientAddress {
            Id = foreignAddressId,
            DeliveryRecipientId = foreignRecipientId,
            Value = "Typed street 3",
            City = "Lviv",
            Department = "5"
        };
        long foreignOwnTtnId = CreateForeignLinks(scenario).OwnTtnId;
        invoice.CustomersOwnTtnId = foreignOwnTtnId;
        invoice.CustomersOwnTtn = new CustomersOwnTtn { Id = foreignOwnTtnId, Number = "59000123456789" };

        CheckoutResult result = await NewOrderService().GenerateNewSaleWithInvoice(
            invoice, scenario.ClientNetUid, false, scenario.WithVat, NewAttempt());

        StoredSale stored = ReadSale(result.Sale.Id);
        Assert.Null(stored.DeliveryRecipientId);
        Assert.Null(stored.DeliveryRecipientAddressId);
        Assert.NotNull(stored.CustomersOwnTtnId);
        Assert.NotEqual(foreignOwnTtnId, stored.CustomersOwnTtnId);
        Assert.Equal("59000123456789", OwnTtnNumber(stored.CustomersOwnTtnId.Value));
        Assert.True(await _crm.WaitForAsync("sales/update/ecommerce", 1, TimeSpan.FromSeconds(5)));
        using JsonDocument payload = JsonDocument.Parse(_crm.Body("sales/update/ecommerce"));
        JsonElement recipient = payload.RootElement.GetProperty("DeliveryRecipient");
        Assert.Equal(0, recipient.GetProperty("Id").GetInt64());
        Assert.Equal(0, recipient.GetProperty("ClientId").GetInt64());
        Assert.Equal("Typed Buyer", recipient.GetProperty("FullName").GetString());
        Assert.Equal("+380000000009", recipient.GetProperty("MobilePhone").GetString());
        JsonElement address = payload.RootElement.GetProperty("DeliveryRecipientAddress");
        Assert.Equal(0, address.GetProperty("Id").GetInt64());
        Assert.Equal(0, address.GetProperty("DeliveryRecipientId").GetInt64());
        Assert.Equal("Lviv", address.GetProperty("City").GetString());
        Assert.Equal("5", address.GetProperty("Department").GetString());
    }

    [Fact]
    public async Task Cart_checkout_orders_the_cart_of_the_selected_agreement_whatever_vat_mode_the_caller_names() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem item = await AddFreshCartItem(scenario, 0);

        CheckoutResult result = await NewOrderService().GenerateNewOrderAndSaleFromClientShoppingCart(
            scenario.ClientNetUid, !scenario.WithVat, NewAttempt());

        CartItemState moved = ReadItem(item.NetUid);
        Assert.Equal(SaleOrderId(result.Sale.Id), moved.OrderId);
        Assert.Null(moved.ClientShoppingCartId);
    }

    [Fact]
    public async Task A_workplace_login_checks_out_its_own_cart_and_leaves_the_owners_cart_alone() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem ownerItem = await AddFreshCartItem(scenario, 1);
        (long workplaceId, Guid workplaceNetUid) = CreateWorkplace(scenario, scenario.ClientAgreementId);
        OrderItem workplaceItem = await NewCartService().Add(
            NewCartLine(scenario.ProductNetUids[0]), workplaceNetUid, scenario.WithVat);

        CheckoutResult result = await NewOrderService().GenerateNewOrderAndSaleFromClientShoppingCart(
            workplaceNetUid, scenario.WithVat, NewAttempt());

        Assert.Equal(SaleOrderId(result.Sale.Id), ReadItem(workplaceItem.NetUid).OrderId);
        Assert.Null(ReadItem(ownerItem.NetUid).OrderId);
        StoredSale stored = ReadSale(result.Sale.Id);
        Assert.Equal(workplaceId, stored.WorkplaceId);
        Assert.Equal(ManagerId(scenario), stored.UserId);
    }

    [Fact]
    public async Task Offer_acceptance_by_a_workplace_login_moves_its_own_cart_into_the_order() {
        if (!Ready(out CheckoutScenario scenario)) return;

        OrderItem ownerItem = await AddFreshCartItem(scenario, 1);
        (_, Guid workplaceNetUid) = CreateWorkplace(scenario, scenario.ClientAgreementId);
        OrderItem workplaceItem = await NewCartService().Add(
            NewCartLine(scenario.ProductNetUids[0]), workplaceNetUid, scenario.WithVat);
        (Guid offerNetUid, Guid offerItemNetUid) = CreateOffer(scenario, OfferScopeProduct(scenario, 2), 1);

        CheckoutResult result = await NewOfferService().GenerateNewOrderAndSaleFromOffer(
            OfferSelection(offerNetUid, offerItemNetUid, 1), workplaceNetUid, true, NewAttempt());

        Assert.Equal(SaleOrderId(result.Sale.Id), ReadItem(workplaceItem.NetUid).OrderId);
        Assert.Null(ReadItem(ownerItem.NetUid).OrderId);
    }

    [Fact]
    public async Task Offer_acceptance_skips_a_line_with_no_sellable_stock_and_orders_the_rest() {
        if (!Ready(out CheckoutScenario scenario)) return;

        long stockedProductId = ScenarioProductId(scenario, 0);
        long emptyProductId = ScenarioProductId(scenario, 1);
        double emptyProductStock = PurchaseStock(emptyProductId, scenario);
        (Guid offerNetUid, Guid stockedLineNetUid) = CreateOffer(scenario, stockedProductId, 2);
        Guid emptyLineNetUid = AddOfferLine(offerNetUid, emptyProductId, 4);
        long lineWatermark = LatestOrderItemId();
        ClientShoppingCart selection = OfferSelection(offerNetUid, stockedLineNetUid, 2);
        selection.OrderItems.Add(new OrderItem { NetUid = emptyLineNetUid, Qty = 4 });

        SetPurchaseStock(emptyProductId, scenario, -3);
        try {
            CheckoutResult result = await NewOfferService().GenerateNewOrderAndSaleFromOffer(
                selection, scenario.ClientNetUid, false, NewAttempt());

            StoredLine ordered = Assert.Single(LinesCreatedSince(lineWatermark, stockedProductId));
            Assert.Equal(SaleOrderId(result.Sale.Id), ordered.OrderId);
            Assert.Equal(2d, ordered.Qty);
            Assert.Empty(LinesCreatedSince(lineWatermark, emptyProductId));
            Assert.Equal(-3d, PurchaseStock(emptyProductId, scenario));
        } finally {
            SetPurchaseStock(emptyProductId, scenario, emptyProductStock);
        }
    }

    [Fact]
    public async Task Offer_acceptance_with_nothing_sellable_is_rejected_and_leaves_the_offer_open() {
        if (!Ready(out CheckoutScenario scenario)) return;

        long productId = ScenarioProductId(scenario, 1);
        double stockBefore = PurchaseStock(productId, scenario);
        (Guid offerNetUid, Guid offerItemNetUid) = CreateOffer(scenario, productId, 4);
        Watermark watermark = CurrentWatermark();
        long lineWatermark = LatestOrderItemId();

        foreach (double stock in new[] { 0d, -3d }) {
            SetPurchaseStock(productId, scenario, stock);
            try {
                await Assert.ThrowsAsync<CheckoutConflictException>(() =>
                    NewOfferService().GenerateNewOrderAndSaleFromOffer(
                        OfferSelection(offerNetUid, offerItemNetUid, 4), scenario.ClientNetUid, false, NewAttempt()));
            } finally {
                SetPurchaseStock(productId, scenario, stockBefore);
            }
        }

        Assert.False(OfferProcessed(offerNetUid));
        Assert.Equal(0, OrdersCreatedSince(scenario, watermark));
        Assert.Empty(LinesCreatedSince(lineWatermark, productId));
    }

    private static async Task<T[]> SettleSameKeyRace<T>(IEnumerable<Task<T>> submissions) {
        Task<T>[] tasks = submissions.ToArray();
        await Task.WhenAll(tasks.Select(task => task.ContinueWith(_ => { })));

        foreach (Task<T> task in tasks.Where(task => task.IsFaulted))
            Assert.IsType<CheckoutConflictException>(task.Exception!.InnerException);

        return tasks.Where(task => task.IsCompletedSuccessfully).Select(task => task.Result).ToArray();
    }

    private bool Ready(out CheckoutScenario scenario) {
        scenario = null!;
        if (!fixture.IsConfigured || !fixture.HasConcordSchema) return false;

        UseUkrainianCulture();
        lock (ScenarioGate) {
            _scenario ??= DiscoverScenario();
        }

        scenario = _scenario;
        return true;
    }

    private TwoCartScenario? TwoCarts() {
        lock (ScenarioGate) {
            if (!_twoCartScenarioSearched) {
                _twoCartScenario = DiscoverTwoCartScenario();
                _twoCartScenarioSearched = true;
            }
        }

        return _twoCartScenario;
    }

    private static void UseUkrainianCulture() {
        CultureInfo culture = new("uk-UA");
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
    }

    private CheckoutScenario DiscoverScenario() {
        foreach (CheckoutScenario candidate in AgreementCandidates(vatMode: null, forOffers: true)) {
            List<Guid> products = PurchasableProducts(candidate, 3);
            if (products.Count == 3) return candidate with { ProductNetUids = products };
        }

        throw new InvalidOperationException("No client agreement with three purchasable products was found in the checkout test database.");
    }

    private TwoCartScenario? DiscoverTwoCartScenario() {
        using SqlConnection connection = fixture.Open();
        List<long> clients = connection.Query<long>("""
            SELECT c.ID
            FROM dbo.Client c
            JOIN dbo.ClientAgreement ca ON ca.ClientID = c.ID AND ca.Deleted = 0
            JOIN dbo.Agreement a ON a.ID = ca.AgreementID AND a.Deleted = 0 AND a.IsActive = 1 AND a.ForReSale = 0 AND a.CurrencyID IS NOT NULL
            JOIN dbo.Organization o ON o.ID = a.OrganizationID AND o.Deleted = 0
            WHERE c.Deleted = 0
              AND NOT EXISTS (SELECT 1 FROM dbo.ClientSubClient l WHERE l.SubClientID = c.ID AND l.Deleted = 0)
            GROUP BY c.ID
            HAVING SUM(CASE WHEN a.WithVATAccounting = 0 THEN 1 ELSE 0 END) > 0
               AND SUM(CASE WHEN a.WithVATAccounting = 1 THEN 1 ELSE 0 END) > 0
            ORDER BY COUNT(*) DESC, c.ID;
            """).Take(10).ToList();

        foreach (long clientId in clients) {
            CheckoutScenario? nonVat = AgreementCandidates(false, clientId)
                .Select(candidate => candidate with { ProductNetUids = PurchasableProducts(candidate, 1) })
                .FirstOrDefault(candidate => candidate.ProductNetUids.Count == 1);
            CheckoutScenario? vat = AgreementCandidates(true, clientId)
                .Select(candidate => candidate with { ProductNetUids = PurchasableProducts(candidate, 1) })
                .FirstOrDefault(candidate => candidate.ProductNetUids.Count == 1);

            if (nonVat != null && vat != null)
                return new TwoCartScenario(nonVat, nonVat.ProductNetUids[0], vat, vat.ProductNetUids[0]);
        }

        return null;
    }

    private IEnumerable<CheckoutScenario> AgreementCandidates(bool? vatMode, long? clientId = null, bool forOffers = false) {
        using SqlConnection connection = fixture.Open();
        return connection.Query<CheckoutScenario>("""
            SELECT TOP (30)
                c.ID AS ClientId,
                c.NetUID AS ClientNetUid,
                a.ID AS AgreementId,
                ca.ID AS ClientAgreementId,
                a.OrganizationID AS OrganizationId,
                a.WithVATAccounting AS WithVat
            FROM dbo.Client c
            JOIN dbo.ClientAgreement ca ON ca.ClientID = c.ID AND ca.Deleted = 0
            JOIN dbo.Agreement a ON a.ID = ca.AgreementID AND a.Deleted = 0 AND a.IsActive = 1 AND a.ForReSale = 0 AND a.CurrencyID IS NOT NULL
            JOIN dbo.Organization o ON o.ID = a.OrganizationID AND o.Deleted = 0
            WHERE c.Deleted = 0
              AND (@clientId IS NULL OR c.ID = @clientId)
              AND (@vatMode IS NULL OR a.WithVATAccounting = @vatMode)
              AND NOT EXISTS (SELECT 1 FROM dbo.ClientSubClient l WHERE l.SubClientID = c.ID AND l.Deleted = 0)
              AND (@clientId IS NOT NULL OR EXISTS (
                    SELECT 1 FROM dbo.Sale s JOIN dbo.[Order] so ON so.ID = s.OrderID
                    WHERE s.ClientAgreementID = ca.ID AND so.OrderSource = 0 AND s.Deleted = 0))
              AND (@forOffers = 0 OR (
                    (SELECT COUNT(*)
                     FROM dbo.ClientAgreement sameMode
                     JOIN dbo.Agreement sameModeAgreement ON sameModeAgreement.ID = sameMode.AgreementID
                     WHERE sameMode.ClientID = c.ID AND sameMode.Deleted = 0
                       AND sameModeAgreement.WithVATAccounting = a.WithVATAccounting) = 1
                    AND EXISTS (
                        SELECT 1
                        FROM dbo.ProductAvailability pa
                        JOIN dbo.Storage st ON st.ID = pa.StorageID
                        WHERE st.OrganizationID = a.OrganizationID AND st.ForDefective = 0
                          AND st.ForVatProducts = a.WithVATAccounting
                          AND pa.Deleted = 0 AND pa.Amount >= 20)))
            ORDER BY ca.ID DESC;
            """, new { clientId, vatMode, forOffers }).ToList();
    }

    private List<Guid> PurchasableProducts(CheckoutScenario candidate, int wanted) {
        SelectAgreement(candidate);

        List<Guid> candidates;
        using (SqlConnection connection = fixture.Open()) {
            candidates = connection.Query<Guid>("""
                SELECT TOP (25) p.NetUID
                FROM dbo.ProductAvailability pa
                JOIN dbo.Storage s ON s.ID = pa.StorageID
                JOIN dbo.Product p ON p.ID = pa.ProductID
                WHERE pa.Deleted = 0 AND pa.Amount >= 20
                  AND s.Deleted = 0 AND s.ForDefective = 0 AND s.Locale = N'uk'
                  AND (s.OrganizationID = @OrganizationId OR EXISTS (
                        SELECT 1 FROM dbo.Organization ao
                        WHERE ao.ID = @OrganizationId AND ao.Deleted = 0 AND ao.StorageID = s.ID))
                  AND p.Deleted = 0 AND p.IsForWeb = 1
                ORDER BY pa.Amount DESC, p.ID;
                """, new { candidate.OrganizationId }).Distinct().ToList();
        }

        ClientShoppingCartService cartService = NewCartService();
        List<Guid> purchasable = new();
        cartService.DeleteAllItemsFromShoppingCartByClientNetId(candidate.ClientNetUid, candidate.WithVat).GetAwaiter().GetResult();

        foreach (Guid productNetUid in candidates) {
            try {
                cartService.Add(NewCartLine(productNetUid), candidate.ClientNetUid, candidate.WithVat).GetAwaiter().GetResult();
                purchasable.Add(productNetUid);
            } catch (Exception) {
            }

            if (purchasable.Count == wanted) break;
        }

        cartService.DeleteAllItemsFromShoppingCartByClientNetId(candidate.ClientNetUid, candidate.WithVat).GetAwaiter().GetResult();
        return purchasable;
    }

    private void SelectAgreement(CheckoutScenario scenario) {
        using SqlConnection connection = fixture.Open();
        connection.Execute("""
            UPDATE a
            SET a.IsSelected = CASE WHEN a.ID = @AgreementId THEN 1 ELSE 0 END
            FROM dbo.Agreement a
            JOIN dbo.ClientAgreement ca ON ca.AgreementID = a.ID
            WHERE ca.ClientID = @ClientId;
            """, new { scenario.AgreementId, scenario.ClientId });
    }

    private async Task PrepareCart(CheckoutScenario scenario, Guid productNetUid) {
        SelectAgreement(scenario);
        ClientShoppingCartService cartService = NewCartService();
        await cartService.DeleteAllItemsFromShoppingCartByClientNetId(scenario.ClientNetUid, scenario.WithVat);
        await cartService.Add(NewCartLine(productNetUid), scenario.ClientNetUid, scenario.WithVat);
    }

    private async Task<OrderItem> AddFreshCartItem(CheckoutScenario scenario, int productIndex) {
        SelectAgreement(scenario);
        ClientShoppingCartService cartService = NewCartService();
        await cartService.DeleteAllItemsFromShoppingCartByClientNetId(scenario.ClientNetUid, scenario.WithVat);
        OrderItem item = await cartService.Add(
            NewCartLine(scenario.ProductNetUids[productIndex]),
            scenario.ClientNetUid,
            scenario.WithVat);
        Assert.NotEqual(Guid.Empty, item.NetUid);
        return item;
    }

    private static OrderItem NewCartLine(Guid productNetUid) {
        return new OrderItem { Product = new Product { NetUid = productNetUid }, Qty = 1, OverLordQty = 1 };
    }

    private static Sale InvoiceFor(OrderItem item, Guid? recipientNetUid = null, Guid? addressNetUid = null) {
        Sale sale = new() { Comment = "checkout atomicity test", Order = new Order() };
        sale.Order.OrderItems.Add(new OrderItem { NetUid = item.NetUid, Qty = item.Qty });
        if (recipientNetUid.HasValue) sale.DeliveryRecipient = new DeliveryRecipient { NetUid = recipientNetUid.Value };
        if (addressNetUid.HasValue) sale.DeliveryRecipientAddress = new DeliveryRecipientAddress { NetUid = addressNetUid.Value };
        return sale;
    }

    private (Guid RecipientNetUid, Guid AddressNetUid) CreateDeliveryRecipient(CheckoutScenario scenario) {
        using SqlConnection connection = fixture.Open();
        long recipientId = new DeliveryRecipientRepository(connection).Add(new DeliveryRecipient {
            ClientId = scenario.ClientId,
            FullName = "Checkout Atomicity Recipient",
            MobilePhone = "+380000000000"
        });
        new DeliveryRecipientAddressRepository(connection).Add(new DeliveryRecipientAddress {
            DeliveryRecipientId = recipientId,
            Value = "Test street 1",
            City = "Kyiv",
            Department = "1"
        });

        return connection.QuerySingle<(Guid, Guid)>(
            "SELECT r.NetUID, a.NetUID FROM dbo.DeliveryRecipient r JOIN dbo.DeliveryRecipientAddress a ON a.DeliveryRecipientID = r.ID WHERE r.ID = @recipientId;",
            new { recipientId });
    }

    private (Guid RecipientNetUid, Guid AddressNetUid) SaleDelivery(long saleId) {
        using SqlConnection connection = fixture.Open();
        return connection.QuerySingle<(Guid, Guid)>(
            "SELECT r.NetUID, a.NetUID FROM dbo.Sale s JOIN dbo.DeliveryRecipient r ON r.ID = s.DeliveryRecipientID JOIN dbo.DeliveryRecipientAddress a ON a.ID = s.DeliveryRecipientAddressID WHERE s.ID = @saleId;",
            new { saleId });
    }

    private static ClientShoppingCart OfferSelection(Guid offerNetUid, Guid offerItemNetUid, double qty) {
        ClientShoppingCart selection = new() { NetUid = offerNetUid };
        selection.OrderItems.Add(new OrderItem { NetUid = offerItemNetUid, Qty = qty });
        return selection;
    }

    private (Guid OfferNetUid, Guid OfferItemNetUid) CreateOffer(CheckoutScenario scenario, long productId, double qty) {
        using SqlConnection connection = fixture.Open();
        long offerId = new ClientShoppingCartRepository(connection).AddAsOffer(new ClientShoppingCart {
            ValidUntil = DateTime.Now.Date.AddDays(3),
            ClientAgreementId = scenario.ClientAgreementId,
            Number = "ATOMIC-TEST",
            IsVatCart = scenario.WithVat
        });
        new OrderItemRepository(connection).Add(new OrderItem {
            ClientShoppingCartId = offerId,
            ProductId = productId,
            Qty = qty,
            OverLordQty = qty,
            OrderedQty = qty,
            PricePerItem = 1.25m,
            ExchangeRateAmount = 1m,
            IsValidForCurrentSale = true
        });

        return connection.QuerySingle<(Guid, Guid)>("""
            SELECT c.NetUID, i.NetUID
            FROM dbo.ClientShoppingCart c
            JOIN dbo.OrderItem i ON i.ClientShoppingCartID = c.ID
            WHERE c.ID = @offerId;
            """, new { offerId });
    }


    private string AllocateLikeGbaServer(
        CheckoutScenario scenario,
        string prefix,
        ManualResetEventSlim? held,
        ManualResetEventSlim? release) {
        Guid organizationNetUid = OrganizationNetUid(scenario);
        using TransactionScope scope = new(
            TransactionScopeOption.RequiresNew,
            new TransactionOptions {
                IsolationLevel = System.Transactions.IsolationLevel.Serializable,
                Timeout = TimeSpan.FromMinutes(1)
            });
        using SqlConnection connection = fixture.Open();
        SaleNumberRepository repository = new(connection);
        SaleNumber last = repository.GetLastGeneratedByOrganizationNetId(
            organizationNetUid,
            prefix,
            DateTime.Now.Year);
        string value = GeneratedSaleNumberPolicy.GetNextValue(prefix, last?.Value!, CheckoutSaleNumbers.SequenceWidth);
        repository.Add(new SaleNumber { OrganizationId = scenario.OrganizationId, Value = value });
        held?.Set();
        release?.Wait(TimeSpan.FromSeconds(30));
        scope.Complete();
        return value;
    }

    private string MonthPrefix(CheckoutScenario scenario) {
        return OrganizationCode(scenario) + MonthCodesResourceNames.GetCurrentMonthCode();
    }

    private string OrganizationCode(CheckoutScenario scenario) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<string?>(
            "SELECT ISNULL(Code, N'') FROM dbo.Organization WHERE ID = @OrganizationId;",
            new { scenario.OrganizationId }) ?? string.Empty;
    }

    private Guid OrganizationNetUid(CheckoutScenario scenario) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<Guid>(
            "SELECT NetUID FROM dbo.Organization WHERE ID = @OrganizationId;",
            new { scenario.OrganizationId });
    }

    private long HighestGeneratedSequence(CheckoutScenario scenario, string prefix) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<long>("""
            SELECT ISNULL(MAX(TRY_CONVERT(bigint, SUBSTRING(Value, LEN(@prefix) + 1, 64))), 0)
            FROM dbo.SaleNumber
            WHERE OrganizationID = @OrganizationId AND Deleted = 0
              AND LEFT(Value, LEN(@prefix)) = @prefix AND LEN(Value) > LEN(@prefix)
              AND Created >= DATEFROMPARTS(YEAR(SYSUTCDATETIME()), 1, 1);
            """, new { prefix, scenario.OrganizationId });
    }

    private void AddSaleNumber(CheckoutScenario scenario, string value) {
        using SqlConnection connection = fixture.Open();
        new SaleNumberRepository(connection).Add(new SaleNumber { OrganizationId = scenario.OrganizationId, Value = value });
    }

    private string SaleNumberValue(long saleId) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<string?>(
            "SELECT n.Value FROM dbo.Sale s JOIN dbo.SaleNumber n ON n.ID = s.SaleNumberID WHERE s.ID = @saleId;",
            new { saleId }) ?? string.Empty;
    }

    private RetailScenario Retail() {
        lock (ScenarioGate) {
            _retailScenario ??= DiscoverRetailScenario();
        }

        return _retailScenario;
    }

    private RetailScenario DiscoverRetailScenario() {
        Storage storage;
        List<(long ProductId, Guid ProductNetUid)> candidates;
        using (SqlConnection connection = fixture.Open()) {
            storage = new StorageRepository(connection).GetWithHighestPriority();
            candidates = connection.Query<(long, Guid)>("""
                SELECT TOP (25) p.ID, p.NetUID
                FROM dbo.ProductAvailability pa
                JOIN dbo.Product p ON p.ID = pa.ProductID AND p.Deleted = 0 AND p.IsForWeb = 1
                WHERE pa.StorageID = @StorageId AND pa.Deleted = 0 AND pa.Amount >= 20
                ORDER BY pa.Amount DESC, p.ID;
                """, new { StorageId = storage.Id }).ToList();
        }

        OrderService pricing = NewOrderService();
        foreach ((long productId, Guid productNetUid) in candidates) {
            try {
                Order priced = pricing.DynamicallyCalculateTotalPrices(new Order {
                    OrderItems = new List<OrderItem> {
                        new() { Product = new Product { NetUid = productNetUid }, Qty = 1 }
                    }
                }, Guid.Empty).GetAwaiter().GetResult();
                if (priced.TotalAmount > 0) return new RetailScenario(storage.Id, productId, productNetUid);
            } catch (ArgumentException) {
            }
        }

        throw new InvalidOperationException("No retail product with stock was found in the checkout test database.");
    }

    private Guid CreateRetailClient() {
        using SqlConnection connection = fixture.Open();
        long id = new RetailClientRepository(connection).Add(new RetailClient {
            Name = "Checkout Atomicity Retail",
            PhoneNumber = "+380000000001",
            ShoppingCartJson = "[]"
        });
        return connection.ExecuteScalar<Guid>("SELECT NetUID FROM dbo.RetailClient WHERE ID = @id;", new { id });
    }

    private static Sale QuickSale(RetailScenario retail) {
        Sale sale = new() {
            Comment = "quick checkout atomicity test",
            Order = new Order(),
            DeliveryRecipient = new DeliveryRecipient { FullName = "Retail Buyer", MobilePhone = "+380000000001" },
            DeliveryRecipientAddress = new DeliveryRecipientAddress { Value = "Test street 2", City = "Kyiv" }
        };
        sale.Order.OrderItems.Add(new OrderItem {
            Product = new Product { NetUid = retail.ProductNetUid },
            Qty = 2,
            OverLordQty = 2
        });
        return sale;
    }

    private double RetailStock(RetailScenario retail) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<double>(
            "SELECT TOP (1) CAST(Amount AS float) FROM dbo.ProductAvailability WHERE ProductID = @ProductId AND StorageID = @StorageId AND Deleted = 0 ORDER BY ID;",
            new { retail.ProductId, retail.StorageId });
    }

    private int RetailSales(Guid retailClientNetUid) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM dbo.Sale s JOIN dbo.RetailClient r ON r.ID = s.RetailClientId WHERE r.NetUID = @retailClientNetUid;",
            new { retailClientNetUid });
    }

    private int RetailPaymentImages(Guid retailClientNetUid) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM dbo.RetailClientPaymentImage i JOIN dbo.RetailClient r ON r.ID = i.RetailClientId WHERE r.NetUID = @retailClientNetUid;",
            new { retailClientNetUid });
    }

    private OrderService NewOrderService(IUserRepositoriesFactory? users = null, ISaleRepositoriesFactory? sales = null) {
        return new OrderService(
            sales ?? new SaleRepositoriesFactory(),
            new ClientRepositoriesFactory(),
            users ?? new UserRepositoriesFactory(),
            new ProductRepositoriesFactory(),
            new AgreementRepositoriesFactory(),
            new StorageRepositoryFactory(),
            new ExchangeRateRepositoriesFactory(),
            new CurrencyRepositoriesFactory(),
            new DeliveryRepositoriesFactory(),
            new RetailClientRepositoriesFactory(),
            fixture.ConnectionFactory,
            new PaymentLinkService(),
            _crm.Factory(),
            NewAccessService(),
            new SearchReindexSignal(),
            new CheckoutExecutor(fixture.ConnectionFactory, new SqlCheckoutLedger()));
    }

    private OfferService NewOfferService(ISaleRepositoriesFactory? sales = null) {
        return new OfferService(
            new ClientRepositoriesFactory(),
            sales ?? new SaleRepositoriesFactory(),
            new ProductRepositoriesFactory(),
            new UserRepositoriesFactory(),
            fixture.ConnectionFactory,
            _crm.Factory(),
            NewAccessService(),
            new CheckoutExecutor(fixture.ConnectionFactory, new SqlCheckoutLedger()));
    }

    private static ISaleRepositoriesFactory FailingSaleInsertFactory() {
        return SaleFactory(_ => throw new InvalidOperationException("Simulated failure before the sale insert."));
    }

    private static ISaleRepositoriesFactory SaleFactory(Func<IDbConnection, ISaleRepository> saleRepository) {
        SaleRepositoriesFactory real = new();
        Mock<ISaleRepositoriesFactory> factory = new(MockBehavior.Strict);
        factory.Setup(candidate => candidate.NewOrderRepository(It.IsAny<IDbConnection>()))
            .Returns<IDbConnection>(real.NewOrderRepository);
        factory.Setup(candidate => candidate.NewOrderItemRepository(It.IsAny<IDbConnection>()))
            .Returns<IDbConnection>(real.NewOrderItemRepository);
        factory.Setup(candidate => candidate.NewBaseLifeCycleStatusRepository(It.IsAny<IDbConnection>()))
            .Returns<IDbConnection>(real.NewBaseLifeCycleStatusRepository);
        factory.Setup(candidate => candidate.NewBaseSalePaymentStatusRepository(It.IsAny<IDbConnection>()))
            .Returns<IDbConnection>(real.NewBaseSalePaymentStatusRepository);
        factory.Setup(candidate => candidate.NewSaleNumberRepository(It.IsAny<IDbConnection>()))
            .Returns<IDbConnection>(real.NewSaleNumberRepository);
        factory.Setup(candidate => candidate.NewMisplacedSaleRepository(It.IsAny<IDbConnection>()))
            .Returns<IDbConnection>(real.NewMisplacedSaleRepository);
        factory.Setup(candidate => candidate.NewSaleRepository(It.IsAny<IDbConnection>()))
            .Returns(saleRepository);
        return factory.Object;
    }

    private ClientShoppingCartService NewCartService() {
        return new ClientShoppingCartService(
            new ClientRepositoriesFactory(),
            new SaleRepositoriesFactory(),
            new ProductRepositoriesFactory(),
            new StorageRepositoryFactory(),
            new PricingRepositoriesFactory(),
            new ExchangeRateRepositoriesFactory(),
            new CurrencyRepositoriesFactory(),
            fixture.ConnectionFactory,
            new AgreementRepositoriesFactory(),
            new RecordingCrmHandler().Factory(),
            new SearchReindexSignal());
    }

    private ClientResourceAccessService NewAccessService() {
        return new ClientResourceAccessService(
            fixture.ConnectionFactory,
            new ClientRepositoriesFactory(),
            new DeliveryRepositoriesFactory(),
            new SaleRepositoriesFactory());
    }

    private static CheckoutAttempt NewAttempt() {
        return new CheckoutAttempt(Guid.NewGuid(), CheckoutFingerprint.Compute(Guid.NewGuid().ToString()));
    }

    private Watermark CurrentWatermark() {
        using SqlConnection connection = fixture.Open();
        return connection.QuerySingle<Watermark>(
            "SELECT ISNULL((SELECT MAX(ID) FROM dbo.[Order]), 0) AS OrderId, ISNULL((SELECT MAX(ID) FROM dbo.Sale), 0) AS SaleId;");
    }

    private CartItemState ReadItem(Guid netUid) {
        using SqlConnection connection = fixture.Open();
        return connection.QuerySingle<CartItemState>("""
            SELECT
                i.ID AS Id,
                i.ClientShoppingCartID AS ClientShoppingCartId,
                i.OrderID AS OrderId,
                i.Deleted,
                CAST(ISNULL((SELECT SUM(r.Qty) FROM dbo.ProductReservation r WHERE r.OrderItemID = i.ID AND r.Deleted = 0), 0) AS float) AS ReservedQty
            FROM dbo.OrderItem i
            WHERE i.NetUID = @netUid;
            """, new { netUid });
    }

    private long OfferScopeProduct(CheckoutScenario scenario, int index) {
        using SqlConnection connection = fixture.Open();
        return connection.Query<long>("""
            SELECT TOP (10) pa.ProductID
            FROM dbo.ProductAvailability pa
            JOIN dbo.Organization o ON o.ID = @OrganizationId AND o.StorageID = pa.StorageID
            JOIN dbo.Storage s ON s.ID = pa.StorageID
            JOIN dbo.Product p ON p.ID = pa.ProductID AND p.Deleted = 0
            WHERE pa.Deleted = 0 AND pa.Amount >= 20
              AND s.OrganizationID = @OrganizationId AND s.ForDefective = 0 AND s.ForVatProducts = @WithVat
            GROUP BY pa.ProductID
            ORDER BY MAX(pa.Amount) DESC, pa.ProductID;
            """, new { scenario.OrganizationId, scenario.WithVat }).ElementAt(index);
    }

    private double OfferScopeStock(long productId, CheckoutScenario scenario) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<double>("""
            SELECT CAST(ISNULL(SUM(pa.Amount), 0) AS float)
            FROM dbo.ProductAvailability pa
            JOIN dbo.Storage s ON s.ID = pa.StorageID
            WHERE pa.ProductID = @productId AND pa.Deleted = 0
              AND s.OrganizationID = @OrganizationId AND s.ForDefective = 0 AND s.ForVatProducts = @WithVat;
            """, new { productId, scenario.OrganizationId, scenario.WithVat });
    }

    private double AvailableStock(long productId, long organizationId) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<double>("""
            SELECT CAST(ISNULL(SUM(pa.Amount), 0) AS float)
            FROM dbo.ProductAvailability pa
            JOIN dbo.Storage s ON s.ID = pa.StorageID
            WHERE pa.ProductID = @productId AND pa.Deleted = 0 AND s.OrganizationID = @organizationId;
            """, new { productId, organizationId });
    }

    private double ReservedForOrder(long orderId) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<double>("""
            SELECT CAST(ISNULL(SUM(r.Qty), 0) AS float)
            FROM dbo.ProductReservation r
            JOIN dbo.OrderItem i ON i.ID = r.OrderItemID
            WHERE i.OrderID = @orderId AND r.Deleted = 0;
            """, new { orderId });
    }

    private long SaleOrderId(long saleId) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<long>("SELECT OrderID FROM dbo.Sale WHERE ID = @saleId;", new { saleId });
    }

    private int OrdersCreatedSince(CheckoutScenario scenario, Watermark watermark) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM dbo.[Order] o JOIN dbo.ClientAgreement ca ON ca.ID = o.ClientAgreementID WHERE ca.ClientID = @ClientId AND o.ID > @OrderId;",
            new { scenario.ClientId, watermark.OrderId });
    }

    private int SalesCreatedSince(CheckoutScenario scenario, Watermark watermark) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM dbo.Sale s JOIN dbo.ClientAgreement ca ON ca.ID = s.ClientAgreementID WHERE ca.ClientID = @ClientId AND s.ID > @SaleId;",
            new { scenario.ClientId, watermark.SaleId });
    }

    private bool OfferProcessed(Guid offerNetUid) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<bool>("SELECT IsOfferProcessed FROM dbo.ClientShoppingCart WHERE NetUID = @offerNetUid;", new { offerNetUid });
    }

    private bool ReceiptExists(Guid operationNetUid) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM dbo.EcommerceSalesCreationLedger WHERE OperationNetUid = @operationNetUid;",
            new { operationNetUid }) == 1;
    }

    private bool ReceiptCompleted(Guid operationNetUid) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<int>(
            "SELECT COUNT(*) FROM dbo.EcommerceSalesCreationLedger WHERE OperationNetUid = @operationNetUid AND CompletedUtc IS NOT NULL;",
            new { operationNetUid }) == 1;
    }

    private string OwnTtnNumber(long ownTtnId) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<string>("SELECT Number FROM dbo.CustomersOwnTtn WHERE ID = @ownTtnId;", new { ownTtnId })!;
    }

    private long LatestOrderId() {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<long>("SELECT MAX(ID) FROM dbo.[Order];");
    }

    private long LatestOrderItemId() {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<long>("SELECT MAX(ID) FROM dbo.OrderItem;");
    }

    private long AnyUserId() {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<long>("SELECT TOP (1) ID FROM dbo.[User] WHERE Deleted = 0 ORDER BY ID;");
    }

    private long? OrderUserId(long orderId) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<long?>("SELECT UserID FROM dbo.[Order] WHERE ID = @orderId;", new { orderId });
    }

    private void SetRetailStock(RetailScenario retail, double amount) {
        using SqlConnection connection = fixture.Open();
        connection.Execute("""
            UPDATE dbo.ProductAvailability SET Amount = @amount
            WHERE ID = (
                SELECT TOP (1) ID FROM dbo.ProductAvailability
                WHERE ProductID = @ProductId AND StorageID = @StorageId AND Deleted = 0
                ORDER BY ID);
            """, new { retail.ProductId, retail.StorageId, amount });
    }

    private long RetailSaleId(Guid retailClientNetUid) {
        using SqlConnection connection = fixture.Open();
        return connection.QuerySingle<long>(
            "SELECT s.ID FROM dbo.Sale s JOIN dbo.RetailClient r ON r.ID = s.RetailClientId WHERE r.NetUID = @retailClientNetUid;",
            new { retailClientNetUid });
    }

    private const string StoredLineSql = """
        SELECT
            i.ID AS Id,
            i.OrderID AS OrderId,
            i.ClientShoppingCartID AS ClientShoppingCartId,
            i.UserId AS UserId,
            i.Comment,
            i.IsFromShiftedItem,
            i.MisplacedSaleID AS MisplacedSaleId,
            i.PricePerItem,
            CAST(i.Qty AS float) AS Qty
        FROM dbo.OrderItem i
        """;

    private List<StoredLine> LinesCreatedSince(long lineWatermark, long productId) {
        using SqlConnection connection = fixture.Open();
        return connection.Query<StoredLine>(
            StoredLineSql + " WHERE i.ID > @lineWatermark AND i.ProductID = @productId ORDER BY i.ID;",
            new { lineWatermark, productId }).ToList();
    }

    private StoredLine ReadLine(Guid netUid) {
        using SqlConnection connection = fixture.Open();
        return connection.QuerySingle<StoredLine>(StoredLineSql + " WHERE i.NetUID = @netUid;", new { netUid });
    }

    private void DetachLinesCreatedSince(long lineWatermark, long productId) {
        using SqlConnection connection = fixture.Open();
        connection.Execute(
            "UPDATE dbo.OrderItem SET OrderID = NULL, ClientShoppingCartID = NULL WHERE ID > @lineWatermark AND ProductID = @productId AND MisplacedSaleID IS NOT NULL;",
            new { lineWatermark, productId });
    }

    private StoredSale ReadSale(long saleId) {
        using SqlConnection connection = fixture.Open();
        return connection.QuerySingle<StoredSale>("""
            SELECT
                s.UserID AS UserId,
                s.IsAcceptedToPacking,
                s.IsMerged,
                s.ParentNetId,
                s.IsCashOnDelivery,
                s.CashOnDeliveryAmount,
                s.ShippingAmount,
                s.HasDocuments,
                s.IsPrintedPaymentInvoice,
                s.IsFullPayment,
                s.RetailClientId,
                s.MisplacedSaleId,
                s.SaleInvoiceDocumentID AS SaleInvoiceDocumentId,
                s.CustomersOwnTtnID AS CustomersOwnTtnId,
                s.WorkplaceID AS WorkplaceId,
                s.TransporterID AS TransporterId,
                s.DeliveryRecipientID AS DeliveryRecipientId,
                s.DeliveryRecipientAddressID AS DeliveryRecipientAddressId,
                s.Comment
            FROM dbo.Sale s
            WHERE s.ID = @saleId;
            """, new { saleId });
    }

    private (long RecipientId, long AddressId) DeliveryIds(Guid recipientNetUid, Guid addressNetUid) {
        using SqlConnection connection = fixture.Open();
        return connection.QuerySingle<(long, long)>(
            "SELECT (SELECT ID FROM dbo.DeliveryRecipient WHERE NetUID = @recipientNetUid), (SELECT ID FROM dbo.DeliveryRecipientAddress WHERE NetUID = @addressNetUid);",
            new { recipientNetUid, addressNetUid });
    }

    private ForeignLinks CreateForeignLinks(CheckoutScenario scenario) {
        using SqlConnection connection = fixture.Open();
        SaleRepositoriesFactory sales = new();
        long retailClientId = new RetailClientRepository(connection).Add(new RetailClient {
            Name = "Checkout Foreign Retail",
            PhoneNumber = "+380000000002",
            ShoppingCartJson = "[]"
        });

        return new ForeignLinks(
            retailClientId,
            CreateWorkplace(scenario, null).Id,
            sales.NewSaleRepository(connection).AddCustomersOwnTtn(new CustomersOwnTtn { Number = "FOREIGN-TTN" }),
            sales.NewMisplacedSaleRepository(connection).Add(new MisplacedSale { RetailClientId = retailClientId }),
            sales.NewSaleInvoiceDocumentRepository(connection).Add(new SaleInvoiceDocument { City = "Kyiv" }));
    }

    private (long Id, Guid NetUid) CreateWorkplace(CheckoutScenario scenario, long? selectedClientAgreementId) {
        using SqlConnection connection = fixture.Open();
        IWorkplaceRepository workplaces = new ClientRepositoriesFactory().NewWorkplaceRepository(connection);
        long workplaceId = workplaces.AddWorkplace(new Workplace {
            FirstName = "Checkout",
            MiddleName = "Test",
            LastName = "Workplace",
            Email = $"{Guid.NewGuid():N}@checkout.test",
            PhoneNumber = "+380000000003",
            MainClientId = scenario.ClientId,
            Abbreviation = "CW",
            Region = "uk"
        });
        if (selectedClientAgreementId.HasValue)
            workplaces.AddWorkplaceClientAgreement(new WorkplaceClientAgreement {
                WorkplaceId = workplaceId,
                ClientAgreementId = selectedClientAgreementId.Value,
                IsSelected = true
            });

        return (workplaceId, connection.ExecuteScalar<Guid>("SELECT NetUID FROM dbo.Workplace WHERE ID = @workplaceId;", new { workplaceId }));
    }

    private (long Id, Guid NetUid, string Name) SelectableTransporter() {
        using SqlConnection connection = fixture.Open();
        return connection.QueryFirst<(long, Guid, string)>("""
            SELECT TOP (1) t.ID, t.NetUID, t.Name
            FROM dbo.Transporter t
            JOIN dbo.TransporterType tt ON tt.ID = t.TransporterTypeID AND tt.Deleted = 0
            WHERE t.Deleted = 0
            ORDER BY t.ID;
            """);
    }

    private long DeletedTransporterId() {
        using SqlConnection connection = fixture.Open();
        long typeId = connection.ExecuteScalar<long>("SELECT TOP (1) ID FROM dbo.TransporterType WHERE Deleted = 0 ORDER BY ID;");
        long transporterId = new TransporterRepository(connection).Add(new Transporter {
            Name = "Checkout removed transporter",
            TransporterTypeId = typeId,
            CssClass = string.Empty
        });
        connection.Execute("UPDATE dbo.Transporter SET Deleted = 1 WHERE ID = @transporterId;", new { transporterId });
        return transporterId;
    }

    private long ManagerId(CheckoutScenario scenario) {
        using SqlConnection connection = fixture.Open();
        return new UserRepositoriesFactory().NewUserRepository(connection).GetManagerOrGBAIdByClientNetId(scenario.ClientNetUid);
    }

    private long ScenarioProductId(CheckoutScenario scenario, int index) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<long>(
            "SELECT ID FROM dbo.Product WHERE NetUID = @netUid;",
            new { netUid = scenario.ProductNetUids[index] });
    }

    private Guid AddOfferLine(Guid offerNetUid, long productId, double qty) {
        using SqlConnection connection = fixture.Open();
        long offerId = connection.ExecuteScalar<long>("SELECT ID FROM dbo.ClientShoppingCart WHERE NetUID = @offerNetUid;", new { offerNetUid });
        long itemId = new OrderItemRepository(connection).Add(new OrderItem {
            ClientShoppingCartId = offerId,
            ProductId = productId,
            Qty = qty,
            OverLordQty = qty,
            OrderedQty = qty,
            PricePerItem = 1.25m,
            ExchangeRateAmount = 1m,
            IsValidForCurrentSale = true
        });
        return connection.ExecuteScalar<Guid>("SELECT NetUID FROM dbo.OrderItem WHERE ID = @itemId;", new { itemId });
    }

    private double PurchaseStock(long productId, CheckoutScenario scenario) {
        using SqlConnection connection = fixture.Open();
        return connection.ExecuteScalar<double>("""
            SELECT CAST(pa.Amount AS float)
            FROM dbo.ProductAvailability pa
            JOIN dbo.Organization o ON o.StorageID = pa.StorageID
            WHERE o.ID = @OrganizationId AND pa.ProductID = @productId AND pa.Deleted = 0;
            """, new { productId, scenario.OrganizationId });
    }

    private void SetPurchaseStock(long productId, CheckoutScenario scenario, double amount) {
        using SqlConnection connection = fixture.Open();
        connection.Execute("""
            UPDATE pa SET pa.Amount = @amount
            FROM dbo.ProductAvailability pa
            JOIN dbo.Organization o ON o.StorageID = pa.StorageID
            WHERE o.ID = @OrganizationId AND pa.ProductID = @productId AND pa.Deleted = 0;
            """, new { productId, scenario.OrganizationId, amount });
    }

    private sealed record CheckoutScenario {
        public long ClientId { get; init; }
        public Guid ClientNetUid { get; init; }
        public long AgreementId { get; init; }
        public long ClientAgreementId { get; init; }
        public long OrganizationId { get; init; }
        public bool WithVat { get; init; }
        public List<Guid> ProductNetUids { get; init; } = new();
    }

    private sealed class Watermark {
        public long OrderId { get; init; }
        public long SaleId { get; init; }
    }

    private sealed record RetailScenario(long StorageId, long ProductId, Guid ProductNetUid);

    private sealed record TwoCartScenario(
        CheckoutScenario NonVat,
        Guid NonVatProductNetUid,
        CheckoutScenario Vat,
        Guid VatProductNetUid);

    private sealed class CartItemState {
        public long Id { get; init; }
        public long? ClientShoppingCartId { get; init; }
        public long? OrderId { get; init; }
        public bool Deleted { get; init; }
        public double ReservedQty { get; init; }
    }

    private sealed record ForeignLinks(
        long RetailClientId,
        long WorkplaceId,
        long OwnTtnId,
        long MisplacedSaleId,
        long InvoiceDocumentId);

    private sealed class StoredLine {
        public long Id { get; init; }
        public long? OrderId { get; init; }
        public long? ClientShoppingCartId { get; init; }
        public long? UserId { get; init; }
        public string? Comment { get; init; }
        public bool IsFromShiftedItem { get; init; }
        public long? MisplacedSaleId { get; init; }
        public decimal PricePerItem { get; init; }
        public double Qty { get; init; }
    }

    private sealed class StoredSale {
        public long? UserId { get; init; }
        public bool IsAcceptedToPacking { get; init; }
        public bool IsMerged { get; init; }
        public Guid? ParentNetId { get; init; }
        public bool IsCashOnDelivery { get; init; }
        public decimal CashOnDeliveryAmount { get; init; }
        public decimal ShippingAmount { get; init; }
        public bool HasDocuments { get; init; }
        public bool IsPrintedPaymentInvoice { get; init; }
        public bool IsFullPayment { get; init; }
        public long? RetailClientId { get; init; }
        public long? MisplacedSaleId { get; init; }
        public long? SaleInvoiceDocumentId { get; init; }
        public long? CustomersOwnTtnId { get; init; }
        public long? WorkplaceId { get; init; }
        public long? TransporterId { get; init; }
        public long? DeliveryRecipientId { get; init; }
        public long? DeliveryRecipientAddressId { get; init; }
        public string? Comment { get; init; }
    }
}
