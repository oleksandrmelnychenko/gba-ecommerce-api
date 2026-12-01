using GBA.Common.Exceptions.CustomExceptions;
using GBA.Domain.Entities.Sales;

namespace GBA.Ecommerce.Api.Tests;

public sealed class QuantityRejectionTests {
    public static TheoryData<double> ImpossibleQuantities => new() {
        0d,
        -1d,
        double.NaN,
        double.PositiveInfinity,
        double.NegativeInfinity,
        100000.5d,
        1e12
    };

    [Theory]
    [MemberData(nameof(ImpossibleQuantities))]
    public async Task Adding_a_line_with_an_impossible_quantity_is_rejected_as_quantity_invalid(double quantity) {
        CartServiceMocks mocks = new();

        ShopRejectionException rejection = await Assert.ThrowsAsync<ShopRejectionException>(() =>
            mocks.Service().Add(new OrderItem { ProductId = 41, Qty = quantity }, mocks.ActorNetId, withVat: false));

        Assert.Same(ShopRejection.QuantityInvalid, rejection.Rejection);
    }

    [Theory]
    [MemberData(nameof(ImpossibleQuantities))]
    public async Task Changing_a_line_to_an_impossible_quantity_is_rejected_as_quantity_invalid(double quantity) {
        CartServiceMocks mocks = new();

        ShopRejectionException rejection = await Assert.ThrowsAsync<ShopRejectionException>(() =>
            mocks.Service().Update(new OrderItem { Id = 41, Qty = quantity }, mocks.ActorNetId, withVat: false));

        Assert.Same(ShopRejection.QuantityInvalid, rejection.Rejection);
    }

    [Theory]
    [MemberData(nameof(ImpossibleQuantities))]
    public async Task Changing_many_lines_rejects_an_impossible_quantity_instead_of_skipping_it(double quantity) {
        CartServiceMocks mocks = new();

        ShopRejectionException rejection = await Assert.ThrowsAsync<ShopRejectionException>(() =>
            mocks.Service().Update(
                new List<OrderItem> { new() { Id = 41, Qty = quantity } },
                mocks.ActorNetId,
                withVat: false));

        Assert.Same(ShopRejection.QuantityInvalid, rejection.Rejection);
    }

    [Fact]
    public async Task Fractional_and_ordinary_quantities_are_still_accepted_by_the_quantity_check() {
        CartServiceMocks mocks = new();

        ShopRejectionException rejection = await Assert.ThrowsAsync<ShopRejectionException>(() =>
            mocks.Service().Update(new OrderItem { Id = 41, Qty = 2.5d }, mocks.ActorNetId, withVat: false));

        Assert.Same(ShopRejection.CartLineNotFound, rejection.Rejection);
    }
}
