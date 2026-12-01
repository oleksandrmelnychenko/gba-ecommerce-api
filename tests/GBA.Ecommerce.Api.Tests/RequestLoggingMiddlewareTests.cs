using System.Reflection;
using GBA.Common.Middleware;
using GBA.Ecommerce.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace GBA.Ecommerce.Api.Tests;

public sealed class RequestLoggingMiddlewareTests {
    [Fact]
    public async Task ElasticsearchHealth_ServiceUnavailable_IsWarning() {
        MethodInfo action = typeof(ElasticsearchController).GetMethod(
            nameof(ElasticsearchController.HealthAsync))!;
        DefaultHttpContext context = CreateContext(
            StatusCodes.Status503ServiceUnavailable,
            action.GetCustomAttributes(inherit: true).ToArray());
        CollectingLogger<RequestLoggingMiddleware> logger = new();
        RequestLoggingMiddleware middleware = new(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context, logger);

        Assert.Contains(
            action.GetCustomAttributes(inherit: true),
            attribute => attribute is HealthCheckEndpointAttribute);
        Assert.Equal([LogLevel.Warning], logger.Levels);
    }

    [Theory]
    [InlineData(StatusCodes.Status503ServiceUnavailable, false)]
    [InlineData(StatusCodes.Status500InternalServerError, true)]
    public async Task UnexpectedServerFailure_RemainsError(
        int statusCode,
        bool markAsHealthCheck) {
        object[] metadata = markAsHealthCheck
            ? [new HealthCheckEndpointAttribute()]
            : [];
        DefaultHttpContext context = CreateContext(statusCode, metadata);
        CollectingLogger<RequestLoggingMiddleware> logger = new();
        RequestLoggingMiddleware middleware = new(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context, logger);

        Assert.Equal([LogLevel.Error], logger.Levels);
    }

    [Fact]
    public async Task Successful_health_check_is_logged_at_debug() {
        DefaultHttpContext context = CreateContext(
            StatusCodes.Status200OK,
            [new HealthCheckEndpointAttribute()]);
        CollectingLogger<RequestLoggingMiddleware> logger = new();
        RequestLoggingMiddleware middleware = new(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context, logger);

        Assert.Equal([LogLevel.Debug], logger.Levels);
    }

    [Theory]
    [InlineData(StatusCodes.Status200OK, LogLevel.Debug)]
    [InlineData(StatusCodes.Status503ServiceUnavailable, LogLevel.Error)]
    [InlineData(StatusCodes.Status500InternalServerError, LogLevel.Error)]
    public async Task Host_health_endpoint_is_quiet_only_when_it_succeeds(int statusCode, LogLevel expected) {
        DefaultHttpContext context = CreateContext(statusCode, [new LogSuccessAtDebugAttribute()]);
        CollectingLogger<RequestLoggingMiddleware> logger = new();
        RequestLoggingMiddleware middleware = new(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context, logger);

        Assert.Equal([expected], logger.Levels);
    }

    [Fact]
    public async Task Successful_ordinary_request_stays_at_information() {
        DefaultHttpContext context = CreateContext(StatusCodes.Status200OK, []);
        CollectingLogger<RequestLoggingMiddleware> logger = new();
        RequestLoggingMiddleware middleware = new(_ => Task.CompletedTask);

        await middleware.InvokeAsync(context, logger);

        Assert.Equal([LogLevel.Information], logger.Levels);
    }

    [Theory]
    [InlineData("172.19.0.1", "203.0.113.7, 10.0.0.2", "203.0.113.7")]
    [InlineData("127.0.0.1", "203.0.113.7", "203.0.113.7")]
    [InlineData("172.19.0.1", null, "172.19.0.1")]
    [InlineData("172.19.0.1", "not-an-address", "172.19.0.1")]
    [InlineData("198.51.100.9", "203.0.113.7", "198.51.100.9")]
    public async Task Request_log_carries_the_client_address_the_rate_limiter_derives(
        string peer,
        string? forwardedFor,
        string expected) {
        DefaultHttpContext context = CreateContext(StatusCodes.Status200OK, []);
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(peer);
        if (forwardedFor != null) context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        CollectingLogger<RequestLoggingMiddleware> logger = new();
        object? duringRequest = null;
        RequestLoggingMiddleware middleware = new(_ => {
            NLog.ScopeContext.TryGetProperty(RequestLoggingMiddleware.ClientIpProperty, out duringRequest);
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, logger);

        Assert.Equal(expected, duringRequest);
        Assert.Equal([expected], logger.ClientAddresses);
        Assert.Equal(expected, RequestClientAddress.Resolve(context));
        Assert.False(NLog.ScopeContext.TryGetProperty(RequestLoggingMiddleware.ClientIpProperty, out _));
    }

    [Fact]
    public void Structured_log_takes_the_request_address_from_the_request_scope() {
        string config = File.ReadAllText(Path.Combine(CheckoutSqlFixture.FindRepositoryRoot(), "src/GBA.Ecommerce/nlog.config"));

        Assert.Contains(
            "<attribute name=\"requestIp\" layout=\"${scopeproperty:item=ClientIp:whenEmpty=${aspnet-request-ip}}\" />",
            config,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Health_endpoint_is_marked_so_its_successful_probes_are_not_logged_at_information() {
        string startup = File.ReadAllText(Path.Combine(CheckoutSqlFixture.FindRepositoryRoot(), "src/GBA.Ecommerce/Startup.cs"));

        Assert.Contains("}).AllowAnonymous().WithMetadata(new LogSuccessAtDebugAttribute());", startup, StringComparison.Ordinal);
        Assert.DoesNotContain("WithMetadata(new HealthCheckEndpointAttribute())", startup, StringComparison.Ordinal);
    }

    private static DefaultHttpContext CreateContext(
        int statusCode,
        object[] endpointMetadata) {
        DefaultHttpContext context = new();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = "/api/v1/uk/elasticsearch/health";
        context.Response.StatusCode = statusCode;
        context.SetEndpoint(new Endpoint(
            null,
            new EndpointMetadataCollection(endpointMetadata),
            "test endpoint"));
        return context;
    }

    private sealed class CollectingLogger<T> : ILogger<T> {
        public List<LogLevel> Levels { get; } = [];
        public List<object?> ClientAddresses { get; } = [];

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
            NLog.ScopeContext.TryGetProperty("ClientIp", out object? clientAddress);
            ClientAddresses.Add(clientAddress);
        }
    }

    private sealed class NullScope : IDisposable {
        public static readonly NullScope Instance = new();

        public void Dispose() {
        }
    }
}
