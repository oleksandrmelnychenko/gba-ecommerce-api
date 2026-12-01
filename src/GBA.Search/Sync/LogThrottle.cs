using System;
using System.Threading;

namespace GBA.Search.Sync;

internal sealed class LogThrottle(TimeSpan interval) {
    private long _lastTicks;

    public bool ShouldLog(DateTime nowUtc) {
        long last = Interlocked.Read(ref _lastTicks);
        if (last != 0 && nowUtc.Ticks - last < interval.Ticks) return false;

        return Interlocked.CompareExchange(ref _lastTicks, nowUtc.Ticks, last) == last;
    }

    public void Reset() => Interlocked.Exchange(ref _lastTicks, 0);
}
