// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.Tests;

internal sealed class AlwaysThrowingAuditStore : IAuditStore
{
    public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("DB unreachable");

    public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("DB batch unreachable");

    public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        => throw new InvalidOperationException("DB query unreachable");
}
