using System.Threading;
using System.Threading.Tasks;

namespace GBA.Search.Sync;

public interface ISearchPriceCacheInvalidator {
    ValueTask InvalidatePricesAsync(CancellationToken cancellationToken);
}

public sealed class NoOpSearchPriceCacheInvalidator : ISearchPriceCacheInvalidator {
    public ValueTask InvalidatePricesAsync(CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }
}
