// Copyright © Erickson Lopez. MIT License.
using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EricksonLopez.Auditing.Outbox;

/// <summary>Provides extension methods for registering the Outbox audit store with <see cref="IAuditBuilder"/>.</summary>
public static class OutboxAuditExtensions
{
    /// <summary>Configures the audit pipeline to use the transactional outbox pattern and applies configured decorators.</summary>
    /// <param name="builder">The audit builder being configured.</param>
    /// <returns>The <see cref="IAuditBuilder"/> for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IAuditBuilder UseOutbox(this IAuditBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        bool hadStore = HasOutboxRegistration(builder.Services);
        var returned = builder.UseStore<OutboxAuditStore>();

        if (returned is null || (!hadStore && !HasOutboxRegistration(builder.Services)))
        {
            builder.Services.AddSingleton<IAuditStore, OutboxAuditStore>();
        }

        builder.Services.TryAddSingleton<IAuditRecordWriter>(sp => sp.GetRequiredService<IAuditStore>());
        return builder;
    }

    private static bool HasOutboxRegistration(IServiceCollection services)
    {
        for (int i = services.Count - 1; i >= 0; i--)
        {
            var d = services[i];
            if (d.ServiceType == typeof(IAuditStore) &&
                (d.ImplementationType == typeof(OutboxAuditStore) || d.ImplementationFactory is not null))
            {
                return true;
            }
        }
        return false;
    }
}
