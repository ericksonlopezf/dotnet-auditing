// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.Testing;

/// <summary>
/// Provides a thread-safe in-memory test double for <see cref="IAuditSecurityAlertSink"/> to verify <c>GENESIS</c>, <c>BreakGlass</c>, <c>BOOTSTRAP</c> plane, and delegated support impersonation alerts in automated test suites.
/// </summary>
public sealed class InMemoryAuditSecurityAlertSink : IAuditSecurityAlertSink
{
    private readonly ConcurrentQueue<AuditSecurityAlert> _alerts = new();

    /// <summary>Gets a snapshot of all emitted security alerts in emission order.</summary>
    public IReadOnlyList<AuditSecurityAlert> Alerts => _alerts.ToArray();

    /// <summary>Gets the total count of emitted security alerts.</summary>
    public int Count => _alerts.Count;

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="alert"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> is canceled.</exception>
    public ValueTask EmitAlertAsync(AuditSecurityAlert alert, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(alert);
        cancellationToken.ThrowIfCancellationRequested();
        _alerts.Enqueue(alert);
        return ValueTask.CompletedTask;
    }

    /// <summary>Retrieves all emitted alerts matching the specified alert code.</summary>
    /// <param name="alertCode">The alert code to filter by.</param>
    /// <returns>A read-only list of matching alerts in emission order.</returns>
    /// <exception cref="ArgumentException"><paramref name="alertCode"/> is <see langword="null"/> or white-space.</exception>
    public IReadOnlyList<AuditSecurityAlert> ForCode(string alertCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(alertCode);
        return _alerts.Where(a => string.Equals(a.AlertCode, alertCode, StringComparison.Ordinal)).ToList();
    }

    /// <summary>Retrieves all emitted alerts matching the specified severity level.</summary>
    /// <param name="severity">The alert severity to filter by.</param>
    /// <returns>A read-only list of matching alerts in emission order.</returns>
    public IReadOnlyList<AuditSecurityAlert> ForSeverity(AuditSecuritySeverity severity) =>
        _alerts.Where(a => a.Severity == severity).ToList();

    /// <summary>Clears all captured alerts from this sink.</summary>
    public void Clear() => _alerts.Clear();
}
