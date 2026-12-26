// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using AwesomeAssertions;
using EricksonLopez.Auditing.Outbox;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class OutboxMutationKillersRound2Tests
{
    private sealed class ConfigurableAuditBuilder : IAuditBuilder
    {
        private readonly bool _registerOutboxOnUseStore;
        private readonly bool _returnNullOnUseStore;

        public ConfigurableAuditBuilder(bool registerOutboxOnUseStore, bool returnNullOnUseStore = false)
        {
            _registerOutboxOnUseStore = registerOutboxOnUseStore;
            _returnNullOnUseStore = returnNullOnUseStore;
        }

        public IServiceCollection Services { get; } = new ServiceCollection();

        public IAuditBuilder UseActorProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
            where TProvider : class, IAuditActorProvider => this;

        public IAuditBuilder EnableIntegrityChain() => this;

        public IAuditBuilder UseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
            where TStore : class, IAuditStore
        {
            if (_registerOutboxOnUseStore)
            {
                Services.AddSingleton<IAuditStore, TStore>();
            }

            return _returnNullOnUseStore ? null! : this;
        }
    }

    private sealed class WriteOnlyAuditWriter : IAuditRecordWriter
    {
        public List<AuditRecord> Written { get; } = new();
        public ConcurrentDictionary<Guid, int> WriteCountsById { get; } = new();
        public Func<AuditRecord, CancellationToken, ValueTask>? OnAppendAsync { get; set; }
        public Func<IReadOnlyList<AuditRecord>, CancellationToken, ValueTask>? OnAppendBatchAsync { get; set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (OnAppendAsync is not null)
            {
                return OnAppendAsync(record, cancellationToken);
            }

            Written.Add(record);
            WriteCountsById.AddOrUpdate(record.Id, 1, static (_, c) => c + 1);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            if (OnAppendBatchAsync is not null)
            {
                return OnAppendBatchAsync(records, cancellationToken);
            }

            for (int i = 0; i < records.Count; i++)
            {
                Written.Add(records[i]);
                WriteCountsById.AddOrUpdate(records[i].Id, 1, static (_, c) => c + 1);
            }

            return ValueTask.CompletedTask;
        }
    }

    private sealed class WriterAndReaderStore : IAuditRecordWriter, IAuditRecordReader
    {
        public List<AuditRecord> Written { get; } = new();
        public int QueryCallCount { get; private set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            Written.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            Written.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            QueryCallCount++;
            return ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
        }
    }

    private sealed class StubAuditRecordReader : IAuditRecordReader
    {
        private readonly Func<AuditQuery, CancellationToken, ValueTask<AuditQueryResult>> _handler;

        public StubAuditRecordReader(Func<AuditQuery, CancellationToken, ValueTask<AuditQueryResult>> handler)
        {
            _handler = handler;
        }

        public List<AuditQuery> Queries { get; } = new();

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            Queries.Add(query);
            return _handler(query, cancellationToken);
        }
    }

    private sealed class CustomOutboxMessageStore : IOutboxMessageStore
    {
        private readonly InMemoryOutboxMessageStore _inner = new();

        public Func<int, CancellationToken, ValueTask<IReadOnlyList<OutboxAuditMessage>>>? OnFetchPendingAsync { get; set; }
        public Func<Guid, string, CancellationToken, ValueTask>? OnMarkFailedAsync { get; set; }
        public int MarkProcessedCalls { get; private set; }
        public int MarkFailedCalls { get; private set; }

        public ValueTask AppendMessageAsync(string eventType, string payload, CancellationToken cancellationToken = default)
            => _inner.AppendMessageAsync(eventType, payload, cancellationToken);

        public ValueTask<IReadOnlyList<OutboxAuditMessage>> FetchPendingAsync(int batchSize, CancellationToken cancellationToken = default)
        {
            if (OnFetchPendingAsync is not null)
            {
                return OnFetchPendingAsync(batchSize, cancellationToken);
            }

            return _inner.FetchPendingAsync(batchSize, cancellationToken);
        }

        public ValueTask MarkProcessedAsync(Guid messageId, CancellationToken cancellationToken = default)
        {
            MarkProcessedCalls++;
            return _inner.MarkProcessedAsync(messageId, cancellationToken);
        }

        public ValueTask MarkFailedAsync(Guid messageId, string errorMessage, CancellationToken cancellationToken = default)
        {
            MarkFailedCalls++;
            if (OnMarkFailedAsync is not null)
            {
                return OnMarkFailedAsync(messageId, errorMessage, cancellationToken);
            }

            return _inner.MarkFailedAsync(messageId, errorMessage, cancellationToken);
        }
    }

    private static AuditRecord CreateRecord(string tenantId = "t-ob-r2", string? integrityHash = null)
    {
        var rec = AuditRecordBuilder.Create()
            .WithTenant(tenantId)
            .WithAction(AuditAction.Create)
            .WithResource("Order", Guid.NewGuid().ToString("N"))
            .Build();
        return integrityHash is null ? rec : rec with { IntegrityHash = integrityHash };
    }

    [Fact]
    public async Task InMemoryOutboxMessageStore_FetchPendingAsync_BreaksCreatedAtTiesAscendingById()
    {
        var store = new InMemoryOutboxMessageStore();
        var pendingField = typeof(InMemoryOutboxMessageStore).GetField(
            "_pending",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var pending = (ConcurrentDictionary<Guid, OutboxAuditMessage>)pendingField.GetValue(store)!;

        var timestamp = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var idLow = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var idMid = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var idHigh = Guid.Parse("00000000-0000-0000-0000-000000000003");

        pending[idHigh] = new OutboxAuditMessage(idHigh, "AuditRecordCreated", "{}", timestamp);
        pending[idLow] = new OutboxAuditMessage(idLow, "AuditRecordCreated", "{}", timestamp);
        pending[idMid] = new OutboxAuditMessage(idMid, "AuditRecordCreated", "{}", timestamp);

        var items = await store.FetchPendingAsync(10);
        items.Select(m => m.Id).Should().ContainInOrder(idLow, idMid, idHigh);
    }

    /// <summary>
    /// Verifies all <see cref="OutboxAuditExtensions.UseOutbox"/> registration detection branches,
    /// index-0 descriptor scanning, factory vs implementation-type matching, and idempotent chaining.
    /// </summary>
    [Fact]
    public void OutboxAuditExtensions_UseOutbox_CoversAllDescriptorBranches()
    {
        // 1. UseStore registers OutboxAuditStore at index 0 and returns non-null builder -> must NOT add duplicate
        var builderRegistersAtZero = new ConfigurableAuditBuilder(registerOutboxOnUseStore: true);
        builderRegistersAtZero.UseOutbox().Should().BeSameAs(builderRegistersAtZero);
        builderRegistersAtZero.Services.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);
        builderRegistersAtZero.Services.Should().Contain(d => d.ServiceType == typeof(IAuditRecordWriter));

        // 2. Non-Outbox IAuditStore + factory-registered non-IAuditStore service, UseStore is no-op -> MUST add OutboxAuditStore
        var builderNonOutboxAndFactory = new ConfigurableAuditBuilder(registerOutboxOnUseStore: false);
        builderNonOutboxAndFactory.Services.AddSingleton<IOutboxMessageService>(_ => new InMemoryOutboxMessageStore());
        builderNonOutboxAndFactory.Services.AddSingleton<IAuditStore, InMemoryAuditStore>();
        builderNonOutboxAndFactory.UseOutbox().Should().BeSameAs(builderNonOutboxAndFactory);
        builderNonOutboxAndFactory.Services.Count(d =>
            d.ServiceType == typeof(IAuditStore) &&
            d.ImplementationType == typeof(OutboxAuditStore)).Should().Be(1);

        // 3. Existing factory-registered IAuditStore (hadStore == true), UseStore returns non-null no-op -> must NOT add duplicate
        var builderFactoryStore = new ConfigurableAuditBuilder(registerOutboxOnUseStore: false);
        builderFactoryStore.Services.AddSingleton<IAuditStore>(_ => new OutboxAuditStore(new InMemoryOutboxMessageStore()));
        builderFactoryStore.UseOutbox().Should().BeSameAs(builderFactoryStore);
        builderFactoryStore.Services.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);

        // 4. UseStore returns null -> fallback adds OutboxAuditStore
        var builderReturnsNull = new ConfigurableAuditBuilder(registerOutboxOnUseStore: false, returnNullOnUseStore: true);
        builderReturnsNull.UseOutbox().Should().BeSameAs(builderReturnsNull);
        builderReturnsNull.Services.Count(d =>
            d.ServiceType == typeof(IAuditStore) &&
            d.ImplementationType == typeof(OutboxAuditStore)).Should().Be(1);

        // 5. Real AddAuditing().UseOutbox().UseOutbox() resolves identical IAuditStore and IAuditRecordWriter singletons
        var realServices = new ServiceCollection();
        realServices.AddSingleton<IOutboxMessageService, InMemoryOutboxMessageStore>();
        var realBuilder = realServices.AddAuditing();
        realBuilder.UseOutbox().UseOutbox().Should().BeSameAs(realBuilder);

        using var sp = realServices.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();
        var writer = sp.GetRequiredService<IAuditRecordWriter>();
        store.Should().BeOfType<OutboxAuditStore>();
        writer.Should().BeSameAs(store);
    }

    /// <summary>
    /// Verifies <see cref="OutboxAuditStore"/> null guards, default-tenant key isolation,
    /// ambient <see cref="TransactionScope"/> staging/commit/rollback, and reader chain-head caching.
    /// </summary>
    [Fact]
    public async Task OutboxAuditStore_NullGuard_DefaultTenant_Transactions_And_ReaderCache()
    {
        var msgStore = new InMemoryOutboxMessageStore();
        var queryResults = new Dictionary<TenantId, AuditQueryResult>();
        var mockReader = new StubAuditRecordReader((query, _) =>
        {
            if (queryResults.TryGetValue(query.TenantId, out var res))
            {
                return ValueTask.FromResult(res);
            }

            return ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
        });
        var store = new OutboxAuditStore(msgStore, mockReader);

        // 1. AppendAsync(null!) throws ArgumentNullException
        Func<Task> appendNull = () => store.AppendAsync(null!).AsTask();
        await appendNull.Should().ThrowAsync<ArgumentNullException>();

        // 2. Default(TenantId) normalization vs empty string vs non-empty tenant ("Stryker was here!")
        var sentinelTenant = new TenantId("Stryker was here!");
        await store.AppendAsync(CreateRecord(sentinelTenant.Value, "h-sentinel"));
        queryResults[default] = new AuditQueryResult(Array.Empty<AuditRecord>(), null, false);

        (await store.GetLatestIntegrityHashAsync(default)).Should().BeNull();
        store.InvalidateTenantChainHead(default);
        (await store.GetLatestIntegrityHashAsync(sentinelTenant)).Should().Be("h-sentinel");

        // 2b. AppendAsync and AppendBatchAsync with null TenantId.Value normalize to empty key (not "Stryker was here!")
        var tenantIdField = typeof(AuditContext).GetField("_tenantId", BindingFlags.NonPublic | BindingFlags.Instance)!;

        var nullTenantSingle = CreateRecord("t-tmp", "h-null-single");
        tenantIdField.SetValue(nullTenantSingle.Context, default(TenantId));
        await store.AppendAsync(nullTenantSingle);
        (await store.GetLatestIntegrityHashAsync(default)).Should().Be("h-null-single");
        (await store.GetLatestIntegrityHashAsync(sentinelTenant)).Should().Be("h-sentinel");

        store.InvalidateTenantChainHead(default);
        var nullTenantBatch = CreateRecord("t-tmp", "h-null-batch");
        tenantIdField.SetValue(nullTenantBatch.Context, default(TenantId));
        await store.AppendBatchAsync(new[] { nullTenantBatch });
        (await store.GetLatestIntegrityHashAsync(default)).Should().Be("h-null-batch");
        (await store.GetLatestIntegrityHashAsync(sentinelTenant)).Should().Be("h-sentinel");
        store.InvalidateTenantChainHead(default);

        // 3. Ambient TransactionScope: pending hash visible inside tx, discarded on rollback, published on commit
        var txTenant = new TenantId("t-tx-scope");
        using (var rollbackTx = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await store.AppendAsync(CreateRecord(txTenant.Value, "h-rollback"));
            (await store.GetLatestIntegrityHashAsync(txTenant)).Should().Be("h-rollback");
            // Intentionally dispose without Complete()
        }

        queryResults[txTenant] = new AuditQueryResult(Array.Empty<AuditRecord>(), null, false);
        (await store.GetLatestIntegrityHashAsync(txTenant)).Should().BeNull();

        store.InvalidateTenantChainHead(txTenant);
        using (var commitTx = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await store.AppendAsync(CreateRecord(txTenant.Value, "h-committed"));
            (await store.GetLatestIntegrityHashAsync(txTenant)).Should().Be("h-committed");
            commitTx.Complete();
        }

        (await store.GetLatestIntegrityHashAsync(txTenant)).Should().Be("h-committed");

        // 4. Reader chain-head lookup caches result via _latestHashesByTenant.TryAdd
        var cacheTenant = new TenantId("t-reader-cache");
        var persistedRecord = CreateRecord(cacheTenant.Value, "h-persisted-head");
        queryResults[cacheTenant] = new AuditQueryResult(new[] { persistedRecord }, null, false);

        (await store.GetLatestIntegrityHashAsync(cacheTenant)).Should().Be("h-persisted-head");
        (await store.GetLatestIntegrityHashAsync(cacheTenant)).Should().Be("h-persisted-head");
        mockReader.Queries.Count(q => q.TenantId == cacheTenant).Should().Be(1);
    }

    /// <summary>
    /// Verifies <see cref="OutboxBackgroundProcessor"/> constructor null guards, reader precedence over
    /// writer-as-reader, explicit poll interval honoring, and immediate continuation when batch count is non-zero.
    /// </summary>
    [Fact]
    public async Task OutboxBackgroundProcessor_Ctor_ReaderPrecedence_PollInterval_And_NonEmptyContinuation()
    {
        var msgStore = new InMemoryOutboxMessageStore();
        var writerAndReader = new WriterAndReaderStore();
        var writeOnly = new WriteOnlyAuditWriter();

        Action nullOutbox = () => _ = new OutboxBackgroundProcessor(null!, writeOnly);
        nullOutbox.Should().Throw<ArgumentNullException>().WithParameterName("outboxStore");

        Action nullWriter = () => _ = new OutboxBackgroundProcessor(msgStore, null!);
        nullWriter.Should().Throw<ArgumentNullException>().WithParameterName("targetWriter");

        // 1. Explicit reader takes precedence over targetWriter as IAuditRecordReader
        var explicitReader = new StubAuditRecordReader((_, _) =>
            ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false)));
        var rec1 = CreateRecord("t-prec");

        var outboxA = new OutboxAuditStore(msgStore);
        await outboxA.AppendAsync(rec1);

        await using (var procA = new OutboxBackgroundProcessor(msgStore, writerAndReader, batchSize: 10, pollInterval: null, reader: explicitReader))
        {
            (await procA.ProcessPendingBatchAsync()).Should().Be(1);
        }

        explicitReader.Queries.Should().ContainSingle();
        writerAndReader.QueryCallCount.Should().Be(0);

        // 2. Explicit reader is still used when targetWriter does NOT implement IAuditRecordReader
        var msgStoreB = new InMemoryOutboxMessageStore();
        var explicitReaderB = new StubAuditRecordReader((_, _) =>
            ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false)));

        await new OutboxAuditStore(msgStoreB).AppendAsync(CreateRecord("t-wo"));
        await using (var procB = new OutboxBackgroundProcessor(msgStoreB, writeOnly, batchSize: 10, pollInterval: null, reader: explicitReaderB))
        {
            (await procB.ProcessPendingBatchAsync()).Should().Be(1);
        }

        explicitReaderB.Queries.Should().ContainSingle();

        // 3. Explicit long pollInterval is honored (does not fall back to 250ms default)
        var customStore = new CustomOutboxMessageStore();
        int fetchCalls = 0;
        var firstFetchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        customStore.OnFetchPendingAsync = (_, _) =>
        {
            if (Interlocked.Increment(ref fetchCalls) == 1)
            {
                firstFetchDone.TrySetResult();
            }

            return ValueTask.FromResult<IReadOnlyList<OutboxAuditMessage>>(Array.Empty<OutboxAuditMessage>());
        };

        await using (var longPollProc = new OutboxBackgroundProcessor(customStore, writeOnly, batchSize: 10, pollInterval: TimeSpan.FromSeconds(30)))
        {
            longPollProc.Start();
            await firstFetchDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(380);
            fetchCalls.Should().Be(1);
            await longPollProc.StopAsync();
        }

        // 4. Non-zero batch loops immediately without waiting for pollInterval (count == 0 vs != 0)
        var twoMsgStore = new CustomOutboxMessageStore();
        var twoMsgWriter = new WriteOnlyAuditWriter();
        var outboxTwo = new OutboxAuditStore(twoMsgStore);
        await outboxTwo.AppendAsync(CreateRecord("t-loop-1"));
        await outboxTwo.AppendAsync(CreateRecord("t-loop-2"));

        var bothDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        twoMsgWriter.OnAppendAsync = (r, _) =>
        {
            twoMsgWriter.Written.Add(r);
            if (twoMsgWriter.Written.Count >= 2)
            {
                bothDone.TrySetResult();
            }

            return ValueTask.CompletedTask;
        };

        await using var fastLoopProc = new OutboxBackgroundProcessor(twoMsgStore, twoMsgWriter, batchSize: 1, pollInterval: TimeSpan.FromSeconds(30));
        fastLoopProc.Start();
        await bothDone.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await fastLoopProc.StopAsync();
    }

    /// <summary>
    /// Verifies cancellation propagation and failure recovery across
    /// <see cref="OutboxBackgroundProcessor.ProcessPendingBatchAsync"/>, single/batch dispatch, and reader probing.
    /// </summary>
    [Fact]
    public async Task OutboxBackgroundProcessor_CancellationAndErrorHandling_PropagateAndRecoverCleanly()
    {
        // 1. Cancellation after FetchPendingAsync returns triggers cancellation check inside foreach loop
        {
            using var cts = new CancellationTokenSource();
            var customStore = new CustomOutboxMessageStore();
            var writer = new WriteOnlyAuditWriter();
            var innerStore = new InMemoryOutboxMessageStore();
            await new OutboxAuditStore(innerStore).AppendAsync(CreateRecord("t-c1"));
            var seeded = await innerStore.FetchPendingAsync(1);

            customStore.OnFetchPendingAsync = (_, _) =>
            {
                cts.Cancel();
                return ValueTask.FromResult(seeded);
            };

            await using var proc = new OutboxBackgroundProcessor(customStore, writer);
            Func<Task> act = () => proc.ProcessPendingBatchAsync(cts.Token).AsTask();
            await act.Should().ThrowAsync<OperationCanceledException>();
            writer.Written.Should().BeEmpty();
            customStore.MarkProcessedCalls.Should().Be(0);
        }

        // 2. Single append throws OperationCanceledException when token is cancelled -> propagated, not marked failed/processed
        {
            using var cts = new CancellationTokenSource();
            var customStore = new CustomOutboxMessageStore();
            var writer = new WriteOnlyAuditWriter
            {
                OnAppendAsync = (_, _) =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }
            };
            await new OutboxAuditStore(customStore).AppendAsync(CreateRecord("t-c2"));

            await using var proc = new OutboxBackgroundProcessor(customStore, writer);
            Func<Task> act = () => proc.ProcessPendingBatchAsync(cts.Token).AsTask();
            await act.Should().ThrowAsync<OperationCanceledException>();
            customStore.MarkProcessedCalls.Should().Be(0);
            customStore.MarkFailedCalls.Should().Be(0);
        }

        // 3. Batch append throws OperationCanceledException when token is cancelled -> propagated, not marked failed/processed
        {
            using var cts = new CancellationTokenSource();
            var customStore = new CustomOutboxMessageStore();
            var writer = new WriteOnlyAuditWriter
            {
                OnAppendBatchAsync = (_, _) =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }
            };
            await new OutboxAuditStore(customStore).AppendBatchAsync(new[] { CreateRecord("t-c3a"), CreateRecord("t-c3b") });

            await using var proc = new OutboxBackgroundProcessor(customStore, writer);
            Func<Task> act = () => proc.ProcessPendingBatchAsync(cts.Token).AsTask();
            await act.Should().ThrowAsync<OperationCanceledException>();
            customStore.MarkProcessedCalls.Should().Be(0);
            customStore.MarkFailedCalls.Should().Be(0);
        }

        // 4. Reader probe throws OperationCanceledException when token is cancelled -> propagated without calling writer
        {
            using var cts = new CancellationTokenSource();
            var customStore = new CustomOutboxMessageStore();
            var writer = new WriteOnlyAuditWriter();
            var reader = new StubAuditRecordReader((_, _) =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
            await new OutboxAuditStore(customStore).AppendAsync(CreateRecord("t-c4"));

            await using var proc = new OutboxBackgroundProcessor(customStore, writer, reader: reader);
            Func<Task> act = () => proc.ProcessPendingBatchAsync(cts.Token).AsTask();
            await act.Should().ThrowAsync<OperationCanceledException>();
            writer.Written.Should().BeEmpty();
        }

        // 5. MarkFailedAsync throws OperationCanceledException when token is cancelled -> propagated
        {
            using var cts = new CancellationTokenSource();
            var customStore = new CustomOutboxMessageStore
            {
                OnMarkFailedAsync = (_, _, _) =>
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }
            };
            var writer = new WriteOnlyAuditWriter
            {
                OnAppendAsync = (_, _) => throw new InvalidOperationException("append failed")
            };
            await new OutboxAuditStore(customStore).AppendAsync(CreateRecord("t-c5"));

            await using var proc = new OutboxBackgroundProcessor(customStore, writer);
            Func<Task> act = () => proc.ProcessPendingBatchAsync(cts.Token).AsTask();
            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        // 6. MarkFailedAsync transient non-cancellation error does not abort remaining messages in batch
        {
            var customStore = new CustomOutboxMessageStore();
            var outbox = new OutboxAuditStore(customStore);
            var badRecord = CreateRecord("t-c6");
            var goodRecord = CreateRecord("t-c6");
            await outbox.AppendAsync(badRecord);
            await outbox.AppendAsync(goodRecord);

            customStore.OnMarkFailedAsync = (_, _, _) => throw new InvalidOperationException("mark failed error");
            var writer = new WriteOnlyAuditWriter
            {
                OnAppendAsync = (r, _) =>
                {
                    if (r.Id == badRecord.Id)
                    {
                        throw new InvalidOperationException("bad record write failure");
                    }

                    return ValueTask.CompletedTask;
                }
            };

            await using var proc = new OutboxBackgroundProcessor(customStore, writer);
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);
            customStore.MarkFailedCalls.Should().Be(1);
            customStore.MarkProcessedCalls.Should().Be(1);
        }
    }

    /// <summary>
    /// Verifies single and batch idempotent replay tracking, partial-persisted batch filtering,
    /// early break on unpersisted batch recovery, and null-reader behavior.
    /// </summary>
    [Fact]
    public async Task OutboxBackgroundProcessor_Idempotency_SingleBatchAndNullReader_AllPathsVerified()
    {
        // 1. Single record already in _reader -> TrackDispatched prevents second QueryAsync on replay
        {
            var msgStore = new InMemoryOutboxMessageStore();
            var outbox = new OutboxAuditStore(msgStore);
            var writer = new WriteOnlyAuditWriter();
            var rec = CreateRecord("t-id1");
            var reader = new StubAuditRecordReader((_, _) =>
                ValueTask.FromResult(new AuditQueryResult(new[] { rec }, null, false)));

            await outbox.AppendAsync(rec);
            await using var proc = new OutboxBackgroundProcessor(msgStore, writer, reader: reader);
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);
            writer.Written.Should().BeEmpty();

            await outbox.AppendAsync(rec);
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);
            reader.Queries.Should().ContainSingle();
        }

        // 2. Single record normal write -> TrackDispatched prevents second QueryAsync and second AppendAsync
        {
            var msgStore = new InMemoryOutboxMessageStore();
            var outbox = new OutboxAuditStore(msgStore);
            var writer = new WriteOnlyAuditWriter();
            var reader = new StubAuditRecordReader((_, _) =>
                ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false)));

            var rec = CreateRecord("t-id2");
            await outbox.AppendAsync(rec);

            await using var proc = new OutboxBackgroundProcessor(msgStore, writer, reader: reader);
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);
            await outbox.AppendAsync(rec);
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);

            writer.Written.Should().ContainSingle();
            reader.Queries.Should().ContainSingle();
        }

        // 3. Single record ambiguous commit recovery -> marks processed (returns 1) AND tracks dispatched ID
        {
            var msgStore = new InMemoryOutboxMessageStore();
            var outbox = new OutboxAuditStore(msgStore);
            var rec = CreateRecord("t-id3");
            bool persisted = false;
            var writer = new WriteOnlyAuditWriter
            {
                OnAppendAsync = (_, _) =>
                {
                    persisted = true;
                    throw new IOException("connection dropped after commit");
                }
            };
            var reader = new StubAuditRecordReader((_, _) =>
                ValueTask.FromResult(new AuditQueryResult(
                    persisted ? new[] { rec } : Array.Empty<AuditRecord>(),
                    null,
                    false)));

            await outbox.AppendAsync(rec);
            await using var proc = new OutboxBackgroundProcessor(msgStore, writer, reader: reader);
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);
            msgStore.ProcessedCount.Should().Be(1);
            msgStore.PendingCount.Should().Be(0);

            await outbox.AppendAsync(rec);
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);
            reader.Queries.Should().HaveCount(2);
        }

        // 4. Batch with one persisted + one new -> only new record sent to AppendBatchAsync; all-persisted skips AppendBatchAsync
        {
            var msgStore = new InMemoryOutboxMessageStore();
            var outbox = new OutboxAuditStore(msgStore);
            var writer = new WriteOnlyAuditWriter();
            var rPersisted = CreateRecord("t-id4");
            var rNew = CreateRecord("t-id4");
            var reader = new StubAuditRecordReader((_, _) =>
                ValueTask.FromResult(new AuditQueryResult(new[] { rPersisted }, null, false)));

            await outbox.AppendBatchAsync(new[] { rPersisted, rNew });
            await using var proc = new OutboxBackgroundProcessor(msgStore, writer, reader: reader);
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);
            writer.Written.Select(r => r.Id).Should().Equal(rNew.Id);

            // Second batch where all records are already tracked/persisted -> AppendBatchAsync must not be called
            int batchCalls = 0;
            writer.OnAppendBatchAsync = (_, _) =>
            {
                batchCalls++;
                return ValueTask.CompletedTask;
            };
            await outbox.AppendBatchAsync(new[] { rPersisted, rNew });
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);
            batchCalls.Should().Be(0);
        }

        // 5. Normal batch write success -> TrackDispatched populates all IDs in batch
        {
            var msgStore = new InMemoryOutboxMessageStore();
            var outbox = new OutboxAuditStore(msgStore);
            var writer = new WriteOnlyAuditWriter();
            var reader = new StubAuditRecordReader((_, _) =>
                ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false)));

            var b1 = CreateRecord("t-id5");
            var b2 = CreateRecord("t-id5");
            await outbox.AppendBatchAsync(new[] { b1, b2 });

            await using var proc = new OutboxBackgroundProcessor(msgStore, writer, reader: reader);
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);
            await outbox.AppendBatchAsync(new[] { b1, b2 });
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);

            writer.Written.Select(r => r.Id).Should().Equal(b1.Id, b2.Id);
            reader.Queries.Should().HaveCount(2);
        }

        // 6. Batch failure where first record is NOT persisted -> breaks early without querying second, rethrows, marks failed
        {
            var msgStore = new InMemoryOutboxMessageStore();
            var outbox = new OutboxAuditStore(msgStore);
            var p1 = CreateRecord("t-id6");
            var p2 = CreateRecord("t-id6");
            var writer = new WriteOnlyAuditWriter
            {
                OnAppendBatchAsync = (_, _) => throw new InvalidOperationException("batch write failed")
            };
            var reader = new StubAuditRecordReader((_, _) =>
                ValueTask.FromResult(new AuditQueryResult(new[] { p2 }, null, false)));

            await outbox.AppendBatchAsync(new[] { p1, p2 });
            await using var proc = new OutboxBackgroundProcessor(msgStore, writer, reader: reader);
            (await proc.ProcessPendingBatchAsync()).Should().Be(0);
            msgStore.PendingCount.Should().Be(1);
            msgStore.ProcessedCount.Should().Be(0);
            var pending = await msgStore.FetchPendingAsync(1);
            pending[0].RetryCount.Should().Be(1);
        }

        {
            var msgStore = new InMemoryOutboxMessageStore();
            var outbox = new OutboxAuditStore(msgStore);
            var u1 = CreateRecord("t-id6b");
            var u2 = CreateRecord("t-id6b");
            var writer = new WriteOnlyAuditWriter
            {
                OnAppendBatchAsync = (_, _) => throw new InvalidOperationException("batch write failed")
            };
            var reader = new StubAuditRecordReader((_, _) =>
                ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false)));

            await outbox.AppendBatchAsync(new[] { u1, u2 });
            await using var proc = new OutboxBackgroundProcessor(msgStore, writer, reader: reader);
            (await proc.ProcessPendingBatchAsync()).Should().Be(0);
            // 2 pre-dispatch queries + 1 catch query (early break on u1 without querying u2!) = 3 total
            reader.Queries.Should().HaveCount(3);
        }

        // 7. Batch ambiguous commit recovery -> TrackDispatched tracks all recovered pendingRecords
        {
            var msgStore = new InMemoryOutboxMessageStore();
            var outbox = new OutboxAuditStore(msgStore);
            var a1 = CreateRecord("t-id7");
            var a2 = CreateRecord("t-id7");
            bool persisted = false;
            var writer = new WriteOnlyAuditWriter
            {
                OnAppendBatchAsync = (_, _) =>
                {
                    persisted = true;
                    throw new IOException("batch drop after commit");
                }
            };
            var reader = new StubAuditRecordReader((_, _) =>
                ValueTask.FromResult(new AuditQueryResult(
                    persisted ? new[] { a1, a2 } : Array.Empty<AuditRecord>(),
                    null,
                    false)));

            await outbox.AppendBatchAsync(new[] { a1, a2 });
            await using var proc = new OutboxBackgroundProcessor(msgStore, writer, reader: reader);
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);

            await outbox.AppendBatchAsync(new[] { a1, a2 });
            (await proc.ProcessPendingBatchAsync()).Should().Be(1);
            // 2 pre-dispatch + 2 catch recovery + 0 on replay = 4
            reader.Queries.Should().HaveCount(4);
        }

        // 8. Null reader: _dispatchedIds hit skips writer, and writer failure marks message failed cleanly
        {
            var msgStore = new InMemoryOutboxMessageStore();
            var outbox = new OutboxAuditStore(msgStore);
            var writer = new WriteOnlyAuditWriter();
            var ok = CreateRecord("t-null-r");
            var failing = CreateRecord("t-null-r");
            writer.OnAppendAsync = (r, _) =>
            {
                if (r.Id == failing.Id)
                {
                    throw new InvalidOperationException("write failure with null reader");
                }

                writer.Written.Add(r);
                return ValueTask.CompletedTask;
            };

            await outbox.AppendAsync(ok);
            await outbox.AppendAsync(ok);
            await outbox.AppendAsync(failing);

            await using var proc = new OutboxBackgroundProcessor(msgStore, writer, reader: null);
            (await proc.ProcessPendingBatchAsync()).Should().Be(2);
            writer.Written.Should().ContainSingle(r => r.Id == ok.Id);
            msgStore.PendingCount.Should().Be(1);
        }
    }

    [Fact]
    public async Task OutboxBackgroundProcessor_DispatchedIdCache_EvictsExactlyAbove4096Entries()
    {
        var msgStore = new InMemoryOutboxMessageStore();
        var outbox = new OutboxAuditStore(msgStore);
        var writer = new WriteOnlyAuditWriter();

        var r0 = CreateRecord("t-evict");
        var middleBatch = new List<AuditRecord>(4095);
        for (int i = 0; i < 4095; i++)
        {
            middleBatch.Add(CreateRecord("t-evict"));
        }

        var r4096 = CreateRecord("t-evict");

        await outbox.AppendAsync(r0);
        await outbox.AppendAsync(r0); // Duplicate call exercises !_dispatchedIds.Add(id) early return
        await outbox.AppendBatchAsync(middleBatch);

        await using var proc = new OutboxBackgroundProcessor(msgStore, writer, batchSize: 10, reader: null);
        (await proc.ProcessPendingBatchAsync()).Should().Be(3);

        // At 4096 unique entries, r0 must STILL be cached -> replay does NOT write r0 again
        await outbox.AppendAsync(r0);
        (await proc.ProcessPendingBatchAsync()).Should().Be(1);
        writer.WriteCountsById[r0.Id].Should().Be(1);

        // 4097th unique entry evicts r0 from _dispatchedIds
        await outbox.AppendAsync(r4096);
        (await proc.ProcessPendingBatchAsync()).Should().Be(1);

        // Replay r0 now -> evicted, so writer receives r0 a second time
        await outbox.AppendAsync(r0);
        (await proc.ProcessPendingBatchAsync()).Should().Be(1);
        writer.WriteCountsById[r0.Id].Should().Be(2);
    }

    /// <summary>
    /// Verifies <see cref="OutboxBackgroundProcessor.Start"/> idempotency,
    /// <see cref="OutboxBackgroundProcessor.StopAsync"/> awaiting in-flight work, cancellation while
    /// backing off after loop exceptions, and synchronous <see cref="OutboxBackgroundProcessor.Dispose"/> cancellation.
    /// </summary>
    [Fact]
    public async Task OutboxBackgroundProcessor_Lifecycle_StartIdempotency_StopAwait_ErrorBackoff_And_SyncDispose()
    {
        // 1. Start() is idempotent and StopAsync waits for in-flight batch
        {
            var customStore = new CustomOutboxMessageStore();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            customStore.OnFetchPendingAsync = async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return Array.Empty<OutboxAuditMessage>();
            };

            await using var proc = new OutboxBackgroundProcessor(customStore, new WriteOnlyAuditWriter(), pollInterval: TimeSpan.FromSeconds(30));
            var workerField = typeof(OutboxBackgroundProcessor).GetField(
                "_workerTask",
                BindingFlags.NonPublic | BindingFlags.Instance)!;

            proc.Start();
            var firstTask = workerField.GetValue(proc);
            proc.Start();
            var secondTask = workerField.GetValue(proc);
            secondTask.Should().BeSameAs(firstTask);

            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var stopTask = proc.StopAsync().AsTask();
            stopTask.IsCompleted.Should().BeFalse();

            release.SetResult();
            await stopTask.WaitAsync(TimeSpan.FromSeconds(2));
            stopTask.IsCompleted.Should().BeTrue();
        }

        // 2. Cancellation while waiting in catch(Exception) backoff exits cleanly
        {
            var customStore = new CustomOutboxMessageStore();
            var threwTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            customStore.OnFetchPendingAsync = (_, _) =>
            {
                threwTcs.TrySetResult();
                throw new InvalidOperationException("transient poll error");
            };

            await using var proc = new OutboxBackgroundProcessor(customStore, new WriteOnlyAuditWriter(), pollInterval: TimeSpan.FromSeconds(30));
            proc.Start();
            await threwTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Delay(25);
            await proc.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        }

        // 3. Synchronous Dispose() directly cancels the active background loop token
        {
            var customStore = new CustomOutboxMessageStore();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            customStore.OnFetchPendingAsync = async (_, ct) =>
            {
                await using var reg = ct.Register(() => cancelled.TrySetResult());
                entered.TrySetResult();
                await cancelled.Task.ConfigureAwait(false);
                return Array.Empty<OutboxAuditMessage>();
            };

            var proc = new OutboxBackgroundProcessor(customStore, new WriteOnlyAuditWriter(), pollInterval: TimeSpan.FromSeconds(30));
            proc.Start();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            proc.Dispose();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
            proc.Dispose();
        }
    }
}
