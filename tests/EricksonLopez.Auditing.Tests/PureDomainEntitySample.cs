// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing.Tests;

internal sealed class PureDomainEntitySample
{
    public Guid ActorId { get; private set; }
    public DateTimeOffset Timestamp { get; private set; }
    public string Operation { get; private set; } = string.Empty;

    public void ApplyCreated(Guid actorId, DateTimeOffset ts)
    {
        ActorId = actorId;
        Timestamp = ts;
        Operation = "Created";
    }

    public void ApplyUpdated(Guid actorId, DateTimeOffset ts)
    {
        ActorId = actorId;
        Timestamp = ts;
        Operation = "Updated";
    }

    public void ApplyDeleted(Guid actorId, DateTimeOffset ts)
    {
        ActorId = actorId;
        Timestamp = ts;
        Operation = "Deleted";
    }
}
