// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EricksonLopez.Auditing;

/// <summary>Provides extension methods for registering core auditing services into an <see cref="IServiceCollection"/>.</summary>
public static class AuditingServiceCollectionExtensions
{
    /// <summary>Adds core auditing services, configuration, pipeline, entity stamper, and default providers to the service collection.</summary>
    /// <param name="services">The service collection to register into.</param>
    /// <param name="configure">An optional action to configure auditing policies.</param>
    /// <returns>An <see cref="IAuditBuilder"/> instance for configuring storage and providers.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IAuditBuilder AddAuditing(this IServiceCollection services, Action<AuditConfiguration>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var config = new AuditConfiguration();
        configure?.Invoke(config);

        services.AddSingleton(config);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAuditTimeProvider, SystemTimeProviderAuditAdapter>();
        services.AddSingleton<IAuditSensitivityPipeline, AuditSensitivityPipeline>();
        services.AddSingleton<AuditSensitivityPipeline>(sp => (AuditSensitivityPipeline)sp.GetRequiredService<IAuditSensitivityPipeline>());
        services.AddSingleton<IAuditActorProvider>(SystemAuditActorProvider.Instance);
        services.TryAddSingleton<IEntityAuditStamper, EntityAuditStamper>();
        services.TryAddSingleton<IAuditRecordWriter>(sp => sp.GetRequiredService<IAuditStore>());
        services.AddScoped(typeof(IAuditLogger<>), typeof(AuditLogger<>));

        return new AuditBuilder(services);
    }

    /// <summary>
    /// Decorates the registered <see cref="IAuditStore"/> with a high-throughput asynchronous batching buffer (<see cref="BufferedAuditStoreDecorator"/>).
    /// </summary>
    /// <param name="builder">The audit builder being configured.</param>
    /// <param name="configure">An optional configuration delegate to customize buffer capacity, batch size, and flush interval.</param>
    /// <returns>The <see cref="IAuditBuilder"/> instance for fluent method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IAuditBuilder EnableBuffering(this IAuditBuilder builder, Action<BufferedAuditStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var options = new BufferedAuditStoreOptions();
        configure?.Invoke(options);

        for (int i = builder.Services.Count - 1; i >= 0; i--)
        {
            if (builder.Services[i].ServiceType == typeof(BufferedAuditStoreOptions))
            {
                builder.Services.RemoveAt(i);
            }
        }
        builder.Services.AddSingleton(options);

        AuditBuilderHelper.ApplyDecorators(builder);
        return builder;
    }

    /// <summary>
    /// Applies any pending decorators (HMAC integrity verification, security alerting, high-throughput buffering) to the registered audit store.
    /// </summary>
    /// <param name="builder">The audit builder being configured.</param>
    /// <returns>The <see cref="IAuditBuilder"/> instance for fluent method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IAuditBuilder ApplyDecorators(this IAuditBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        AuditBuilderHelper.ApplyDecorators(builder);
        return builder;
    }

    /// <summary>
    /// Enables real-time security alerting via <see cref="SecurityAlertAuditStoreDecorator"/> for <c>GENESIS</c>, <c>BreakGlass</c>, <c>BOOTSTRAP</c> plane, and delegated support impersonation records.
    /// </summary>
    /// <param name="builder">The audit builder being configured.</param>
    /// <returns>The <see cref="IAuditBuilder"/> instance for fluent method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IAuditBuilder EnableSecurityAlerts(this IAuditBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        for (int i = builder.Services.Count - 1; i >= 0; i--)
        {
            if (builder.Services[i].ServiceType == typeof(AuditConfiguration) &&
                builder.Services[i].ImplementationInstance is AuditConfiguration config)
            {
                config.EnableSecurityAlerts = true;
                break;
            }
        }

        AuditBuilderHelper.ApplyDecorators(builder);
        return builder;
    }

    /// <summary>
    /// Registers an <see cref="IAuditSecurityAlertSink"/> implementation and automatically enables real-time security alerting.
    /// </summary>
    /// <typeparam name="TSink">The security alert sink implementation type.</typeparam>
    /// <param name="builder">The audit builder being configured.</param>
    /// <returns>The <see cref="IAuditBuilder"/> instance for fluent method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IAuditBuilder AddSecurityAlertSink<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TSink>(this IAuditBuilder builder)
        where TSink : class, IAuditSecurityAlertSink
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton<IAuditSecurityAlertSink, TSink>();
        return builder.EnableSecurityAlerts();
    }
}
