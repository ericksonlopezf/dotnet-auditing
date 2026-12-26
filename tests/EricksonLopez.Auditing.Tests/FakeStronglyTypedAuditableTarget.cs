// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing.Tests;

internal sealed class FakeStronglyTypedAuditableTarget : IAuditableTarget<Guid>
{
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public Guid? UpdatedBy { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }
    public Guid? DeletedBy { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }

    public void MarkCreated(Guid actorId, DateTimeOffset timestamp)
    {
        CreatedBy = actorId;
        CreatedAt = timestamp;
    }

    public void MarkUpdated(Guid actorId, DateTimeOffset timestamp)
    {
        UpdatedBy = actorId;
        UpdatedAt = timestamp;
    }

    public void MarkDeleted(Guid actorId, DateTimeOffset timestamp)
    {
        DeletedBy = actorId;
        DeletedAt = timestamp;
    }
}
