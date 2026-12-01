using GBA.Common.Exceptions.CustomExceptions;

namespace GBA.Services.Infrastructure;

public static class ShopQuantities {
    public const double Maximum = 100000d;

    public const string InvalidMessage = "Order item quantity is invalid.";

    public static bool IsOrderable(double quantity) {
        return double.IsFinite(quantity) && quantity > 0d && quantity <= Maximum;
    }

    public static void Require(double quantity) {
        if (!IsOrderable(quantity))
            throw new ShopRejectionException(ShopRejection.QuantityInvalid, InvalidMessage);
    }
}
