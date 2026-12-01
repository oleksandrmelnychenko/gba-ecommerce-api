using System.Threading.Tasks;
using GBA.Common.ResponseBuilder.Contracts;
using GBA.Common.WebApi;
using GBA.Common.WebApi.RoutingConfiguration.Maps;
using GBA.Services.Services.Products.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;

namespace GBA.Ecommerce.Controllers;

[AssignControllerRoute(WebApiEnvironmnet.Current, WebApiVersion.ApiVersion1, ApplicationSegments.CarBrands)]
public sealed class CarBrandsController(
    ICarBrandService carBrandService,
    IResponseFactory responseFactory)
    : WebApiControllerBase(responseFactory) {
    [HttpGet]
    [AllowAnonymous]
    [AssignActionRoute(CarBrandsSegments.GET_ALL_CAR_BRANDS)]
    [OutputCache(PolicyName = "Brands")]
    public async Task<IActionResult> GetAllCarBrandsAsync() {
        return Ok(
            SuccessResponseBody(
                await carBrandService.GetAllCarBrands()
            )
        );
    }
}
