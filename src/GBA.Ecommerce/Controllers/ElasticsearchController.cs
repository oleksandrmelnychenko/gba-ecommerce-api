using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using GBA.Common.ResponseBuilder.Contracts;
using GBA.Common.WebApi;
using GBA.Common.WebApi.RoutingConfiguration.Maps;
using GBA.Search.Elasticsearch;
using GBA.Search.Models;
using GBA.Search.Services;
using GBA.Search.Sync;
using GBA.Common.IdentityConfiguration.Policies;
using GBA.Common.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace GBA.Ecommerce.Controllers;

[AssignControllerRoute(WebApiEnvironmnet.Current, WebApiVersion.ApiVersion1, "elasticsearch")]
public sealed class ElasticsearchController(
    IElasticsearchSyncService syncService,
    IElasticsearchProductSearchService searchService,
    SearchSyncHealthProbe searchSyncHealthProbe,
    IResponseFactory responseFactory) : WebApiControllerBase(responseFactory) {
    private const int _defaultSearchLimit = 20;
    private const int _maxSearchLimit = 100;
    private const int _maxSearchOffset = 5000;
    private const string _searchRetryAfterSeconds = "5";

    [HttpGet]
    [Route("health")]
    [AllowAnonymous]
    [HealthCheckEndpoint]
    public async Task<IActionResult> HealthAsync(CancellationToken ct) {
        SearchSyncHealthSnapshot snapshot =
            await searchSyncHealthProbe.GetSnapshotAsync(ct);
        object body = new {
            healthy = snapshot.Healthy,
            indexExists = snapshot.IndexExists,
            ready = snapshot.Ready,
            lastSyncUtc = snapshot.LastSyncUtc,
            lagSeconds = snapshot.LagSeconds,
            stale = snapshot.Stale,
            error = snapshot.Error,
            retailConfigurationMissing = snapshot.RetailConfigurationMissing,
            warning = snapshot.Warning
        };
        return snapshot.Ready
            ? Ok(SuccessResponseBody(body))
            : ServiceUnavailableResponse(
                snapshot.Error ?? "Elasticsearch product index is unavailable.",
                body);
    }

    [HttpPost]
    [Route("sync/full")]
    [Authorize(Policy = DefaultPolicies.ShopSearchSyncPolicy)]
    public async Task<IActionResult> FullSyncAsync(CancellationToken ct) {
        SyncResult result = await syncService.FullRebuildAsync(ct);
        return result.Success
            ? Ok(SuccessResponseBody(result))
            : ServiceUnavailableResponse(
                "Elasticsearch full synchronization failed.",
                result);
    }

    [HttpPost]
    [Route("sync/incremental")]
    [Authorize(Policy = DefaultPolicies.ShopSearchSyncPolicy)]
    public async Task<IActionResult> IncrementalSyncAsync(CancellationToken ct) {
        SyncResult result = await syncService.IncrementalSyncAsync(ct);
        return result.Success
            ? Ok(SuccessResponseBody(result))
            : ServiceUnavailableResponse(
                "Elasticsearch incremental synchronization failed.",
                result);
    }

    [HttpGet]
    [Route("search")]
    [AllowAnonymous]
    [EnableRateLimiting("search")]
    public async Task<IActionResult> SearchAsync(
        [FromQuery] string query,
        [FromQuery] int limit = 20,
        [FromQuery] int offset = 0,
        CancellationToken ct = default) {

        if (offset > _maxSearchOffset) {
            return Ok(SuccessResponseBody(ProductSearchResult.Empty));
        }

        string locale = RouteData.Values["culture"]?.ToString() ?? "uk";
        int esLimit = limit <= 0 ? _defaultSearchLimit : Math.Min(limit, _maxSearchLimit);
        try {
            ProductSearchResult result = await searchService.SearchAsync(query, locale, esLimit, Math.Max(offset, 0), ct);
            return Ok(SuccessResponseBody(result));
        } catch (SearchBackendUnavailableException) {
            return SearchUnavailableResponse();
        }
    }

    [HttpGet]
    [Route("search/debug")]
    [Authorize(Policy = DefaultPolicies.ShopAdministrativePolicy)]
    public async Task<IActionResult> SearchDebugAsync(
        [FromQuery] string query,
        [FromQuery] int limit = 20,
        [FromQuery] int offset = 0,
        CancellationToken ct = default) {

        string locale = RouteData.Values["culture"]?.ToString() ?? "uk";
        int esLimit = limit <= 0 ? _defaultSearchLimit : Math.Min(limit, _maxSearchLimit);
        int esOffset = Math.Clamp(offset, 0, _maxSearchOffset);
        try {
            ElasticsearchDebugResult result = await searchService.SearchDebugAsync(query, locale, esLimit, esOffset, ct);
            return Ok(SuccessResponseBody(result));
        } catch (SearchBackendUnavailableException) {
            return SearchUnavailableResponse();
        }
    }

    private IActionResult SearchUnavailableResponse() {
        Response.Headers.RetryAfter = _searchRetryAfterSeconds;
        return StatusCode(
            StatusCodes.Status503ServiceUnavailable,
            ErrorResponseBody("Search is temporarily unavailable.", HttpStatusCode.ServiceUnavailable));
    }

    private IActionResult ServiceUnavailableResponse(
        string message,
        object body) {
        IWebResponse response = ErrorResponseBody(
            message,
            HttpStatusCode.ServiceUnavailable);
        response.Body = body;
        return StatusCode(StatusCodes.Status503ServiceUnavailable, response);
    }
}
