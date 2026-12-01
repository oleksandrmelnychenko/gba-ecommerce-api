using GBA.Domain.Entities.Products;
using GBA.Domain.Entities.Sales;

namespace GBA.Services.Infrastructure;

public static class ShopOrderLines {
    public static OrderItem FromRequest(OrderItem requested) {
        if (requested == null) return null;

        return new OrderItem {
            ProductId = requested.ProductId,
            Product = requested.Product == null
                ? null
                : new Product {
                    Id = requested.Product.Id,
                    NetUid = requested.Product.NetUid,
                    VendorCode = requested.Product.VendorCode
                },
            Qty = requested.Qty,
            ClientShoppingCartId = null,
            OrderId = null,
            UserId = null,
            Comment = null,
            AssignedSpecificationId = null,
            MisplacedSaleId = null,
            IsFromShiftedItem = false,
            IsFromOffer = false,
            IsFromReSale = false,
            IsMisplacedItem = false
        };
    }
}
