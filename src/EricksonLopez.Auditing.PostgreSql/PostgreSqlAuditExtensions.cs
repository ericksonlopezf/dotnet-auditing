// Copyright © Erickson Lopez. MIT License.
using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EricksonLopez.Auditing.PostgreSql;

/// <summary>Provides extension methods for registering PostgreSQL audit persistence services.</summary>
public static class PostgreSqlAuditExtensions
{
    /// <summary>Registers <see cref="PostgreSqlAuditStore"/> as the audit storage provider in the service collection.</summary>
    /// <param name="builder">The audit builder instance being configured.</param>
    /// <param name="configure">A delegate to configure PostgreSQL audit store options.</param>
    /// <returns>The <see cref="IAuditBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <example>
    /// <code>
    /// services.AddAuditing()
    ///         .UsePostgreSql(options =>
    ///         {
    ///             options.ConnectionFactory = () => new NpgsqlConnection(connectionString);
    ///         });
    /// </code>
    /// </example>
    public static IAuditBuilder UsePostgreSql(
        this IAuditBuilder builder,
        Action<PostgreSqlAuditStoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var optionsBuilder = new PostgreSqlAuditStoreOptionsBuilder();
        configure(optionsBuilder.Options);

        builder.Services.AddSingleton(optionsBuilder.Options);

        var returned = builder.UseStore<PostgreSqlAuditStore>();
        if (returned is null || !HasStoreRegistration(builder.Services))
        {
            builder.Services.AddSingleton<IAuditStore, PostgreSqlAuditStore>();
        }

        builder.Services.TryAddSingleton<IAuditRecordWriter>(sp => sp.GetRequiredService<IAuditStore>());
        builder.Services.TryAddSingleton<ITransactionalAuditStore>(sp => (ITransactionalAuditStore)sp.GetRequiredService<IAuditStore>());
        builder.Services.TryAddSingleton<PostgreSqlAuditLogWriter>();
        builder.Services.AddSingleton<PostgreSqlAuditIntegrityVerifier>();
        builder.Services.TryAddSingleton<IAuditIntegrityVerifier>(sp => sp.GetRequiredService<PostgreSqlAuditIntegrityVerifier>());

        return builder;
    }

    private static bool HasStoreRegistration(IServiceCollection services)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            var d = services[i];
            if (d.ServiceType == typeof(IAuditStore) &&
                (d.ImplementationType == typeof(PostgreSqlAuditStore) || d.ImplementationFactory is not null))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class PostgreSqlAuditStoreOptionsBuilder
    {
        public PostgreSqlAuditStoreOptions Options { get; } = new()
        {
            ConnectionFactory = () => throw new InvalidOperationException(
                "PostgreSqlAuditStoreOptions.ConnectionFactory must be configured. " +
                "Call UsePostgreSql(options => options.ConnectionFactory = () => new NpgsqlConnection(...)).")
        };
    }
}
