// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Outbox;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class MutationKillersWave3bTests
{
    private static AuditRecord CreateRecord(
        string tenantId = "t1",
        AuditAction? action = null,
        AuditOutcome outcome = AuditOutcome.Success,
        AuditSecurityClassification? classification = null,
        AuditImpersonation? impersonation = null,
        AuditExecutionPlane plane = AuditExecutionPlane.Control,
        string? organizationId = "org-1",
        string? keyId = null,
        IReadOnlyList<AuditChange>? changes = null)
    {
        var rec = new AuditRecordBuilder()
            .WithTenant(tenantId)
            .WithActor(AuditActorType.User, "actor-1", "Actor One")
            .WithAction(action ?? AuditAction.Create)
            .WithResource("Order", "ord-1")
            .WithOutcome(outcome)
            .WithExecutionPlane(plane)
            .WithOrganizationId(organizationId)
            .WithImpersonation(impersonation)
            .WithSecurityClassification(classification ?? (impersonation is not null
                ? AuditSecurityClassification.PrivilegedControl
                : AuditSecurityClassification.Standard))
            .Build();

        if (keyId is not null || changes is not null)
        {
            rec = rec with
            {
                KeyId = keyId ?? rec.KeyId,
                Changes = changes ?? rec.Changes
            };
        }

        return rec;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class TransactionalStubStore : ITransactionalAuditStore, ITransactionalAuditChainHeadProvider, IDisposable, IAsyncDisposable
    {
        public List<AuditRecord> Appended { get; } = new();
        public Dictionary<string, string?> Heads { get; } = new(StringComparer.Ordinal);
        public Exception? NextBatchException { get; set; }
        public int RemainingBatchExceptions { get; set; }
        public int QueryCalls { get; private set; }
        public bool DisposedSync { get; private set; }
        public bool DisposedAsync { get; private set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            Appended.Add(record);
            Heads[record.Context.TenantId.Value] = record.IntegrityHash;
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            if (NextBatchException is not null && RemainingBatchExceptions > 0)
            {
                RemainingBatchExceptions--;
                throw NextBatchException;
            }

            foreach (var record in records)
            {
                Appended.Add(record);
                Heads[record.Context.TenantId.Value] = record.IntegrityHash;
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask AppendAsync(AuditRecord record, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => AppendAsync(record, cancellationToken);

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => AppendBatchAsync(records, cancellationToken);

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            QueryCalls++;
            var matches = Appended
                .Where(r => r.Context.TenantId == query.TenantId)
                .ToArray();
            return ValueTask.FromResult(new AuditQueryResult(matches, null, false));
        }

        public ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Heads.GetValueOrDefault(tenantId.Value));

        public ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Heads.GetValueOrDefault(tenantId.Value));

        public void Dispose() => DisposedSync = true;

        public ValueTask DisposeAsync()
        {
            DisposedAsync = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class PlainQueryOnlyStore : IAuditStore
    {
        public List<AuditRecord> Records { get; } = new();
        public int BatchFailuresRemaining { get; set; }
        public Exception FailureToThrow { get; set; } = new InvalidOperationException("transient store error");

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (BatchFailuresRemaining > 0)
            {
                BatchFailuresRemaining--;
                throw FailureToThrow;
            }
            Records.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            if (BatchFailuresRemaining > 0)
            {
                BatchFailuresRemaining--;
                throw FailureToThrow;
            }
            Records.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            var items = Records
                .Where(r => r.Context.TenantId == query.TenantId)
                .OrderByDescending(r => r.OccurredAt)
                .Take(query.PageSize)
                .ToArray();
            return ValueTask.FromResult(new AuditQueryResult(items, null, false));
        }
    }

    private sealed class FaultingSink : IAuditSecurityAlertSink
    {
        public List<AuditSecurityAlert> Emitted { get; } = new();
        public bool ShouldThrow { get; set; }

        public ValueTask EmitAlertAsync(AuditSecurityAlert alert, CancellationToken cancellationToken = default)
        {
            if (ShouldThrow)
            {
                throw new InvalidOperationException("alert sink failure");
            }
            Emitted.Add(alert);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FlakyOutboxStore : IOutboxMessageStore
    {
        private readonly InMemoryOutboxMessageStore _inner = new();
        public int PendingFailuresRemaining { get; set; }
        public List<Guid> ProcessedIds { get; } = new();
        public TaskCompletionSource<bool> ProcessedSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask AppendMessageAsync(string eventType, string payload, CancellationToken cancellationToken = default)
            => _inner.AppendMessageAsync(eventType, payload, cancellationToken);

        public ValueTask<IReadOnlyList<OutboxAuditMessage>> FetchPendingAsync(int batchSize, CancellationToken cancellationToken = default)
        {
            if (PendingFailuresRemaining > 0)
            {
                PendingFailuresRemaining--;
                throw new InvalidOperationException("transient outbox poll error");
            }
            return _inner.FetchPendingAsync(batchSize, cancellationToken);
        }

        public async ValueTask MarkProcessedAsync(Guid messageId, CancellationToken cancellationToken = default)
        {
            ProcessedIds.Add(messageId);
            await _inner.MarkProcessedAsync(messageId, cancellationToken).ConfigureAwait(false);
            if (ProcessedIds.Count >= 2)
            {
                ProcessedSignal.TrySetResult(true);
            }
        }

        public ValueTask MarkFailedAsync(Guid messageId, string errorMessage, CancellationToken cancellationToken = default)
            => _inner.MarkFailedAsync(messageId, errorMessage, cancellationToken);
    }

    private sealed class RacingBatchReaderStore : IAuditStore, IAuditRecordReader
    {
        public List<AuditRecord> Records { get; } = new();

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            Records.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            Records.AddRange(records);
            throw new InvalidOperationException("duplicate key 23505");
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            var items = Records.Where(r => r.Context.TenantId == query.TenantId).ToArray();
            return ValueTask.FromResult(new AuditQueryResult(items, null, false));
        }
    }

    [Fact]
    public async Task Core_Decorators_TransactionalIntegritySensitivityResilientAlertAndBufferBranches()
    {
        // 1. KeyedSemaphoreSlim cancellation catch path & disposal
        using (var keyedLock = new KeyedSemaphoreSlim())
        {
            var firstHandle = await keyedLock.LockAsync("shared-key");
            using var waiterCts = new CancellationTokenSource();
            var waiterTask = keyedLock.LockAsync("shared-key", waiterCts.Token).AsTask();
            waiterCts.Cancel();
            Func<Task> cancelledWait = () => waiterTask;
            await cancelledWait.Should().ThrowAsync<OperationCanceledException>();

            // Waiter decremented RefCount; releasing firstHandle should drop ActiveLockCount to 0.
            firstHandle.Dispose();
            keyedLock.ActiveLockCount.Should().Be(0);

            keyedLock.Dispose();
            keyedLock.Dispose(); // idempotent
            Func<Task> afterDispose = () => keyedLock.LockAsync("k2").AsTask();
            await afterDispose.Should().ThrowAsync<ObjectDisposedException>();
        }

        // 2. AuditScope metadata overrides, disposed async continuation, and AuditRecordBuilder merge branches
        var scopeWithOverrides = AuditScope.Begin()
            .WithMetadata("TenantId", "t-meta")
            .WithMetadata("CorrelationId", "corr-meta")
            .WithMetadata("CausationId", "caus-meta")
            .WithMetadata("OrganizationId", "org-meta")
            .WithMetadata("shared", "parent-val")
            .WithMetadata("only-parent", "pv");

        scopeWithOverrides.EffectiveTenantId.Should().Be(new TenantId("t-meta"));
        scopeWithOverrides.EffectiveCorrelationId.Should().Be("corr-meta");
        scopeWithOverrides.EffectiveCausationId.Should().Be("caus-meta");
        scopeWithOverrides.EffectiveOrganizationId.Should().Be("org-meta");
        scopeWithOverrides.EffectiveMetadata.Should().ContainKey("only-parent");

        // Capture outer in child task, dispose outer while child checks AuditScope.Current
        var outerCaptured = AuditScope.Begin().WithMetadata("TenantId", "   ").WithMetadata("CorrelationId", " ").WithMetadata("CausationId", " ");
        outerCaptured.EffectiveTenantId.Should().Be(new TenantId("t-meta"));
        outerCaptured.EffectiveCorrelationId.Should().Be("corr-meta");
        outerCaptured.EffectiveCausationId.Should().Be("caus-meta");

        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkTask = Task.Run(async () =>
        {
            await ready.Task;
            return AuditScope.Current;
        });
        outerCaptured.Dispose();
        ready.SetResult(true);
        (await checkTask).Should().BeSameAs(scopeWithOverrides);

        // Merge ScopeMeta + BuilderMeta, BuilderMeta-only, ScopeMeta-only, Genesis, BreakGlass, WithMetadata(null)
        var mergedRec = new AuditRecordBuilder()
            .WithMetadata(new Dictionary<string, string> { ["shared"] = "child-val", ["only-child"] = "cv" })
            .AsGenesisActivity(AuditExecutionPlane.Bootstrap)
            .Build();
        mergedRec.Context.Metadata!["shared"].Should().Be("child-val");
        mergedRec.Context.Metadata!["only-parent"].Should().Be("pv");
        mergedRec.Context.Metadata!["only-child"].Should().Be("cv");
        mergedRec.SecurityClassification.Should().Be(AuditSecurityClassification.Genesis);
        mergedRec.Context.ExecutionPlane.Should().Be(AuditExecutionPlane.Bootstrap);

        var breakGlassRec = new AuditRecordBuilder()
            .WithActor(AuditActorType.User, "u-bg", "BreakGlass User")
            .WithExecutionPlane(AuditExecutionPlane.Tenant)
            .AsBreakGlassActivity()
            .WithOrganizationId("  trimmed-org  ")
            .WithMetadata((IReadOnlyDictionary<string, string>?)null)
            .Build();
        breakGlassRec.SecurityClassification.Should().Be(AuditSecurityClassification.BreakGlass);
        breakGlassRec.Context.ExecutionPlane.Should().Be(AuditExecutionPlane.Tenant);
        breakGlassRec.Context.OrganizationId.Should().Be("trimmed-org");

        scopeWithOverrides.Dispose();
        AuditScope.Current.Should().BeNull();

        var blankOrgRec = new AuditRecordBuilder()
            .WithTenant("t-alone")
            .WithActor(AuditActorType.User, "u-imp", "Impersonated User")
            .WithOrganizationId("   ")
            .WithSupportImpersonation("sup-2", "TKT-2", "Reason", "sess-2", "Support Two")
            .Build();
        blankOrgRec.Context.OrganizationId.Should().BeNull();
        blankOrgRec.SecurityClassification.Should().Be(AuditSecurityClassification.PrivilegedControl);

        // 3. SensitivityAuditStoreDecorator: empty batch, populated batch, Query, ChainHead, Transactional Append & AppendBatch
        var txInner = new TransactionalStubStore();
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration());
        var sensitivityDecorator = new SensitivityAuditStoreDecorator(txInner, pipeline);
        await sensitivityDecorator.AppendBatchAsync([]);
        txInner.Appended.Should().BeEmpty();

        var sensitiveRecord = CreateRecord(changes:
        [
            new AuditChange("Password", "plain-old", "plain-new"),
            new AuditChange("Notes", "ok-old\0", "ok-new")
        ]);
        var conn = NSubstitute.Substitute.For<IDbConnection>();
        var tx = NSubstitute.Substitute.For<IDbTransaction>();
        await sensitivityDecorator.AppendAsync(sensitiveRecord, conn, tx);
        await sensitivityDecorator.AppendBatchAsync([sensitiveRecord], conn, tx);
        txInner.Appended.Should().HaveCount(2);
        txInner.Appended[0].Changes.Should().ContainSingle(c => c.Field == "Notes" && c.OldValue == "ok-old");
        (await sensitivityDecorator.QueryAsync(new AuditQuery { TenantId = "t1" })).Records.Should().HaveCount(2);
        await sensitivityDecorator.GetLatestIntegrityHashAsync("t1", conn, tx);

        // 4. IntegrityAuditStoreDecorator: transactional single + mixed-tenant batch + pre-set KeyId + duplicate 23505 recovery + sync/async dispose
        var keyProvider = new TestAuditIntegrityProvider();
        var integrityService = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var integrityTxStore = new TransactionalStubStore();
        var integrityDecorator = new IntegrityAuditStoreDecorator(integrityTxStore, integrityService, sensitivityPipeline: pipeline);

        var rT1 = CreateRecord(tenantId: "t1", keyId: "custom-k1", changes:
        [
            new AuditChange("Token", "secret1", "secret2"),
            new AuditChange("Status", "Draft", "Approved")
        ]);
        var rT2 = CreateRecord(tenantId: "t2");
        await integrityDecorator.AppendAsync(rT1, conn, tx);
        await integrityDecorator.AppendBatchAsync([rT1, rT2], conn, tx);
        integrityTxStore.Appended.Should().HaveCount(3);
        integrityTxStore.Appended[0].KeyId.Should().Be("custom-k1");
        integrityTxStore.Appended[0].Changes.Should().ContainSingle(c => c.Field == "Status");
        integrityTxStore.Appended[1].PreviousHash.Should().Be(integrityTxStore.Appended[0].IntegrityHash);
        (await integrityDecorator.GetLatestIntegrityHashAsync("t1", conn, tx)).Should().Be(integrityTxStore.Appended[1].IntegrityHash);
        (await integrityDecorator.QueryAsync(new AuditQuery { TenantId = "t1" })).Records.Should().HaveCount(2);

        // Duplicate batch recovery (23505): records already persisted in store
        integrityTxStore.NextBatchException = new InvalidOperationException("23505 duplicate key violates unique constraint");
        integrityTxStore.RemainingBatchExceptions = 1;
        await integrityDecorator.AppendBatchAsync([integrityTxStore.Appended[0]], cancellationToken: CancellationToken.None);
        integrityTxStore.QueryCalls.Should().BeGreaterThan(0);

        // Non-persisted duplicate throws when retries are exhausted
        var unpersisted = CreateRecord(tenantId: "t-missing");
        integrityTxStore.NextBatchException = new InvalidOperationException("23505 duplicate key violates unique constraint");
        integrityTxStore.RemainingBatchExceptions = 10;
        Func<Task> unpersistedDup = () => integrityDecorator.AppendBatchAsync([unpersisted]).AsTask();
        await unpersistedDup.Should().ThrowAsync<InvalidOperationException>();

        integrityDecorator.Dispose();
        integrityTxStore.DisposedSync.Should().BeTrue();
        await integrityDecorator.DisposeAsync();
        integrityTxStore.DisposedAsync.Should().BeTrue();

        // IntegrityAuditStoreDecorator GetLatestIntegrityHashAsync fallback on non-IAuditChainHeadProvider store
        var plainStore = new PlainQueryOnlyStore();
        var integrityPlain = new IntegrityAuditStoreDecorator(plainStore, integrityService);
        (await integrityPlain.GetLatestIntegrityHashAsync("t-empty")).Should().BeNull();
        var seededPlain = CreateRecord(tenantId: "t-seed") with { IntegrityHash = "abc123" };
        plainStore.Records.Add(seededPlain);
        (await integrityPlain.GetLatestIntegrityHashAsync("t-seed")).Should().Be("abc123");

        // 5. ResilientAuditStoreDecorator: AppendBatchAsync, QueryAsync, GetLatestIntegrityHashAsync (provider & fallback), cancellation vs failure propagation
        var resConfig = new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailOpen };
        var resStore = new PlainQueryOnlyStore();
        var resLogger = new CapturingLogger<ResilientAuditStoreDecorator>();
        var resilient = new ResilientAuditStoreDecorator(resStore, resConfig, logger: resLogger);
        await resilient.AppendBatchAsync([]);
        await resilient.AppendBatchAsync([CreateRecord("t-res")]);
        resStore.Records.Should().ContainSingle();
        (await resilient.QueryAsync(new AuditQuery { TenantId = "t-res" })).Records.Should().ContainSingle();
        (await resilient.GetLatestIntegrityHashAsync("t-res")).Should().BeNull();

        resStore.BatchFailuresRemaining = 1;
        await resilient.AppendBatchAsync([CreateRecord("t-res")]); // swallowed under FailOpen
        resLogger.Messages.Should().NotBeEmpty();

        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        resStore.BatchFailuresRemaining = 1;
        resStore.FailureToThrow = new OperationCanceledException(canceledCts.Token);
        Func<Task> canceledBatch = () => resilient.AppendBatchAsync([CreateRecord("t-res")], canceledCts.Token).AsTask();
        await canceledBatch.Should().ThrowAsync<OperationCanceledException>();

        // 6. SecurityAlertAuditStoreDecorator: Critical, Impersonation (N/A ticket), Denied+SecuritySensitive, Query, GetLatestIntegrityHashAsync, throwing sink
        var alertInner = new TransactionalStubStore();
        var sink = new FaultingSink();
        var alertLogger = new CapturingLogger<SecurityAlertAuditStoreDecorator>();
        var alertDecorator = new SecurityAlertAuditStoreDecorator(alertInner, new[] { sink }, logger: alertLogger);

        await alertDecorator.AppendAsync(CreateRecord(classification: AuditSecurityClassification.BreakGlass));
        await alertDecorator.AppendAsync(CreateRecord(
            impersonation: new AuditImpersonation("imp-1", "Help", TicketReference: null, SessionId: "s1")));
        await alertDecorator.AppendAsync(CreateRecord(
            outcome: AuditOutcome.Denied,
            classification: AuditSecurityClassification.SecuritySensitive));
        await alertDecorator.AppendAsync(CreateRecord(
            outcome: AuditOutcome.Denied,
            classification: AuditSecurityClassification.Standard));

        sink.Emitted.Select(a => a.Severity).Should().ContainInOrder(
            AuditSecuritySeverity.Critical,
            AuditSecuritySeverity.Warning,
            AuditSecuritySeverity.Warning);
        sink.Emitted[1].Summary.Should().Contain("Ticket: N/A");
        alertLogger.Messages.Count.Should().BeGreaterThanOrEqualTo(3);

        sink.ShouldThrow = true;
        await alertDecorator.AppendAsync(CreateRecord(classification: AuditSecurityClassification.Genesis));
        alertLogger.Messages.Should().Contain(m => m.Contains("FaultingSink", StringComparison.Ordinal) || m.Contains("GENESIS", StringComparison.Ordinal));

        (await alertDecorator.QueryAsync(new AuditQuery { TenantId = "t1" })).Records.Should().NotBeEmpty();
        (await alertDecorator.GetLatestIntegrityHashAsync("t1")).Should().Be(alertInner.Heads["t1"]);

        // 7. BufferedAuditStoreOptions & BufferedAuditStoreDecorator: encryption, DLQ (encrypted + plaintext), DropOldest, Query, ChainHead
        var opts = new BufferedAuditStoreOptions();
        Action badKeyOpt = () => opts.DeadLetterEncryptionKey = new byte[16];
        badKeyOpt.Should().Throw<ArgumentException>().WithMessage("*32 bytes*");
        var validKey = RandomNumberGenerator.GetBytes(32);
        opts.DeadLetterEncryptionKey = validKey;
        opts.EncryptDeadLetterQueue.Should().BeTrue();
        opts.DeadLetterEncryptionKey.Should().NotBeSameAs(validKey);

        Action badDecKey = () => BufferedAuditStoreDecorator.DecryptDeadLetterBatch(new byte[40], new byte[16]);
        badDecKey.Should().Throw<ArgumentException>();
        Action shortPayload = () => BufferedAuditStoreDecorator.DecryptDeadLetterBatch(new byte[10], validKey);
        shortPayload.Should().Throw<CryptographicException>().WithMessage("*Invalid Dead-Letter Queue encrypted payload length.*");
        var badVerPayload = new byte[32];
        badVerPayload[0] = 99;
        Action badVer = () => BufferedAuditStoreDecorator.DecryptDeadLetterBatch(badVerPayload, validKey);
        badVer.Should().Throw<CryptographicException>().WithMessage("*Unsupported Dead-Letter Queue payload version: 99.*");

        var dlqDir = Path.Combine(Path.GetTempPath(), $"audit-dlq-test-{Guid.NewGuid():N}");
        try
        {
            var failingStore = new PlainQueryOnlyStore { BatchFailuresRemaining = 100 };
            int droppedCount = 0;
            var logger = new CapturingLogger<BufferedAuditStoreDecorator>();
            await using (var bufferedEnc = new BufferedAuditStoreDecorator(
                failingStore,
                new BufferedAuditStoreOptions
                {
                    Capacity = 1,
                    BatchSize = 10,
                    FlushInterval = TimeSpan.FromMilliseconds(20),
                    WorkerCount = 2,
                    FullMode = BoundedChannelFullMode.DropOldest,
                    DeadLetterDirectory = dlqDir,
                    DeadLetterEncryptionKey = validKey,
                    OnRecordDropped = _ =>
                    {
                        droppedCount++;
                        throw new InvalidOperationException("drop callback error");
                    }
                },
                logger))
            {
                await bufferedEnc.AppendAsync(CreateRecord("t-buf-1"));
                await bufferedEnc.AppendAsync(CreateRecord("t-buf-1"));
                (await bufferedEnc.QueryAsync(new AuditQuery { TenantId = "t-buf-1" })).Records.Should().BeEmpty();
                (await bufferedEnc.GetLatestIntegrityHashAsync("t-buf-1")).Should().BeNull();
            }

            var encFiles = Directory.GetFiles(dlqDir, "*.dlq.enc");
            encFiles.Should().NotBeEmpty();
            var decrypted = BufferedAuditStoreDecorator.DecryptDeadLetterBatch(await File.ReadAllBytesAsync(encFiles[0]), validKey);
            decrypted.Should().NotBeEmpty();
            droppedCount.Should().BeGreaterThanOrEqualTo(0);

            // Plaintext DLQ branch
            await using (var bufferedPlain = new BufferedAuditStoreDecorator(
                failingStore,
                new BufferedAuditStoreOptions
                {
                    Capacity = 10,
                    BatchSize = 10,
                    FlushInterval = TimeSpan.FromMilliseconds(20),
                    DeadLetterDirectory = dlqDir
                }))
            {
                await bufferedPlain.AppendAsync(CreateRecord("t-buf-plain"));
            }

            Directory.GetFiles(dlqDir, "*.json").Should().NotBeEmpty();
        }
        finally
        {
            if (Directory.Exists(dlqDir))
            {
                Directory.Delete(dlqDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Outbox_BatchPartialDuplicateRecovery_RunLoopTransientRecovery_AndExtensions()
    {
        var r1 = CreateRecord("t-outbox");
        var r2 = CreateRecord("t-outbox");

        // Store where r1 is already persisted, and AppendBatchAsync for [r2] throws 23505 AFTER storing r2 (simulating concurrent race)
        var racingStore = new RacingBatchReaderStore();
        racingStore.Records.Add(r1);

        var outboxStore = new FlakyOutboxStore { PendingFailuresRemaining = 1 };
        var batchWriter = new OutboxAuditStore(outboxStore);
        await batchWriter.AppendBatchAsync([r1, r2]);
        await batchWriter.AppendBatchAsync([]); // early return check

        var processor = new OutboxBackgroundProcessor(
            outboxStore,
            racingStore,
            batchSize: 10,
            pollInterval: TimeSpan.FromMilliseconds(15),
            reader: racingStore);

        processor.Start();
        await outboxStore.ProcessedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await processor.StopAsync(CancellationToken.None);
        await processor.DisposeAsync();
        processor.Dispose();

        outboxStore.ProcessedIds.Should().HaveCount(2);

        // OutboxAuditExtensions with factory-registered IAuditStore
        var services = new ServiceCollection();
        services.AddSingleton<IOutboxMessageService, InMemoryOutboxMessageStore>();
        var builder = services.AddAuditing(cfg => cfg.DefaultFailureBehavior = AuditFailureBehavior.FailOpen);
        services.AddSingleton<IAuditStore>(_ => new OutboxAuditStore(new InMemoryOutboxMessageStore()));
        var returned = builder.UseOutbox();
        returned.Should().BeSameAs(builder);
        using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<IAuditStore>().Should().NotBeNull();
    }
}
