// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing;

/// <summary>
/// Represents an immutable real-time security alert emitted when high-criticality audit records are recorded.
/// </summary>
/// <param name="AlertId">The unique monotonic identifier of the security alert.</param>
/// <param name="Severity">The operational severity of the alert.</param>
/// <param name="AlertCode">The machine-readable classification code of the alert (for example, <c>GENESIS_ACCOUNT_ACTIVITY</c>).</param>
/// <param name="Summary">The human-readable summary describing why the alert was triggered without exposing sensitive secrets.</param>
/// <param name="Record">The canonical <see cref="AuditRecord"/> that triggered the alert.</param>
/// <param name="EmittedAt">The UTC timestamp when the alert was emitted.</param>
/// <exception cref="ArgumentException"><paramref name="AlertCode"/> or <paramref name="Summary"/> is <see langword="null"/> or white-space.</exception>
/// <exception cref="ArgumentNullException"><paramref name="Record"/> is <see langword="null"/>.</exception>
public sealed record AuditSecurityAlert(
    Guid AlertId,
    AuditSecuritySeverity Severity,
    string AlertCode,
    string Summary,
    AuditRecord Record,
    DateTimeOffset EmittedAt)
{
    private readonly string _alertCode = !string.IsNullOrWhiteSpace(AlertCode)
        ? AlertCode
        : throw new ArgumentException("AlertCode cannot be null or whitespace.", nameof(AlertCode));

    private readonly string _summary = !string.IsNullOrWhiteSpace(Summary)
        ? Summary
        : throw new ArgumentException("Summary cannot be null or whitespace.", nameof(Summary));

    private readonly AuditRecord _record = Record ?? throw new ArgumentNullException(nameof(Record));

    /// <summary>Gets the machine-readable classification code of the alert.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/> or white-space.</exception>
    public string AlertCode
    {
        get => _alertCode;
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            _alertCode = value;
        }
    }

    /// <summary>Gets the human-readable summary describing why the alert was triggered.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/> or white-space.</exception>
    public string Summary
    {
        get => _summary;
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            _summary = value;
        }
    }

    /// <summary>Gets the canonical <see cref="AuditRecord"/> that triggered the alert.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public AuditRecord Record
    {
        get => _record;
        init => _record = value ?? throw new ArgumentNullException(nameof(Record));
    }
}
