// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing;

/// <summary>
/// Defines a strongly-typed decoupled persistence contract for domain entities that accept centralized creation, modification, and soft-deletion audit stamps without boxing or string allocations.
/// </summary>
/// <typeparam name="TActorId">The strongly-typed actor identifier type (for example, <c>UserId</c> or <see cref="Guid"/>).</typeparam>
public interface IAuditableTarget<in TActorId>
{
    /// <summary>
    /// Applies creation audit metadata prior to insert execution.
    /// </summary>
    /// <param name="actorId">The resolved strongly-typed creator identifier.</param>
    /// <param name="timestamp">The deterministic UTC creation timestamp.</param>
    void MarkCreated(TActorId actorId, DateTimeOffset timestamp);

    /// <summary>
    /// Applies modification audit metadata prior to update execution.
    /// </summary>
    /// <param name="actorId">The resolved strongly-typed modifier identifier.</param>
    /// <param name="timestamp">The deterministic UTC modification timestamp.</param>
    void MarkUpdated(TActorId actorId, DateTimeOffset timestamp);

    /// <summary>
    /// Applies soft-deletion audit metadata prior to soft-delete execution.
    /// </summary>
    /// <param name="actorId">The resolved strongly-typed deleter identifier.</param>
    /// <param name="timestamp">The deterministic UTC soft-deletion timestamp.</param>
    void MarkDeleted(TActorId actorId, DateTimeOffset timestamp);
}
