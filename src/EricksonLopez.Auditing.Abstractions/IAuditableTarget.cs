// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing;

/// <summary>
/// Defines a decoupled persistence contract for domain entities that accept centralized creation, modification, and soft-deletion audit stamps.
/// </summary>
public interface IAuditableTarget
{
    /// <summary>
    /// Applies creation audit metadata prior to insert execution.
    /// </summary>
    /// <param name="actorId">The resolved creator identifier.</param>
    /// <param name="timestamp">The deterministic UTC creation timestamp.</param>
    void MarkCreated(string actorId, DateTimeOffset timestamp);

    /// <summary>
    /// Applies modification audit metadata prior to update execution.
    /// </summary>
    /// <param name="actorId">The resolved modifier identifier.</param>
    /// <param name="timestamp">The deterministic UTC modification timestamp.</param>
    void MarkUpdated(string actorId, DateTimeOffset timestamp);

    /// <summary>
    /// Applies soft-deletion audit metadata prior to soft-delete execution.
    /// </summary>
    /// <param name="actorId">The resolved deleter identifier.</param>
    /// <param name="timestamp">The deterministic UTC soft-deletion timestamp.</param>
    void MarkDeleted(string actorId, DateTimeOffset timestamp);
}
