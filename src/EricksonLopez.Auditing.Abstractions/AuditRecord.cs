// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace EricksonLopez.Auditing;

/// <summary>Represents the canonical, immutable evidence record of an audited event.</summary>
/// <remarks>
/// Audit records are immutable once persisted and capture the complete actor, action, resource, context, and outcome details.
/// </remarks>
public sealed record AuditRecord
{
    private readonly DateTimeOffset _occurredAt;
    private readonly AuditAction _action;
    private readonly AuditOutcome _outcome;
    private readonly AuditSecurityClassification _securityClassification;
    private readonly IReadOnlyList<AuditChange>? _changes;

    /// <summary>Gets the unique, time-ordered identifier of this record.</summary>
    public required Guid Id { get; init; }

    /// <summary>Gets the exact UTC timestamp when the action occurred.</summary>
    public required DateTimeOffset OccurredAt
    {
        get => _occurredAt;
        init => _occurredAt = value.ToUniversalTime();
    }

    /// <summary>Gets the identity that performed the action.</summary>
    public required AuditActor Actor { get; init; }

    /// <summary>Gets the operation that was executed.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> has a <see langword="null"/> or white-space <see cref="AuditAction.Code"/>.</exception>
    public required AuditAction Action
    {
        get => _action;
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value.Code, nameof(Action));
            _action = value;
        }
    }

    /// <summary>Gets the target resource on which the operation was performed.</summary>
    public required AuditResource Resource { get; init; }

    /// <summary>Gets the observable result of the operation.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is not a defined <see cref="AuditOutcome"/> member.</exception>
    public required AuditOutcome Outcome
    {
        get => _outcome;
        init
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(Outcome), value, "Outcome must be a defined AuditOutcome value.");
            }
            _outcome = value;
        }
    }

    /// <summary>Gets the technical execution context at the time of the action.</summary>
    public required AuditContext Context { get; init; }

    /// <summary>Gets the optional collection of field-level changes captured during the action.</summary>
    public IReadOnlyList<AuditChange>? Changes
    {
        get => _changes;
        init => _changes = FreezeChanges(value);
    }

    /// <summary>Gets the optional error category or code when the outcome is unsuccessful.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Gets the optional cryptographic HMAC hash computed for this record and chained to previous records.</summary>
    public string? IntegrityHash { get; init; }

    /// <summary>Gets the optional cryptographic hash of the immediately preceding record in the chain.</summary>
    public string? PreviousHash { get; init; }

    /// <summary>Gets the optional cryptographic key version or identifier used to compute <see cref="IntegrityHash"/>, enabling verification across key rotations.</summary>
    public string? KeyId { get; init; }

    /// <summary>Gets the optional delegated execution or support impersonation metadata when an operator acts on behalf of another actor.</summary>
    public AuditImpersonation? Impersonation { get; init; }

    /// <summary>Gets the security criticality and privilege tier of this audit record. Defaults to <see cref="AuditSecurityClassification.Standard"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is not a defined <see cref="AuditSecurityClassification"/> member.</exception>
    public AuditSecurityClassification SecurityClassification
    {
        get => _securityClassification;
        init
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(SecurityClassification), value, "SecurityClassification must be a defined AuditSecurityClassification value.");
            }
            _securityClassification = value;
        }
    }

    private static IReadOnlyList<AuditChange>? FreezeChanges(IReadOnlyList<AuditChange>? changes)
    {
        if (changes is null)
        {
            return null;
        }

        if (changes is ImmutableArray<AuditChange> immutable && !immutable.IsDefault)
        {
            return changes;
        }

        return ImmutableArray.CreateRange(changes);
    }
}
