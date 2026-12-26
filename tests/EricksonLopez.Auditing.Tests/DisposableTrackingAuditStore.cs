// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.Tests;

internal sealed class DisposableTrackingAuditStore : IAuditStore, IAsyncDisposable, IDisposable
{
    public bool SyncDisposed { get; private set; }
    public bool AsyncDisposed { get; private set; }
    public List<AuditRecord> Saved { get; } = new();

    public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        Saved.Add(record);
        return ValueTask.CompletedTask;
    }

    public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
    {
        Saved.AddRange(records);
        return ValueTask.CompletedTask;
    }

    public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(new AuditQueryResult(Saved, null, false));

    public void Dispose() => SyncDisposed = true;

    public ValueTask DisposeAsync()
    {
        AsyncDisposed = true;
        return ValueTask.CompletedTask;
    }
}
