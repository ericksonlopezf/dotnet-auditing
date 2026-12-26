// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides an implementation of <see cref="IAuditLogger{TCategoryName}"/> that constructs, enriches, and appends <see cref="AuditRecord"/> instances.
/// </summary>
/// <typeparam name="TCategoryName">The category type associated with logged audit records.</typeparam>
public sealed class AuditLogger<TCategoryName> : IAuditLogger<TCategoryName>
{
    private readonly IAuditStore _store;
    private readonly IAuditActorProvider _actorProvider;
    private readonly IAuditContextProvider? _contextProvider;
    private readonly IEnumerable<IAuditEnricher>? _enrichers;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="AuditLogger{TCategoryName}"/> class without enrichers or custom time provider,
    /// preserving binary compatibility with 3.0.x compiled callers.
    /// </summary>
    /// <param name="store">The store used to persist audit records.</param>
    /// <param name="actorProvider">The provider to resolve the current actor.</param>
    /// <param name="contextProvider">The optional provider to resolve ambient context.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> or <paramref name="actorProvider"/> is <see langword="null"/>.</exception>
    public AuditLogger(
        IAuditStore store,
        IAuditActorProvider actorProvider,
        IAuditContextProvider? contextProvider)
        : this(store, actorProvider, contextProvider, enrichers: null, timeProvider: null)
    {
    }

    /// <summary>Creates a scoped logger bound to <typeparamref name="TCategoryName"/> with optional context, enrichers, and clock overrides.</summary>
    /// <param name="store">Persistence sink receiving finalized <see cref="AuditRecord"/> entries.</param>
    /// <param name="actorProvider">Resolver invoked to determine the active actor when no ambient <see cref="AuditScope"/> overrides it.</param>
    /// <param name="contextProvider">Optional ambient context provider supplying correlation, network, and metadata fields.</param>
    /// <param name="enrichers">Optional enrichment pipeline applied sequentially prior to store persistence.</param>
    /// <param name="timeProvider">Clock source used to stamp <see cref="AuditRecord.OccurredAt"/>; defaults to <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> or <paramref name="actorProvider"/> is <see langword="null"/>.</exception>
    public AuditLogger(
        IAuditStore store,
        IAuditActorProvider actorProvider,
        IAuditContextProvider? contextProvider = null,
        IEnumerable<IAuditEnricher>? enrichers = null,
        TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _actorProvider = actorProvider ?? throw new ArgumentNullException(nameof(actorProvider));
        _contextProvider = contextProvider;
        _enrichers = enrichers;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc/>
    /// <exception cref="InvalidOperationException">An active delegated impersonation context violates self-impersonation or target security ceiling invariants.</exception>
    public async ValueTask LogAsync(AuditAction action, AuditResource resource, AuditOutcome outcome, CancellationToken cancellationToken = default)
    {
        var scope = AuditScope.Current;
        var baseContext = _contextProvider?.GetCurrentContext();
        var actor = scope?.EffectiveActor ?? _actorProvider.GetCurrentActor();
        var impersonation = scope?.EffectiveImpersonation;
        var securityClassification = scope?.EffectiveSecurityClassification
            ?? (impersonation is not null ? AuditSecurityClassification.PrivilegedControl : AuditSecurityClassification.Standard);
        impersonation?.ValidateTarget(actor, securityClassification);

        AuditContext context;
        if (baseContext is not null)
        {
            var tenantId = scope?.EffectiveTenantId ?? baseContext.TenantId;
            var correlationId = baseContext.CorrelationId ?? scope?.EffectiveCorrelationId;
            var causationId = baseContext.CausationId ?? scope?.EffectiveCausationId;
            var metadata = MergeMetadata(scope?.EffectiveMetadata, baseContext.Metadata);
            var plane = scope?.EffectiveExecutionPlane ?? baseContext.ExecutionPlane;
            var organizationId = scope?.EffectiveOrganizationId ?? baseContext.OrganizationId;

            context = baseContext with
            {
                TenantId = tenantId,
                CorrelationId = correlationId,
                CausationId = causationId,
                Metadata = metadata,
                ExecutionPlane = plane,
                OrganizationId = organizationId
            };
        }
        else
        {
            var tenantId = scope?.EffectiveTenantId ?? AuditContext.SystemTenantId;
            var source = typeof(TCategoryName).Name;

            var scopeMeta = scope?.EffectiveMetadata;
            if (scopeMeta is not null && scopeMeta.TryGetValue("Source", out var metaSource) && !string.IsNullOrWhiteSpace(metaSource))
            {
                source = metaSource;
            }

            context = new AuditContext(
                TenantId: tenantId,
                Source: _contextProvider is null && scope is null ? "Unknown" : source,
                CorrelationId: scope?.EffectiveCorrelationId,
                CausationId: scope?.EffectiveCausationId,
                Metadata: scopeMeta is { Count: > 0 } ? scopeMeta : null)
            {
                ExecutionPlane = scope?.EffectiveExecutionPlane ?? AuditExecutionPlane.Unspecified,
                OrganizationId = scope?.EffectiveOrganizationId
            };
        }

        var occurredAt = AmbientAuditTimeProvider.TryGetAmbientTime(out var ambientUtc)
            ? ambientUtc
            : _timeProvider.GetUtcNow();

        var record = new AuditRecord
        {
            Id = AuditId.NewId(),
            OccurredAt = occurredAt,
            Actor = actor,
            Action = action,
            Resource = resource,
            Outcome = outcome,
            Context = context,
            Impersonation = impersonation,
            SecurityClassification = securityClassification
        };

        if (_enrichers is not null)
        {
            foreach (var enricher in _enrichers)
            {
                record = await enricher.EnrichAsync(record, cancellationToken).ConfigureAwait(false);
            }
        }

        await _store.AppendAsync(record, cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyDictionary<string, string>? MergeMetadata(
        IReadOnlyDictionary<string, string>? scopeMetadata,
        IReadOnlyDictionary<string, string>? contextMetadata)
    {
        var hasScope = scopeMetadata is { Count: > 0 };
        var hasContext = contextMetadata is { Count: > 0 };

        if (!hasScope && !hasContext) return null;
        if (hasScope && !hasContext) return scopeMetadata;
        if (!hasScope && hasContext) return contextMetadata;

        var builder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var kvp in scopeMetadata!)
        {
            builder[kvp.Key] = kvp.Value;
        }
        foreach (var kvp in contextMetadata!)
        {
            builder[kvp.Key] = kvp.Value;
        }
        return builder.ToImmutable();
    }
}
