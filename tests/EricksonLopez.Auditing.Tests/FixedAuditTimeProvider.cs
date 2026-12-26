// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing.Tests;

internal sealed class FixedAuditTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public FixedAuditTimeProvider(DateTimeOffset initialUtcNow)
    {
        _utcNow = initialUtcNow;
    }

    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);

    public override DateTimeOffset GetUtcNow() => _utcNow;
}
