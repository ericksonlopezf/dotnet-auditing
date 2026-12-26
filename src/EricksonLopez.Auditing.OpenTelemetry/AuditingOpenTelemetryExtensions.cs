// Copyright © Erickson Lopez. MIT License.
using System;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace EricksonLopez.Auditing.OpenTelemetry;

/// <summary>Provides extension methods for enriching OpenTelemetry activities with audit metadata.</summary>
public static class AuditingOpenTelemetryExtensions
{
    /// <summary>Enriches the current ambient <see cref="Activity"/> with semantic tags from the specified audit record.</summary>
    /// <param name="record">The audit record containing context to populate onto the active activity.</param>
    public static void EnrichCurrentActivity(this AuditRecord record)
    {
        if (record is null)
            return;

        var activity = Activity.Current;
        if (activity is null)
            return;

        activity.SetTag(AuditActivitySource.Tags.TenantId, record.Context.TenantId.Value);
        activity.SetTag(AuditActivitySource.Tags.ActionCode, record.Action.Code);
        activity.SetTag(AuditActivitySource.Tags.ResourceType, record.Resource.Type);
        activity.SetTag(AuditActivitySource.Tags.ResourceId, record.Resource.Id);
        activity.SetTag(AuditActivitySource.Tags.ActorId, record.Actor.Id);
        activity.SetTag(AuditActivitySource.Tags.ActorType, Enum.IsDefined(record.Actor.Type) ? record.Actor.Type.ToString() : "Unknown");
        activity.SetTag(AuditActivitySource.Tags.Outcome, OpenTelemetryAuditStoreDecorator.SafeOutcomeString(record.Outcome));
        activity.SetTag(AuditActivitySource.Tags.RecordId, record.Id.ToString());

        if (record.Context.ExecutionPlane != AuditExecutionPlane.Unspecified)
        {
            activity.SetTag(
                AuditActivitySource.Tags.ExecutionPlane,
                OpenTelemetryAuditStoreDecorator.SafeToWireCode(record.Context.ExecutionPlane));
        }

        if (!string.IsNullOrWhiteSpace(record.Context.OrganizationId))
        {
            activity.SetTag(AuditActivitySource.Tags.OrganizationId, record.Context.OrganizationId);
        }

        if (record.SecurityClassification != AuditSecurityClassification.Standard)
        {
            activity.SetTag(
                AuditActivitySource.Tags.SecurityClassification,
                OpenTelemetryAuditStoreDecorator.SafeClassificationString(record.SecurityClassification));
        }

        if (record.Impersonation is { } imp)
        {
            activity.SetTag(AuditActivitySource.Tags.ImpersonatorId, imp.ImpersonatorId);
            if (!string.IsNullOrWhiteSpace(imp.TicketReference))
            {
                activity.SetTag(AuditActivitySource.Tags.ImpersonationTicket, imp.TicketReference);
            }

            if (!string.IsNullOrWhiteSpace(imp.SessionId))
            {
                activity.SetTag(AuditActivitySource.Tags.ImpersonationSessionId, imp.SessionId);
            }
        }
    }

    /// <summary>
    /// Adds OpenTelemetry metrics and tracing instrumentation decorators for registered audit store and integrity verifier services.
    /// </summary>
    /// <param name="builder">The audit builder being configured.</param>
    /// <returns>The audit builder instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IAuditBuilder AddOpenTelemetryInstrumentation(this IAuditBuilder builder)
    {
        return AddOpenTelemetryInstrumentation(builder, configure: null);
    }

    /// <summary>
    /// Adds OpenTelemetry metrics and tracing instrumentation decorators for registered audit store and integrity verifier services.
    /// </summary>
    /// <param name="builder">The audit builder being configured.</param>
    /// <param name="configure">An optional delegate to configure <see cref="AuditingOpenTelemetryOptions"/>.</param>
    /// <returns>The audit builder instance for method chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static IAuditBuilder AddOpenTelemetryInstrumentation(
        this IAuditBuilder builder,
        Action<AuditingOpenTelemetryOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(builder);

        AuditingOpenTelemetryOptions? options = null;
        if (configure is not null)
        {
            options = new AuditingOpenTelemetryOptions();
            configure(options);
        }

        for (int i = builder.Services.Count - 1; i >= 0; i--)
        {
            var descriptor = builder.Services[i];
            if (descriptor.ServiceType == typeof(IAuditStore))
            {
                if (descriptor.ImplementationInstance is OpenTelemetryAuditStoreDecorator ||
                    descriptor.ImplementationType == typeof(OpenTelemetryAuditStoreDecorator))
                {
                    break;
                }

                builder.Services.RemoveAt(i);
                if (descriptor.ImplementationInstance is IAuditStore instance)
                {
                    builder.Services.AddSingleton<IAuditStore>(new OpenTelemetryAuditStoreDecorator(instance, options));
                }
                else if (descriptor.ImplementationFactory != null)
                {
                    var factory = descriptor.ImplementationFactory;
                    builder.Services.AddSingleton<IAuditStore>(sp =>
                    {
                        var inner = (IAuditStore)factory(sp);
                        return inner is OpenTelemetryAuditStoreDecorator
                            ? inner
                            : new OpenTelemetryAuditStoreDecorator(inner, options);
                    });
                }
                else if (descriptor.ImplementationType != null)
                {
                    var implType = descriptor.ImplementationType;
                    builder.Services.AddSingleton(implType);
                    builder.Services.AddSingleton<IAuditStore>(sp =>
                        new OpenTelemetryAuditStoreDecorator((IAuditStore)sp.GetRequiredService(implType), options));
                }
                break;
            }
        }

        for (int i = builder.Services.Count - 1; i >= 0; i--)
        {
            var descriptor = builder.Services[i];
            if (descriptor.ServiceType == typeof(IAuditIntegrityVerifier))
            {
                if (descriptor.ImplementationInstance is OpenTelemetryAuditIntegrityVerifierDecorator ||
                    descriptor.ImplementationType == typeof(OpenTelemetryAuditIntegrityVerifierDecorator))
                {
                    break;
                }

                builder.Services.RemoveAt(i);
                if (descriptor.ImplementationInstance is IAuditIntegrityVerifier verifierInstance)
                {
                    builder.Services.AddSingleton<IAuditIntegrityVerifier>(
                        new OpenTelemetryAuditIntegrityVerifierDecorator(verifierInstance, options));
                }
                else if (descriptor.ImplementationFactory != null)
                {
                    var factory = descriptor.ImplementationFactory;
                    builder.Services.AddSingleton<IAuditIntegrityVerifier>(sp =>
                    {
                        var inner = (IAuditIntegrityVerifier)factory(sp);
                        return inner is OpenTelemetryAuditIntegrityVerifierDecorator
                            ? inner
                            : new OpenTelemetryAuditIntegrityVerifierDecorator(inner, options);
                    });
                }
                else if (descriptor.ImplementationType != null)
                {
                    var implType = descriptor.ImplementationType;
                    builder.Services.AddSingleton(implType);
                    builder.Services.AddSingleton<IAuditIntegrityVerifier>(sp =>
                        new OpenTelemetryAuditIntegrityVerifierDecorator(
                            (IAuditIntegrityVerifier)sp.GetRequiredService(implType),
                            options));
                }
                break;
            }
        }

        return builder;
    }
}
