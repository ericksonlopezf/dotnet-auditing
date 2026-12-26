// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides a fluent builder for constructing immutable <see cref="AuditRecord"/> instances.
/// </summary>
public sealed class AuditRecordBuilder
{
    private Guid _id = AuditId.NewId();
    private DateTimeOffset _occurredAt = TruncateToMilliseconds(DateTimeOffset.UtcNow);
    private AuditActor? _actor;
    private AuditAction? _action;
    private AuditResource? _resource;
    private AuditOutcome _outcome = AuditOutcome.Success;
    private string _tenantId = "default";
    private string _source = "Application";
    private string? _correlationId;
    private string? _causationId;
    private string? _requestId;
    private string? _ipAddress;
    private string? _userAgent;
    private string? _errorCode;
    private string? _integrityHash;
    private string? _previousHash;
    private string? _idempotencyKey;
    private AuditExecutionPlane? _executionPlane;
    private string? _organizationId;
    private AuditImpersonation? _impersonation;
    private AuditSecurityClassification? _securityClassification;
    private bool _tenantExplicitlySet;
    private List<AuditChange>? _changes;
    private Dictionary<string, string>? _metadata;

    /// <summary>Creates a new instance of the <see cref="AuditRecordBuilder"/> class.</summary>
    /// <returns>A new <see cref="AuditRecordBuilder"/> instance.</returns>
    public static AuditRecordBuilder Create() => new();

    /// <summary>Creates a pre-configured <see cref="AuditRecord"/> instance with deterministic defaults for tests and smoke checks.</summary>
    /// <param name="tenantId">Non-empty tenant partition identifier; defaults to <c>"tenant-a"</c>.</param>
    /// <param name="actorId">Non-empty actor identifier; defaults to <c>"user-42"</c>.</param>
    /// <param name="resourceType">Non-empty resource type name; defaults to <c>"Order"</c>.</param>
    /// <param name="resourceId">Non-empty resource identifier; defaults to <c>"order-1"</c>.</param>
    /// <param name="outcome">Operation outcome status; defaults to <see cref="AuditOutcome.Success"/>.</param>
    /// <param name="correlationId">Optional trace correlation identifier, or <see langword="null"/> to omit.</param>
    /// <returns>A new <see cref="AuditRecord"/> instance with the specified values.</returns>
    public static AuditRecord BuildDefault(
        string tenantId = "tenant-a",
        string actorId = "user-42",
        string resourceType = "Order",
        string resourceId = "order-1",
        AuditOutcome outcome = AuditOutcome.Success,
        string? correlationId = null)
    {
        return Create()
            .WithTenant(tenantId)
            .WithActor(AuditActorType.User, actorId, "Alice")
            .WithResource(resourceType, resourceId)
            .WithOutcome(outcome)
            .WithCorrelationId(correlationId)
            .Build();
    }

    /// <summary>Overrides the generated UUIDv7 audit record identifier with an explicit <see cref="Guid"/>.</summary>
    /// <param name="id">Explicit identifier to assign; callers remain responsible for uniqueness across persisted records.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithId(Guid id)
    {
        _id = id;
        return this;
    }

    /// <summary>Sets the occurrence timestamp, truncating sub-millisecond ticks to millisecond precision.</summary>
    /// <param name="occurredAt">Occurrence timestamp normalized via millisecond truncation before storage.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithOccurredAt(DateTimeOffset occurredAt)
    {
        _occurredAt = TruncateToMilliseconds(occurredAt);
        return this;
    }

    /// <summary>Assigns the actor responsible for the audited action.</summary>
    /// <param name="actor">Validated actor descriptor; must not be <see langword="null"/>.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="actor"/> is <see langword="null"/>.</exception>
    public AuditRecordBuilder WithActor(AuditActor actor)
    {
        _actor = actor ?? throw new ArgumentNullException(nameof(actor));
        return this;
    }

    /// <summary>Constructs and assigns the <see cref="AuditActor"/> responsible for the audited action.</summary>
    /// <param name="type">Defined <see cref="AuditActorType"/> classification.</param>
    /// <param name="id">Non-empty, non-whitespace actor identifier.</param>
    /// <param name="displayName">Optional human-readable display name.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="type"/> is not a defined <see cref="AuditActorType"/> member.</exception>
    /// <exception cref="ArgumentException"><paramref name="id"/> is <see langword="null"/> or white-space.</exception>
    public AuditRecordBuilder WithActor(AuditActorType type, string id, string? displayName = null)
    {
        _actor = new AuditActor(type, id, displayName);
        return this;
    }

    /// <summary>Assigns the domain action recorded on the audit entry.</summary>
    /// <param name="action">Value object identifying the executed operation.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithAction(AuditAction action)
    {
        _action = action;
        return this;
    }

    /// <summary>Constructs and assigns an <see cref="AuditAction"/> from a non-whitespace action code.</summary>
    /// <param name="code">Non-empty, non-whitespace action code.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="code"/> is <see langword="null"/> or white-space.</exception>
    public AuditRecordBuilder WithAction(string code)
    {
        _action = new AuditAction(code);
        return this;
    }

    /// <summary>Assigns the target <see cref="AuditResource"/> affected by the operation.</summary>
    /// <param name="resource">Validated resource descriptor; must not be <see langword="null"/>.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource"/> is <see langword="null"/>.</exception>
    public AuditRecordBuilder WithResource(AuditResource resource)
    {
        _resource = resource ?? throw new ArgumentNullException(nameof(resource));
        return this;
    }

    /// <summary>Constructs and assigns the target <see cref="AuditResource"/> with optional aggregate root lineage.</summary>
    /// <param name="type">Non-empty, non-whitespace resource type name.</param>
    /// <param name="id">Non-empty, non-whitespace resource identifier.</param>
    /// <param name="aggregateType">Optional owning aggregate root type; must not be whitespace if non-null.</param>
    /// <param name="aggregateId">Optional owning aggregate root identifier; must not be whitespace if non-null.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="type"/> or <paramref name="id"/> is <see langword="null"/> or white-space, or <paramref name="aggregateType"/> / <paramref name="aggregateId"/> is white-space when provided.</exception>
    public AuditRecordBuilder WithResource(string type, string id, string? aggregateType = null, string? aggregateId = null)
    {
        _resource = new AuditResource(type, id, aggregateType, aggregateId);
        return this;
    }

    /// <summary>Assigns the execution outcome classification for the audit record.</summary>
    /// <param name="outcome">Outcome status (<see cref="AuditOutcome"/>) recorded on the entry.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithOutcome(AuditOutcome outcome)
    {
        _outcome = outcome;
        return this;
    }

    /// <summary>Marks the tenant boundary on the audit record for fail-closed multi-tenant isolation.</summary>
    /// <param name="tenantId">Non-empty tenant partition identifier.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is <see langword="null"/> or empty.</exception>
    public AuditRecordBuilder WithTenant(string tenantId)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        _tenantId = tenantId;
        _tenantExplicitlySet = true;
        return this;
    }

    /// <summary>Assigns the originating service or component identifier.</summary>
    /// <param name="source">Non-empty source component name.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="source"/> is <see langword="null"/> or empty.</exception>
    public AuditRecordBuilder WithSource(string source)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        _source = source;
        return this;
    }

    /// <summary>Attaches a distributed trace or request correlation identifier.</summary>
    /// <param name="correlationId">Optional correlation identifier, or <see langword="null"/> to omit.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithCorrelationId(string? correlationId)
    {
        _correlationId = correlationId;
        return this;
    }

    /// <summary>Attaches the identifier of the immediate preceding event or command.</summary>
    /// <param name="causationId">Optional causation identifier, or <see langword="null"/> to omit.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithCausationId(string? causationId)
    {
        _causationId = causationId;
        return this;
    }

    /// <summary>Attaches the transport-level request identifier.</summary>
    /// <param name="requestId">Optional HTTP or RPC request identifier, or <see langword="null"/> to omit.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithRequestId(string? requestId)
    {
        _requestId = requestId;
        return this;
    }

    /// <summary>Records the originating client IP address on the audit entry.</summary>
    /// <param name="ipAddress">Optional client IPv4/IPv6 string, or <see langword="null"/> to omit.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithIpAddress(string? ipAddress)
    {
        _ipAddress = ipAddress;
        return this;
    }

    /// <summary>Records the originating client User-Agent header on the audit entry.</summary>
    /// <param name="userAgent">Optional client User-Agent string, or <see langword="null"/> to omit.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithUserAgent(string? userAgent)
    {
        _userAgent = userAgent;
        return this;
    }

    /// <summary>Records a domain or system error code when the audited operation fails.</summary>
    /// <param name="errorCode">Optional machine-readable error code, or <see langword="null"/> for non-error outcomes.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithErrorCode(string? errorCode)
    {
        _errorCode = errorCode;
        return this;
    }

    /// <summary>Attaches precomputed cryptographic HMAC chain hashes to the record.</summary>
    /// <param name="hash">Computed integrity hash for this record, or <see langword="null"/> if unsigned.</param>
    /// <param name="previousHash">Optional hash of the preceding record in the tamper-evident chain.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithIntegrityHash(string? hash, string? previousHash = null)
    {
        _integrityHash = hash;
        _previousHash = previousHash;
        return this;
    }

    /// <summary>Links this record to the cryptographic hash of its immediate predecessor in the audit chain.</summary>
    /// <param name="previousHash">Preceding record's integrity hash, or <see langword="null"/> for the genesis entry.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithPreviousHash(string? previousHash)
    {
        _previousHash = previousHash;
        return this;
    }

    /// <summary>Appends a single field-level modification entry to the record's change list.</summary>
    /// <param name="field">Non-empty, non-whitespace property or column name.</param>
    /// <param name="oldValue">Serialized value prior to mutation, or <see langword="null"/>.</param>
    /// <param name="newValue">Serialized value after mutation, or <see langword="null"/>.</param>
    /// <param name="isRedacted"><see langword="true"/> if values were already masked by sensitivity rules.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="field"/> is <see langword="null"/> or white-space.</exception>
    public AuditRecordBuilder AddChange(string field, string? oldValue, string? newValue, bool isRedacted = false)
    {
        _changes ??= new List<AuditChange>();
        _changes.Add(new AuditChange(field, oldValue, newValue, isRedacted));
        return this;
    }

    /// <summary>Appends a pre-redacted field modification entry whose original and updated values are masked.</summary>
    /// <param name="field">Non-empty, non-whitespace property or column name.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="field"/> is <see langword="null"/> or white-space.</exception>
    public AuditRecordBuilder AddRedactedChange(string field)
    {
        _changes ??= new List<AuditChange>();
        _changes.Add(AuditChange.Redacted(field));
        return this;
    }

    /// <summary>Replaces the pending change list with a defensive copy of <paramref name="changes"/>.</summary>
    /// <param name="changes">Change entries to copy, or <see langword="null"/> to clear existing changes.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithChanges(IEnumerable<AuditChange>? changes)
    {
        _changes = changes != null ? new List<AuditChange>(changes) : null;
        return this;
    }

    /// <summary>Attaches an idempotency key for storage-level deduplication across retries.</summary>
    /// <param name="idempotencyKey">Optional caller-supplied deduplication key, or <see langword="null"/> to omit.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithIdempotencyKey(string? idempotencyKey)
    {
        _idempotencyKey = idempotencyKey;
        return this;
    }

    /// <summary>Inserts or overwrites a single ordinal-keyed metadata entry on the audit record.</summary>
    /// <param name="key">Non-empty ordinal metadata key.</param>
    /// <param name="value">Metadata string value associated with <paramref name="key"/>.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="key"/> is <see langword="null"/> or empty.</exception>
    public AuditRecordBuilder WithMetadata(string key, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        _metadata ??= new Dictionary<string, string>(StringComparer.Ordinal);
        _metadata[key] = value;
        return this;
    }

    /// <summary>Replaces the record's metadata map with an ordinal-compared defensive copy.</summary>
    /// <param name="metadata">Metadata entries to copy, or <see langword="null"/> to clear metadata.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null)
        {
            _metadata = null;
            return this;
        }

        _metadata = new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        return this;
    }

    /// <summary>Sets the UTC timestamp using the specified <see cref="TimeProvider"/>, honoring active <see cref="AmbientAuditTimeProvider"/> scopes.</summary>
    /// <param name="timeProvider">Deterministic time provider sampled when no ambient override is active.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="timeProvider"/> is <see langword="null"/>.</exception>
    public AuditRecordBuilder WithTimeProvider(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        var now = AmbientAuditTimeProvider.TryGetAmbientTime(out var ambientUtc)
            ? ambientUtc
            : timeProvider.GetUtcNow();
        _occurredAt = TruncateToMilliseconds(now);
        return this;
    }

    /// <summary>Sets the security execution plane (<c>CONTROL</c>, <c>TENANT</c>, <c>M2M</c>, or <c>BOOTSTRAP</c>).</summary>
    /// <param name="executionPlane">Execution plane classification recorded on the audit entry.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithExecutionPlane(AuditExecutionPlane executionPlane)
    {
        _executionPlane = executionPlane;
        return this;
    }

    /// <summary>Sets the optional hierarchical sub-tenant organization or company identifier, trimming whitespace or normalizing blank inputs to <see langword="null"/>.</summary>
    /// <param name="organizationId">Optional organization or company identifier; whitespace-only values are cleared to <see langword="null"/>.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithOrganizationId(string? organizationId)
    {
        _organizationId = string.IsNullOrWhiteSpace(organizationId) ? null : organizationId.Trim();
        return this;
    }

    /// <summary>Sets the delegated execution or support impersonation metadata.</summary>
    /// <param name="impersonation">Impersonation context, or <see langword="null"/> to clear.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithImpersonation(AuditImpersonation? impersonation)
    {
        _impersonation = impersonation;
        return this;
    }

    /// <summary>Configures a delegated support impersonation context requiring a verified ticket reference and justification.</summary>
    /// <param name="impersonatorId">Non-empty, non-whitespace support operator identifier.</param>
    /// <param name="ticketReference">Non-empty, non-whitespace verified support ticket reference.</param>
    /// <param name="justification">Mandatory non-whitespace justification for the support session.</param>
    /// <param name="sessionId">Optional bounded session identifier; must not be whitespace when supplied.</param>
    /// <param name="impersonatorDisplayName">Optional support operator display name.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="impersonatorId"/>, <paramref name="ticketReference"/>, or <paramref name="justification"/> is <see langword="null"/> or white-space,
    /// or <paramref name="sessionId"/> is empty or white-space when provided.
    /// </exception>
    public AuditRecordBuilder WithSupportImpersonation(
        string impersonatorId,
        string ticketReference,
        string justification,
        string? sessionId = null,
        string? impersonatorDisplayName = null)
    {
        _impersonation = AuditImpersonation.ForSupportSession(
            impersonatorId,
            ticketReference,
            justification,
            sessionId,
            impersonatorDisplayName);
        return this;
    }

    /// <summary>Sets the security criticality classification of the audit record.</summary>
    /// <param name="classification">Security classification level assigned to the entry.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder WithSecurityClassification(AuditSecurityClassification classification)
    {
        _securityClassification = classification;
        return this;
    }

    /// <summary>Marks the audit record as root <c>GENESIS</c> identity activity on the control or bootstrap plane.</summary>
    /// <param name="plane">Execution plane assigned if none was explicitly set; defaults to <see cref="AuditExecutionPlane.Control"/>.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder AsGenesisActivity(AuditExecutionPlane plane = AuditExecutionPlane.Control)
    {
        _securityClassification = AuditSecurityClassification.Genesis;
        _executionPlane ??= plane;
        return this;
    }

    /// <summary>Marks the audit record as emergency <c>BreakGlass</c> principal activity.</summary>
    /// <param name="plane">Execution plane assigned if none was explicitly set; defaults to <see cref="AuditExecutionPlane.Control"/>.</param>
    /// <returns>This <see cref="AuditRecordBuilder"/> instance for fluent chaining.</returns>
    public AuditRecordBuilder AsBreakGlassActivity(AuditExecutionPlane plane = AuditExecutionPlane.Control)
    {
        _securityClassification = AuditSecurityClassification.BreakGlass;
        _executionPlane ??= plane;
        return this;
    }

    /// <summary>Builds the immutable <see cref="AuditRecord"/> instance, propagating ambient <see cref="AuditScope.Current"/> values where not explicitly overridden.</summary>
    /// <returns>A constructed <see cref="AuditRecord"/>.</returns>
    /// <exception cref="ArgumentException">Resolved tenant or resource metadata fails validation.</exception>
    /// <exception cref="InvalidOperationException">Configured or ambient impersonation violates self-impersonation or target security ceiling invariants.</exception>
    public AuditRecord Build()
    {
        var scope = AuditScope.Current;
        var effectiveTenant = _tenantExplicitlySet
            ? _tenantId
            : (scope?.EffectiveTenantId?.Value ?? _tenantId);
        var effectiveActor = _actor ?? scope?.EffectiveActor ?? new AuditActor(AuditActorType.SystemProcess, "system", "System");
        var effectiveCorrelationId = _correlationId ?? scope?.EffectiveCorrelationId;
        var effectiveCausationId = _causationId ?? scope?.EffectiveCausationId;
        var effectivePlane = _executionPlane ?? scope?.EffectiveExecutionPlane ?? AuditExecutionPlane.Unspecified;
        var effectiveOrganizationId = _organizationId ?? scope?.EffectiveOrganizationId;
        var effectiveImpersonation = _impersonation ?? scope?.EffectiveImpersonation;
        var effectiveClassification = _securityClassification
            ?? scope?.EffectiveSecurityClassification
            ?? (effectiveImpersonation is not null ? AuditSecurityClassification.PrivilegedControl : AuditSecurityClassification.Standard);

        effectiveImpersonation?.ValidateTarget(effectiveActor, effectiveClassification);

        IReadOnlyDictionary<string, string>? effectiveMetadata;
        var scopeMeta = scope?.EffectiveMetadata;
        if (scopeMeta is not { Count: > 0 })
        {
            effectiveMetadata = _metadata is { Count: > 0 }
                ? _metadata.ToImmutableDictionary(StringComparer.Ordinal)
                : null;
        }
        else if (_metadata is not { Count: > 0 })
        {
            effectiveMetadata = scopeMeta;
        }
        else
        {
            var merged = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            foreach (var kvp in scopeMeta)
            {
                merged[kvp.Key] = kvp.Value;
            }
            foreach (var kvp in _metadata)
            {
                merged[kvp.Key] = kvp.Value;
            }
            effectiveMetadata = merged.ToImmutable();
        }

        return new AuditRecord
        {
            Id = _id,
            OccurredAt = _occurredAt,
            Actor = effectiveActor,
            Action = _action ?? AuditAction.Create,
            Resource = _resource ?? new AuditResource("General", _id.ToString()),
            Outcome = _outcome,
            ErrorCode = _errorCode,
            Changes = _changes?.ToImmutableArray(),
            IntegrityHash = _integrityHash,
            PreviousHash = _previousHash,
            Impersonation = effectiveImpersonation,
            SecurityClassification = effectiveClassification,
            Context = new AuditContext(
                TenantId: effectiveTenant,
                Source: _source,
                CorrelationId: effectiveCorrelationId,
                CausationId: effectiveCausationId,
                RequestId: _requestId,
                IpAddress: _ipAddress,
                UserAgent: _userAgent,
                IdempotencyKey: _idempotencyKey,
                Metadata: effectiveMetadata)
            {
                ExecutionPlane = effectivePlane,
                OrganizationId = effectiveOrganizationId
            }
        };
    }

    private static DateTimeOffset TruncateToMilliseconds(DateTimeOffset dt)
    {
        return new DateTimeOffset(dt.Year, dt.Month, dt.Day, dt.Hour, dt.Minute, dt.Second, dt.Millisecond, dt.Offset);
    }
}
