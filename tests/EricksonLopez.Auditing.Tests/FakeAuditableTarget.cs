// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing.Tests;

internal sealed class FakeAuditableTarget : IAuditableTarget
{
    public string? CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public string? UpdatedBy { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }
    public string? DeletedBy { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }

    public void MarkCreated(string actorId, DateTimeOffset timestamp)
    {
        CreatedBy = actorId;
        CreatedAt = timestamp;
    }

    public void MarkUpdated(string actorId, DateTimeOffset timestamp)
    {
        UpdatedBy = actorId;
        UpdatedAt = timestamp;
    }

    public void MarkDeleted(string actorId, DateTimeOffset timestamp)
    {
        DeletedBy = actorId;
        DeletedAt = timestamp;
    }
}
