using System;
using System.Threading.Tasks;
using GBA.Common.ResponseBuilder.Contracts;
using GBA.Common.WebApi;
using GBA.Common.WebApi.RoutingConfiguration.Maps;
using GBA.Services.Services.ExchangeRates.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;

namespace GBA.Ecommerce.Controllers;

[AssignControllerRoute(WebApiEnvironmnet.Current, WebApiVersion.ApiVersion1, ApplicationSegments.ExchangeRates)]
public sealed class ExchangeRatesController(
    IExchageRateService exchangeRateService,
    IResponseFactory responseFactory) : WebApiControllerBase(responseFactory) {
    [HttpGet]
    [AllowAnonymous]
    [AssignActionRoute(ExchangeRatesSegments.GET_BY_CURRENT_CULTURE)]
    [OutputCache(PolicyName = "ExchangeRates")]
    public async Task<IActionResult> GetProductByNetId([FromQuery] Guid netId) {
        return Ok(SuccessResponseBody(await exchangeRateService.GetAllByCurrentCulture()));
    }
}
