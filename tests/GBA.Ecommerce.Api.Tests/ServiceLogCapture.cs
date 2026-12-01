using NLog;
using NLog.Config;
using NLog.Targets;

namespace GBA.Ecommerce.Api.Tests;

internal sealed class ServiceLogCapture : IDisposable {
    private readonly LoggingConfiguration? _previous;
    private readonly MemoryTarget _target;

    private ServiceLogCapture(string loggerName) {
        _previous = LogManager.Configuration;
        _target = new MemoryTarget($"capture-{Guid.NewGuid():N}") { Layout = "${level}|${message}" };

        LoggingConfiguration configuration = new();
        configuration.AddRule(LogLevel.Debug, LogLevel.Fatal, _target, loggerName);
        LogManager.Configuration = configuration;
    }

    public IReadOnlyList<string> Lines => _target.Logs.ToList();

    public static ServiceLogCapture For<T>() {
        return new ServiceLogCapture(typeof(T).FullName!);
    }

    public void Dispose() {
        LogManager.Configuration = _previous;
    }
}
