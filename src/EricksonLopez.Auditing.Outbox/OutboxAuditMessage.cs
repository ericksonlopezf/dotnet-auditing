// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing.Outbox;

/// <summary>Represents a staged transactional outbox audit message awaiting asynchronous relay.</summary>
/// <param name="Id">The unique outbox message identifier.</param>
/// <param name="EventType">The event type (<c>AuditRecordCreated</c> or <c>AuditRecordBatchCreated</c>).</param>
/// <param name="Payload">The serialized JSON payload.</param>
/// <param name="CreatedAt">The UTC timestamp when the message was staged.</param>
/// <param name="RetryCount">The number of failed delivery attempts.</param>
/// <param name="LastError">The optional error description from the last failed delivery attempt.</param>
public sealed record OutboxAuditMessage(
    Guid Id,
    string EventType,
    string Payload,
    DateTimeOffset CreatedAt,
    int RetryCount = 0,
    string? LastError = null);
