using System.Data.Common;
using GBA.Ecommerce.Background;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace GBA.Ecommerce.Api.Tests;

public sealed class RetailPricingContextMonitorTests {
    [Fact]
    public void First_database_failure_is_recoverable_warning() {
        CollectingLogger<RetailPricingContextMonitor> logger = new();

        RetailPricingContextMonitor.LogDatabaseFailure(
            logger,
            new TestDbException(),
            consecutiveFailure: 1);

        Assert.Equal([LogLevel.Warning], logger.Levels);
    }

    [Fact]
    public void Persistent_database_failure_escalates_to_error() {
        CollectingLogger<RetailPricingContextMonitor> logger = new();

        RetailPricingContextMonitor.LogDatabaseFailure(
            logger,
            new TestDbException(),
            RetailPricingContextMonitor.PersistentDatabaseFailureThreshold);

        Assert.Equal([LogLevel.Error], logger.Levels);
    }

    [Fact]
    public void Poll_interval_defaults_to_fifteen_seconds() {
        Assert.Equal(TimeSpan.FromSeconds(15), RetailPricingContextMonitor.ResolvePollInterval(Configuration(null)));
    }

    [Theory]
    [InlineData("3", 3)]
    [InlineData("60", 60)]
    public void Poll_interval_can_be_configured(string configured, int expectedSeconds) {
        Assert.Equal(
            TimeSpan.FromSeconds(expectedSeconds),
            RetailPricingContextMonitor.ResolvePollInterval(Configuration(configured)));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    [InlineData("")]
    public void Unusable_poll_interval_falls_back_to_the_default(string configured) {
        Assert.Equal(TimeSpan.FromSeconds(15), RetailPricingContextMonitor.ResolvePollInterval(Configuration(configured)));
    }

    [Fact]
    public void Shipped_settings_document_the_poll_interval() {
        IConfiguration shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(CheckoutSqlFixture.FindRepositoryRoot(), "src/GBA.Ecommerce/appsettings.json"))
            .Build();

        Assert.Equal("15", shipped[RetailPricingContextMonitor.PollIntervalSetting]);
    }

    private static IConfiguration Configuration(string? pollIntervalSeconds) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> {
                [RetailPricingContextMonitor.PollIntervalSetting] = pollIntervalSeconds
            })
            .Build();

    private sealed class TestDbException : DbException;

    private sealed class CollectingLogger<T> : ILogger<T> {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) {
            Levels.Add(logLevel);
        }
    }

    private sealed class NullScope : IDisposable {
        public static readonly NullScope Instance = new();

        public void Dispose() {
        }
    }
}
