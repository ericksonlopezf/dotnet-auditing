// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing;

/// <summary>
/// Represents an immutable point-in-time entity audit stamp resolved from deterministic time and ambient principal context.
/// </summary>
/// <remarks>
/// A <see langword="default"/>(<see cref="AuditStamp"/>) value has a <see langword="null"/> <see cref="ActorId"/>,
/// a <see langword="default"/> <see cref="Timestamp"/>, and <see cref="IsImpersonated"/> equal to <see langword="false"/>.
/// Construct instances via the primary constructor or an <see cref="IEntityAuditStamper"/> implementation.
/// </remarks>
/// <param name="ActorId">The identifier of the target or subject actor.</param>
/// <param name="Timestamp">The deterministic UTC timestamp of the persistence operation.</param>
/// <param name="ImpersonatorId">The optional identifier of the operator performing delegated impersonation.</param>
/// <param name="ExecutionPlane">The security execution plane active at the time of stamping.</param>
public readonly record struct AuditStamp(
    string ActorId,
    DateTimeOffset Timestamp,
    string? ImpersonatorId = null,
    AuditExecutionPlane ExecutionPlane = AuditExecutionPlane.Unspecified)
{
    /// <summary>
    /// Gets a value indicating whether the stamp was captured during an active delegated impersonation session.
    /// </summary>
    public bool IsImpersonated => !string.IsNullOrWhiteSpace(ImpersonatorId);

    /// <summary>
    /// Gets the physical operator identifier (<see cref="ImpersonatorId"/> when impersonated; otherwise, <see cref="ActorId"/>).
    /// </summary>
    public string EffectiveOperatorId => !string.IsNullOrWhiteSpace(ImpersonatorId) ? ImpersonatorId : ActorId;
}
