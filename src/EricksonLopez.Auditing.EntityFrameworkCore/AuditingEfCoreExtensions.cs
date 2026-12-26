// Copyright © Erickson Lopez. MIT License.
using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EricksonLopez.Auditing.EntityFrameworkCore;

/// <summary>Provides extension methods for registering Entity Framework Core audit persistence services.</summary>
public static class AuditingEfCoreExtensions
{
    /// <summary>Registers <see cref="EfCoreAuditStore"/> as the singleton audit storage provider on <see cref="IAuditBuilder"/> using <see cref="IDbContextFactory{TContext}"/> and applies configured decorators.</summary>
    /// <param name="builder">The audit builder instance being configured.</param>
    /// <param name="configureDbContext">A delegate to configure the <see cref="DbContextOptionsBuilder"/> for the audit database context.</param>
    /// <returns>The <see cref="IAuditBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="configureDbContext"/> is <see langword="null"/>.</exception>
    public static IAuditBuilder UseEntityFrameworkCore(
        this IAuditBuilder builder,
        Action<DbContextOptionsBuilder> configureDbContext)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configureDbContext);

        builder.Services.AddDbContextFactory<AuditDbContext>(configureDbContext);
        builder.UseStore<EfCoreAuditStore>();
        builder.Services.Replace(ServiceDescriptor.Singleton<IAuditRecordWriter>(
            sp => sp.GetRequiredService<IAuditStore>()));
        builder.Services.AddSingleton<EfCoreAuditIntegrityVerifier>();
        builder.Services.TryAddSingleton<IAuditIntegrityVerifier>(
            sp => sp.GetRequiredService<EfCoreAuditIntegrityVerifier>());

        return builder;
    }

    /// <summary>Registers <see cref="EfCoreAuditStore"/> as the singleton audit storage provider in the service collection.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="configureDbContext">A delegate to configure the <see cref="DbContextOptionsBuilder"/> for the audit database context.</param>
    /// <returns>The configured <see cref="IServiceCollection"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or <paramref name="configureDbContext"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddEntityFrameworkCoreAuditStore(
        this IServiceCollection services,
        Action<DbContextOptionsBuilder> configureDbContext)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configureDbContext);

        services.AddDbContextFactory<AuditDbContext>(configureDbContext);
        services.TryAddSingleton<IAuditStore, EfCoreAuditStore>();
        services.TryAddSingleton<IAuditRecordWriter>(sp => sp.GetRequiredService<IAuditStore>());
        services.AddSingleton<EfCoreAuditIntegrityVerifier>();
        services.TryAddSingleton<IAuditIntegrityVerifier>(
            sp => sp.GetRequiredService<EfCoreAuditIntegrityVerifier>());

        return services;
    }
}
