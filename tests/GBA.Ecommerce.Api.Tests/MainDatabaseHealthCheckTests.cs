using System.Data;
using System.Data.Common;
using System.Diagnostics;
using GBA.Domain.DbConnectionFactory.Contracts;
using GBA.Ecommerce.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Moq;

namespace GBA.Ecommerce.Api.Tests;

public sealed class MainDatabaseHealthCheckTests {
    [Fact]
    public async Task Successful_database_probe_reports_healthy() {
        MainDatabaseHealthCheck healthCheck = new(_ => Task.CompletedTask);

        HealthCheckResult result = await healthCheck.CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task Unresponsive_database_probe_honors_timeout_and_reports_unhealthy() {
        TaskCompletionSource blockedProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MainDatabaseHealthCheck healthCheck = new(_ => blockedProbe.Task);
        using CancellationTokenSource timeout = new(TimeSpan.FromMilliseconds(50));
        Stopwatch stopwatch = Stopwatch.StartNew();

        try {
            HealthCheckResult result = await healthCheck.CheckHealthAsync(
                new HealthCheckContext(),
                timeout.Token);

            Assert.Equal(HealthStatus.Unhealthy, result.Status);
            Assert.Equal("Main database connection timed out.", result.Description);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
        } finally {
            blockedProbe.TrySetResult();
        }
    }

    [Fact]
    public async Task The_probe_runs_a_short_query_on_a_connection_from_the_shop_connection_factory() {
        ProbeConnection connection = new();
        Mock<IDbConnectionFactory> factory = new();
        factory.Setup(candidate => candidate.NewSqlConnection()).Returns(connection);

        HealthCheckResult result = await new MainDatabaseHealthCheck(factory.Object)
            .CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.True(connection.Opened);
        ProbeCommand command = Assert.Single(connection.Commands);
        Assert.Equal("SELECT 1;", command.CommandText);
        Assert.InRange(command.CommandTimeout, 1, (int)MainDatabaseHealthCheck.ProbeTimeout.TotalSeconds);
        factory.Verify(candidate => candidate.NewSqlConnection(), Times.Once);
    }

    [Fact]
    public async Task A_database_that_accepts_the_connection_but_fails_the_query_is_unhealthy() {
        ProbeConnection connection = new() { QueryFailure = new InvalidOperationException("statement failed") };
        Mock<IDbConnectionFactory> factory = new();
        factory.Setup(candidate => candidate.NewSqlConnection()).Returns(connection);

        HealthCheckResult result = await new MainDatabaseHealthCheck(factory.Object)
            .CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Same(connection.QueryFailure, result.Exception);
    }

    [Fact]
    public async Task The_registered_check_is_named_db_main_and_asks_the_shop_connection_factory() {
        ProbeConnection connection = new();
        Mock<IDbConnectionFactory> factory = new();
        factory.Setup(candidate => candidate.NewSqlConnection()).Returns(connection);
        ServiceCollection services = new();
        services.AddScoped(_ => factory.Object);
        await using ServiceProvider provider = services.BuildServiceProvider();
        HealthCheckRegistration registration = MainDatabaseHealthCheck.Registration();

        HealthCheckResult result = await registration.Factory(provider)
            .CheckHealthAsync(new HealthCheckContext { Registration = registration });

        Assert.Equal("db-main", registration.Name);
        Assert.Equal(HealthStatus.Unhealthy, registration.FailureStatus);
        Assert.Equal(MainDatabaseHealthCheck.ProbeTimeout, registration.Timeout);
        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Single(connection.Commands);
    }

    private sealed class ProbeConnection : DbConnection {
        private ConnectionState _state = ConnectionState.Closed;

        public List<ProbeCommand> Commands { get; } = new();

        public Exception? QueryFailure { get; init; }

        public bool Opened { get; private set; }

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = string.Empty;

        public override string Database => "probe";

        public override string DataSource => "probe";

        public override string ServerVersion => "0";

        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) { }

        public override void Close() {
            _state = ConnectionState.Closed;
        }

        public override void Open() {
            Opened = true;
            _state = ConnectionState.Open;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) {
            throw new NotSupportedException();
        }

        protected override DbCommand CreateDbCommand() {
            ProbeCommand command = new(QueryFailure);
            Commands.Add(command);
            return command;
        }
    }

    private sealed class ProbeCommand(Exception? failure) : DbCommand {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get; set; } = string.Empty;

        public override int CommandTimeout { get; set; } = 30;

        public override CommandType CommandType { get; set; }

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; }

        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }

        public override int ExecuteNonQuery() {
            return (int)(ExecuteScalar() ?? 0);
        }

        public override object? ExecuteScalar() {
            if (failure != null) throw failure;
            return 1;
        }

        public override void Prepare() { }

        protected override DbParameter CreateDbParameter() {
            throw new NotSupportedException();
        }

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) {
            throw new NotSupportedException();
        }
    }
}

[Collection(CheckoutSqlCollection.Name)]
public sealed class MainDatabaseHealthCheckSqlTests(CheckoutSqlFixture fixture) {
    [Fact]
    public async Task A_reachable_database_is_healthy_through_the_shop_connection_factory() {
        if (!fixture.IsConfigured) return;

        HealthCheckResult result = await new MainDatabaseHealthCheck(fixture.ConnectionFactory)
            .CheckHealthAsync(new HealthCheckContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }
}
