// Copyright © Erickson Lopez. MIT License.
using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;

namespace EricksonLopez.Auditing.MongoDb;

/// <summary>Provides extension methods for registering MongoDB audit persistence services.</summary>
public static class AuditingMongoDbExtensions
{
    /// <summary>Registers <see cref="MongoAuditStore"/> as the singleton audit storage provider on <see cref="IAuditBuilder"/> and applies configured decorators.</summary>
    /// <param name="builder">The audit builder instance being configured.</param>
    /// <param name="databaseFactory">A factory function that resolves the target <see cref="IMongoDatabase"/> instance.</param>
    /// <param name="configure">An optional delegate to configure MongoDB audit store options.</param>
    /// <returns>The <see cref="IAuditBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="databaseFactory"/> is <see langword="null"/>.</exception>
    public static IAuditBuilder UseMongoDb(
        this IAuditBuilder builder,
        Func<IServiceProvider, IMongoDatabase> databaseFactory,
        Action<MongoAuditStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(databaseFactory);

        var options = new MongoAuditStoreOptions();
        configure?.Invoke(options);

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(new MongoAuditDatabaseProvider(databaseFactory));
        builder.UseStore<MongoAuditStore>();
        builder.Services.Replace(ServiceDescriptor.Singleton<IAuditRecordWriter>(
            sp => sp.GetRequiredService<IAuditStore>()));
        builder.Services.AddSingleton(sp =>
            new MongoAuditIntegrityVerifier(databaseFactory(sp), options, sp.GetRequiredService<HmacAuditIntegrityService>()));
        builder.Services.TryAddSingleton<IAuditIntegrityVerifier>(
            sp => sp.GetRequiredService<MongoAuditIntegrityVerifier>());

        return builder;
    }

    /// <summary>Registers <see cref="MongoAuditStore"/> as the singleton audit storage provider in the service collection.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="databaseFactory">A factory function that resolves the target <see cref="IMongoDatabase"/> instance.</param>
    /// <param name="configure">An optional delegate to configure MongoDB audit store options.</param>
    /// <returns>The configured <see cref="IServiceCollection"/> instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or <paramref name="databaseFactory"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddMongoDbAuditStore(
        this IServiceCollection services,
        Func<IServiceProvider, IMongoDatabase> databaseFactory,
        Action<MongoAuditStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(databaseFactory);

        var options = new MongoAuditStoreOptions();
        configure?.Invoke(options);

        services.AddSingleton(options);
        services.AddSingleton(new MongoAuditDatabaseProvider(databaseFactory));
        services.TryAddSingleton<IAuditStore>(sp =>
            new MongoAuditStore(databaseFactory(sp), options, sp.GetService<IAuditSensitivityPipeline>()));
        services.TryAddSingleton<IAuditRecordWriter>(sp => sp.GetRequiredService<IAuditStore>());
        services.AddSingleton(sp =>
            new MongoAuditIntegrityVerifier(databaseFactory(sp), options, sp.GetRequiredService<HmacAuditIntegrityService>()));
        services.TryAddSingleton<IAuditIntegrityVerifier>(
            sp => sp.GetRequiredService<MongoAuditIntegrityVerifier>());

        return services;
    }
}
