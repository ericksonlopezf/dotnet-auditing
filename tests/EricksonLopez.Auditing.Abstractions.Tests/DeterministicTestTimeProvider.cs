// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing.Abstractions.Tests;

internal sealed class DeterministicTestTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public DeterministicTestTimeProvider(DateTimeOffset initialUtcNow)
    {
        _utcNow = initialUtcNow;
    }

    public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;

    public override DateTimeOffset GetUtcNow() => _utcNow;
}
