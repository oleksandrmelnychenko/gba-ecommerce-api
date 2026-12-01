using System;
using System.Threading;
using System.Threading.Tasks;
using GBA.Common.Search;
using GBA.Search.Sync;
using GBA.Services.Services.Products;
using Microsoft.AspNetCore.OutputCaching;

namespace GBA.Ecommerce.Background;

public sealed class OutputCacheSearchInvalidator(
    IOutputCacheStore outputCacheStore,
    IPriceCacheService priceCacheService) : ISearchCacheInvalidator, ISearchPriceCacheInvalidator {

    public async ValueTask InvalidateProductsAsync(CancellationToken cancellationToken) {
        await outputCacheStore.EvictByTagAsync("products", cancellationToken);
    }

    public ValueTask InvalidatePricesAsync(CancellationToken cancellationToken) {
        priceCacheService.InvalidateAll();
        return ValueTask.CompletedTask;
    }
}
