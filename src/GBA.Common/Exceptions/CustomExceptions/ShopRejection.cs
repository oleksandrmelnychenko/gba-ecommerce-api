using System.Net;

namespace GBA.Common.Exceptions.CustomExceptions;

public sealed class ShopRejection {
    public static readonly ShopRejection OfferNotFound = new("offer_not_found", HttpStatusCode.NotFound);

    public static readonly ShopRejection OfferExpired = new("offer_expired", HttpStatusCode.Gone);

    public static readonly ShopRejection OfferProcessed = new("offer_processed", HttpStatusCode.Gone);

    public static readonly ShopRejection ProductNotAvailable = new("product_not_available", HttpStatusCode.BadRequest);

    public static readonly ShopRejection ProductNotPriced = new("product_not_priced", HttpStatusCode.BadRequest);

    public static readonly ShopRejection CartLineNotFound = new("cart_line_not_found", HttpStatusCode.BadRequest);

    public static readonly ShopRejection AgreementRequired = new("agreement_required", HttpStatusCode.BadRequest);

    public static readonly ShopRejection DeliveryRecipientInvalid =
        new("delivery_recipient_invalid", HttpStatusCode.BadRequest);

    public static readonly ShopRejection DeliveryAddressInvalid =
        new("delivery_address_invalid", HttpStatusCode.BadRequest);

    public static readonly ShopRejection PreOrderInvalid = new("pre_order_invalid", HttpStatusCode.BadRequest);

    public static readonly ShopRejection QuantityInvalid = new("quantity_invalid", HttpStatusCode.BadRequest);

    private ShopRejection(string code, HttpStatusCode statusCode) {
        Code = code;
        StatusCode = statusCode;
    }

    public string Code { get; }

    public HttpStatusCode StatusCode { get; }

    public string MessageKey => "ShopRejection_" + Code;
}
