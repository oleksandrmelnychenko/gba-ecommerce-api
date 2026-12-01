using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using GBA.Domain.DbConnectionFactory.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace GBA.Ecommerce.HealthChecks;

internal sealed class MainDatabaseHealthCheck : IHealthCheck {
    internal const string Name = "db-main";

    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<CancellationToken, Task> _probe;

    internal MainDatabaseHealthCheck(IDbConnectionFactory connectionFactory)
        : this(cancellationToken => QueryAsync(connectionFactory, cancellationToken)) { }

    internal MainDatabaseHealthCheck(Func<CancellationToken, Task> probe) {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
    }

    internal static HealthCheckRegistration Registration() {
        return new HealthCheckRegistration(
            Name,
            provider => new MainDatabaseHealthCheck(provider.GetRequiredService<IDbConnectionFactory>()),
            HealthStatus.Unhealthy,
            Array.Empty<string>(),
            ProbeTimeout);
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default) {
        try {
            await _probe(cancellationToken).WaitAsync(cancellationToken);
            return HealthCheckResult.Healthy();
        } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
            return HealthCheckResult.Unhealthy("Main database connection timed out.");
        } catch (Exception ex) {
            return HealthCheckResult.Unhealthy("Main database connection failed.", ex);
        }
    }

    private static async Task QueryAsync(
        IDbConnectionFactory connectionFactory,
        CancellationToken cancellationToken) {
        using IDbConnection connection = connectionFactory.NewSqlConnection();
        DbConnection database = (DbConnection)connection;

        await database.OpenAsync(cancellationToken);

        await using DbCommand command = database.CreateCommand();
        command.CommandText = "SELECT 1;";
        command.CommandTimeout = (int)ProbeTimeout.TotalSeconds;

        await command.ExecuteScalarAsync(cancellationToken);
    }
}
