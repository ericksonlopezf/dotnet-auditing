// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing;

/// <summary>Represents filtering and keyset pagination parameters for querying persisted audit records.</summary>
public sealed record AuditQuery
{
    /// <summary>Gets the tenant identifier scoping the query.</summary>
    public required TenantId TenantId { get; init; }

    /// <summary>Gets the optional actor identifier filter.</summary>
    public string? ActorId { get; init; }

    /// <summary>Gets the optional action code filter.</summary>
    public string? ActionCode { get; init; }

    /// <summary>Gets the optional resource type filter.</summary>
    public string? ResourceType { get; init; }

    /// <summary>Gets the optional resource identifier filter.</summary>
    public string? ResourceId { get; init; }

    /// <summary>Gets the optional outcome status filter.</summary>
    public AuditOutcome? Outcome { get; init; }

    /// <summary>Gets the optional earliest occurrence timestamp filter, inclusive.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>Gets the optional latest occurrence timestamp filter, inclusive.</summary>
    public DateTimeOffset? To { get; init; }

    /// <summary>Gets the optional correlation identifier filter.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Gets the optional security execution plane filter.</summary>
    public AuditExecutionPlane? ExecutionPlane { get; init; }

    /// <summary>Gets the optional sub-tenant organization or company identifier filter.</summary>
    public string? OrganizationId { get; init; }

    /// <summary>Gets the optional delegated support or impersonating operator identifier filter.</summary>
    public string? ImpersonatorId { get; init; }

    /// <summary>Gets the optional security criticality classification filter.</summary>
    public AuditSecurityClassification? SecurityClassification { get; init; }

    /// <summary>
    /// Gets the optional keyset continuation cursor indicating the exact page cutoff point from the previous page.
    /// </summary>
    public string? ContinuationToken { get; init; }

    /// <summary>Gets the maximum number of records to return in a single page.</summary>
    /// <value>A positive integer specifying the page size. The default value is <c>50</c>.</value>
    public int PageSize { get; init; } = 50;

    /// <summary>Gets the chronological sort direction for the query.</summary>
    /// <value>The chronological sort direction. The default value is <see cref="AuditSortDirection.Ascending"/>.</value>
    public AuditSortDirection SortDirection { get; init; } = AuditSortDirection.Ascending;

    /// <summary>
    /// Gets a value indicating whether the query should compute and return the total count of matching records
    /// in <see cref="AuditQueryResult.TotalCount"/>.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to compute the total matching record count; otherwise, <see langword="false"/> to preserve <c>O(1)</c> keyset pagination performance. The default value is <see langword="false"/>.
    /// </value>
    public bool IncludeTotalCount { get; init; }
}
