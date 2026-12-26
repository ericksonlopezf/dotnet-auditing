// Copyright © Erickson Lopez. MIT License.
using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EricksonLopez.Auditing.MySql;

/// <summary>Provides extension methods for registering MySQL and MariaDB audit persistence services.</summary>
public static class MySqlAuditExtensions
{
    /// <summary>Registers <see cref="MySqlAuditStore"/> as the audit storage provider in the service collection.</summary>
    /// <param name="builder">The audit builder instance being configured.</param>
    /// <param name="configure">A delegate to configure MySQL audit store options.</param>
    /// <returns>The <see cref="IAuditBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <example>
    /// <code>
    /// services.AddAuditing()
    ///         .UseMySql(options =>
    ///         {
    ///             options.ConnectionFactory = () => new MySqlConnection(connectionString);
    ///         });
    /// </code>
    /// </example>
    public static IAuditBuilder UseMySql(
        this IAuditBuilder builder,
        Action<MySqlAuditStoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var optionsBuilder = new MySqlAuditStoreOptionsBuilder();
        configure(optionsBuilder.Options);

        builder.Services.AddSingleton(optionsBuilder.Options);

        var returned = builder.UseStore<MySqlAuditStore>();
        if (returned is null || !HasStoreRegistration(builder.Services))
        {
            builder.Services.AddSingleton<IAuditStore, MySqlAuditStore>();
        }

        builder.Services.TryAddSingleton<IAuditRecordWriter>(sp => sp.GetRequiredService<IAuditStore>());
        builder.Services.TryAddSingleton<ITransactionalAuditStore>(sp => (ITransactionalAuditStore)sp.GetRequiredService<IAuditStore>());
        builder.Services.AddSingleton<MySqlAuditIntegrityVerifier>();
        builder.Services.TryAddSingleton<IAuditIntegrityVerifier>(sp => sp.GetRequiredService<MySqlAuditIntegrityVerifier>());

        return builder;
    }

    private static bool HasStoreRegistration(IServiceCollection services)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            var d = services[i];
            if (d.ServiceType == typeof(IAuditStore) &&
                (d.ImplementationType == typeof(MySqlAuditStore) || d.ImplementationFactory is not null))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class MySqlAuditStoreOptionsBuilder
    {
        public MySqlAuditStoreOptions Options { get; } = new()
        {
            ConnectionFactory = () => throw new InvalidOperationException(
                "MySqlAuditStoreOptions.ConnectionFactory must be configured. " +
                "Call UseMySql(options => options.ConnectionFactory = () => new MySqlConnection(...)).")
        };
    }
}
