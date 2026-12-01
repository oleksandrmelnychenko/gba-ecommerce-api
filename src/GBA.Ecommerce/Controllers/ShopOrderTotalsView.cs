using GBA.Domain.Entities.Products;
using GBA.Domain.Entities.Sales;

namespace GBA.Ecommerce.Controllers;

public static class ShopOrderTotalsView {
    public static Order From(Order order) {
        if (order == null) return null;

        Order totals = new() {
            TotalAmount = order.TotalAmount,
            TotalAmountLocal = order.TotalAmountLocal,
            OverLordTotalAmount = order.OverLordTotalAmount,
            OverLordTotalAmountLocal = order.OverLordTotalAmountLocal
        };

        foreach (OrderItem orderItem in order.OrderItems) {
            if (orderItem == null) continue;

            totals.OrderItems.Add(new OrderItem {
                Qty = orderItem.Qty,
                OverLordQty = orderItem.OverLordQty,
                Product = orderItem.Product == null
                    ? null
                    : new Product {
                        Id = orderItem.Product.Id,
                        NetUid = orderItem.Product.NetUid,
                        VendorCode = orderItem.Product.VendorCode
                    }
            });
        }

        return totals;
    }
}
