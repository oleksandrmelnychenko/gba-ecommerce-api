using GBA.Ecommerce.Controllers;
using GBA.Services.Services.Regions.Contracts;

namespace GBA.Ecommerce.Api.Tests;

public sealed class RegionCodeRouteTests {
    [Fact]
    public async Task The_shop_has_no_route_that_allocates_a_region_code() {
        await using ShopPipelineHost host = await ShopPipelineHost.StartAsync();

        Assert.DoesNotContain(
            host.Endpoints,
            endpoint => endpoint.RoutePattern.RawText!.Contains("regions/codes", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_regions_controller_cannot_reach_the_region_code_allocator() {
        Assert.DoesNotContain(
            typeof(RegionsController).GetConstructors().SelectMany(constructor => constructor.GetParameters()),
            parameter => parameter.ParameterType == typeof(IRegionCodeService));
    }
}
