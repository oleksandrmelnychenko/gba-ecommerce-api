using System.Threading.Tasks;
using GBA.Common.ResponseBuilder.Contracts;
using GBA.Common.WebApi;
using GBA.Common.WebApi.RoutingConfiguration.Maps;
using GBA.Services.Services.Regions.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;

namespace GBA.Ecommerce.Controllers;

[AssignControllerRoute(WebApiEnvironmnet.Current, WebApiVersion.ApiVersion1, ApplicationSegments.Regions)]
public sealed class RegionsController(
    IRegionService regionService,
    IResponseFactory responseFactory)
    : WebApiControllerBase(responseFactory) {
    [HttpGet]
    [AllowAnonymous]
    [AssignActionRoute(RegionsSegments.GET_ALL)]
    [OutputCache(PolicyName = "Regions")]
    public async Task<IActionResult> GetAllRegions() {
        return Ok(SuccessResponseBody(await regionService.GetAllRegions()));
    }
}
