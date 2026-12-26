// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.Tests;

internal sealed class SyncOnlyDisposableAuditStore : IAuditStore, IDisposable
{
    public bool Disposed { get; private set; }

    public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));

    public void Dispose() => Disposed = true;
}
