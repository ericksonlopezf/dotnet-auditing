// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class CoreDecoratorMutationKillersRound3Tests
{
    private sealed record CapturedLogEntry(LogLevel Level, EventId EventId, string Message, Exception? Exception);

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<CapturedLogEntry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new CapturedLogEntry(logLevel, eventId, formatter(state, exception), exception));
        }
    }

    private sealed class NonTransactionalFakeStore : IAuditStore
    {
        public List<AuditRecord> Appended { get; } = new();
        public List<AuditRecord> QueryRecords { get; } = new();
        public int AppendCalls { get; private set; }
        public int FailFirstAppendCount { get; set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            AppendCalls++;
            if (AppendCalls <= FailFirstAppendCount)
            {
                throw new InvalidOperationException("Simulated transient failure");
            }

            Appended.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            AppendCalls++;
            if (AppendCalls <= FailFirstAppendCount)
            {
                throw new InvalidOperationException("Simulated transient batch failure");
            }

            Appended.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(new AuditQueryResult(QueryRecords.ToList(), null, false));
        }
    }

    private sealed class TransactionalFakeStore : ITransactionalAuditStore
    {
        public List<AuditRecord> Appended { get; } = new();
        public Exception? ExceptionToThrow { get; set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            Appended.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendAsync(
            AuditRecord record,
            IDbConnection connection,
            IDbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
        {
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            Appended.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            Appended.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(
            IReadOnlyList<AuditRecord> records,
            IDbConnection connection,
            IDbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
        {
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            Appended.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
        }
    }

    private sealed class ThrowingAlertSink : IAuditSecurityAlertSink
    {
        public ValueTask EmitAlertAsync(AuditSecurityAlert alert, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Alert sink offline");
        }
    }

    private sealed class RecordingAlertSink : IAuditSecurityAlertSink
    {
        public List<AuditSecurityAlert> Alerts { get; } = new();

        public ValueTask EmitAlertAsync(AuditSecurityAlert alert, CancellationToken cancellationToken = default)
        {
            Alerts.Add(alert);
            return ValueTask.CompletedTask;
        }
    }

    private static HmacAuditIntegrityService CreateIntegrityService()
    {
        var keyProvider = new TestAuditIntegrityProvider(new byte[32]);
        var algorithm = new HmacSha256AuditHashAlgorithm();
        return new HmacAuditIntegrityService(keyProvider, algorithm);
    }

    [Fact]
    public async Task SensitivityDecorator_TransactionalGuardsAndNonTransactionalStore_EnforcesContracts()
    {
        var pipeline = Substitute.For<IAuditSensitivityPipeline>();
        var nonTxStore = new NonTransactionalFakeStore();
        using var decorator = new SensitivityAuditStoreDecorator(nonTxStore, pipeline);
        var conn = Substitute.For<IDbConnection>();
        var record = AuditRecordBuilder.BuildDefault();

        Func<Task> nullRec = () => decorator.AppendAsync(null!, conn).AsTask();
        await nullRec.Should().ThrowAsync<ArgumentNullException>().WithParameterName("record");

        Func<Task> nullConn = () => decorator.AppendAsync(record, null!).AsTask();
        await nullConn.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");

        Func<Task> nonTxSingle = () => decorator.AppendAsync(record, conn).AsTask();
        (await nonTxSingle.Should().ThrowAsync<NotSupportedException>())
            .Which.Message.Should().Contain(nameof(NonTransactionalFakeStore))
            .And.Contain(nameof(ITransactionalAuditStore));

        Func<Task> nullBatch = () => decorator.AppendBatchAsync(null!, conn).AsTask();
        await nullBatch.Should().ThrowAsync<ArgumentNullException>().WithParameterName("records");

        Func<Task> nullBatchConn = () => decorator.AppendBatchAsync(new[] { record }, null!).AsTask();
        await nullBatchConn.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");

        Func<Task> nonTxBatch = () => decorator.AppendBatchAsync(new[] { record }, conn).AsTask();
        (await nonTxBatch.Should().ThrowAsync<NotSupportedException>())
            .Which.Message.Should().Contain(nameof(NonTransactionalFakeStore))
            .And.Contain(nameof(ITransactionalAuditStore));
    }

    [Fact]
    public async Task IntegrityDecorator_TransactionalGuardsNonTransactionalAndRetryIdEquality_EnforcesContracts()
    {
        var nonTxStore = new NonTransactionalFakeStore();
        using var decorator = new IntegrityAuditStoreDecorator(nonTxStore, CreateIntegrityService());
        var conn = Substitute.For<IDbConnection>();
        var record = AuditRecordBuilder.BuildDefault();

        Func<Task> nullRec = () => decorator.AppendAsync(null!, conn).AsTask();
        await nullRec.Should().ThrowAsync<ArgumentNullException>().WithParameterName("record");

        Func<Task> nullConn = () => decorator.AppendAsync(record, null!).AsTask();
        await nullConn.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");

        Func<Task> nonTxSingle = () => decorator.AppendAsync(record, conn).AsTask();
        (await nonTxSingle.Should().ThrowAsync<NotSupportedException>())
            .Which.Message.Should().Contain(nameof(NonTransactionalFakeStore))
            .And.Contain(nameof(ITransactionalAuditStore));

        Func<Task> nullBatch = () => decorator.AppendBatchAsync(null!, conn).AsTask();
        await nullBatch.Should().ThrowAsync<ArgumentNullException>().WithParameterName("records");

        Func<Task> nullBatchConn = () => decorator.AppendBatchAsync(new[] { record }, null!).AsTask();
        await nullBatchConn.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");

        Func<Task> nonTxBatch = () => decorator.AppendBatchAsync(new[] { record }, conn).AsTask();
        (await nonTxBatch.Should().ThrowAsync<NotSupportedException>())
            .Which.Message.Should().Contain(nameof(NonTransactionalFakeStore))
            .And.Contain(nameof(ITransactionalAuditStore));

        // Retry idempotency equality check: unrelated record in QueryAsync must NOT suppress retry
        var retryStoreA = new NonTransactionalFakeStore { FailFirstAppendCount = 1 };
        var unrelated = AuditRecordBuilder.BuildDefault();
        retryStoreA.QueryRecords.Add(unrelated);
        using var retryDecoratorA = new IntegrityAuditStoreDecorator(retryStoreA, CreateIntegrityService());
        await retryDecoratorA.AppendAsync(record);
        retryStoreA.AppendCalls.Should().Be(2);
        retryStoreA.Appended.Should().ContainSingle(r => r.Id == record.Id);

        // Retry idempotency equality check: matching record after unrelated record MUST suppress duplicate retry
        var retryStoreB = new NonTransactionalFakeStore { FailFirstAppendCount = 1 };
        retryStoreB.QueryRecords.Add(unrelated);
        retryStoreB.QueryRecords.Add(record);
        using var retryDecoratorB = new IntegrityAuditStoreDecorator(retryStoreB, CreateIntegrityService());
        await retryDecoratorB.AppendAsync(record);
        retryStoreB.AppendCalls.Should().Be(1);
    }

    [Fact]
    public async Task ResilientDecorator_TransactionalSingleAppendPoliciesCancellationLoggerAndDeferred_EnforcesContracts()
    {
        var conn = Substitute.For<IDbConnection>();
        var record = AuditRecordBuilder.BuildDefault();

        // Null guards & non-transactional inner store
        using var nonTxDecorator = new ResilientAuditStoreDecorator(
            new NonTransactionalFakeStore(),
            new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailOpen });

        Func<Task> nullRec = () => nonTxDecorator.AppendAsync(null!, conn).AsTask();
        await nullRec.Should().ThrowAsync<ArgumentNullException>().WithParameterName("record");

        Func<Task> nullConn = () => nonTxDecorator.AppendAsync(record, null!).AsTask();
        await nullConn.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");

        Func<Task> nonTx = () => nonTxDecorator.AppendAsync(record, conn).AsTask();
        (await nonTx.Should().ThrowAsync<NotSupportedException>())
            .Which.Message.Should().Contain(nameof(NonTransactionalFakeStore))
            .And.Contain(nameof(ITransactionalAuditStore));

        // Deferred policy + non-null logger writes warning and deferred file
        var deferredPath = Path.Combine(Path.GetTempPath(), $"audit-deferred-{record.Id:N}.json");
        if (File.Exists(deferredPath))
        {
            File.Delete(deferredPath);
        }

        try
        {
            var logger = new RecordingLogger<ResilientAuditStoreDecorator>();
            var failingTx = new TransactionalFakeStore { ExceptionToThrow = new InvalidOperationException("DB down") };
            using var deferredDec = new ResilientAuditStoreDecorator(
                failingTx,
                new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.Deferred },
                logger);

            await deferredDec.AppendAsync(record, conn);
            logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("Failed to persist audit record"));
            File.Exists(deferredPath).Should().BeTrue();
        }
        finally
        {
            if (File.Exists(deferredPath))
            {
                File.Delete(deferredPath);
            }
        }

        // FailOpen policy with null logger neither throws NullReferenceException nor writes deferred file
        var recordFailOpen = AuditRecordBuilder.BuildDefault();
        var failOpenDeferredPath = Path.Combine(Path.GetTempPath(), $"audit-deferred-{recordFailOpen.Id:N}.json");
        var failingTxOpen = new TransactionalFakeStore { ExceptionToThrow = new InvalidOperationException("DB down") };
        using var failOpenDec = new ResilientAuditStoreDecorator(
            failingTxOpen,
            new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailOpen },
            logger: null);

        await failOpenDec.AppendAsync(recordFailOpen, conn);
        File.Exists(failOpenDeferredPath).Should().BeFalse();

        // Mandatory fail-closed (Genesis) rethrows even under FailOpen
        var genesisRecord = AuditRecordBuilder.BuildDefault() with { SecurityClassification = AuditSecurityClassification.Genesis };
        Func<Task> genesisAct = () => failOpenDec.AppendAsync(genesisRecord, conn).AsTask();
        await genesisAct.Should().ThrowAsync<InvalidOperationException>();

        // OperationCanceledException propagates even when token is not cancelled
        var oceTx = new TransactionalFakeStore { ExceptionToThrow = new OperationCanceledException("canceled") };
        using var oceDec = new ResilientAuditStoreDecorator(
            oceTx,
            new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailOpen });
        Func<Task> oceAct = () => oceDec.AppendAsync(record, conn, cancellationToken: CancellationToken.None).AsTask();
        await oceAct.Should().ThrowAsync<OperationCanceledException>();

        // Non-OCE exception propagates when CancellationToken IS cancelled
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Func<Task> cancelledTokenAct = () => failOpenDec.AppendAsync(record, conn, cancellationToken: cts.Token).AsTask();
        await cancelledTokenAct.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task ResilientDecorator_TransactionalBatchAppendPoliciesCancellationLoggerAndDeferred_EnforcesContracts()
    {
        var conn = Substitute.For<IDbConnection>();
        var record = AuditRecordBuilder.BuildDefault();

        using var nonTxDecorator = new ResilientAuditStoreDecorator(
            new NonTransactionalFakeStore(),
            new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailOpen });

        Func<Task> nullBatch = () => nonTxDecorator.AppendBatchAsync(null!, conn).AsTask();
        await nullBatch.Should().ThrowAsync<ArgumentNullException>().WithParameterName("records");

        Func<Task> nullConn = () => nonTxDecorator.AppendBatchAsync(new[] { record }, null!).AsTask();
        await nullConn.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");

        // Empty batch returns early before checking ITransactionalAuditStore
        await nonTxDecorator.AppendBatchAsync(Array.Empty<AuditRecord>(), conn);

        // Non-empty batch on non-transactional inner store throws with message
        Func<Task> nonTx = () => nonTxDecorator.AppendBatchAsync(new[] { record }, conn).AsTask();
        (await nonTx.Should().ThrowAsync<NotSupportedException>())
            .Which.Message.Should().Contain(nameof(NonTransactionalFakeStore))
            .And.Contain(nameof(ITransactionalAuditStore));

        // Happy path persists batch via transactional store
        var okTx = new TransactionalFakeStore();
        using var okDec = new ResilientAuditStoreDecorator(
            okTx,
            new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailOpen });
        await okDec.AppendBatchAsync(new[] { record }, conn);
        okTx.Appended.Should().ContainSingle(r => r.Id == record.Id);

        // Deferred policy + non-null logger logs warning and writes batch deferred file containing record ID
        var uniqueBatchRecord = AuditRecordBuilder.BuildDefault();
        var tempDir = Path.GetTempPath();
        var createdFiles = new List<string>();
        try
        {
            var before = new HashSet<string>(Directory.GetFiles(tempDir, "audit-deferred-batch-*.json"), StringComparer.OrdinalIgnoreCase);
            var logger = new RecordingLogger<ResilientAuditStoreDecorator>();
            var failingTx = new TransactionalFakeStore { ExceptionToThrow = new InvalidOperationException("Batch DB down") };
            using var deferredDec = new ResilientAuditStoreDecorator(
                failingTx,
                new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.Deferred },
                logger);

            await deferredDec.AppendBatchAsync(new[] { uniqueBatchRecord }, conn);
            logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("Failed to persist batch"));

            var after = Directory.GetFiles(tempDir, "audit-deferred-batch-*.json").Where(f => !before.Contains(f)).ToList();
            createdFiles.AddRange(after);
            after.Should().NotBeEmpty();
            after.Any(f => File.ReadAllText(f).Contains(uniqueBatchRecord.Id.ToString())).Should().BeTrue();
        }
        finally
        {
            foreach (var f in createdFiles)
            {
                if (File.Exists(f))
                {
                    File.Delete(f);
                }
            }
        }

        // FailOpen with null logger does not write deferred batch file or throw NullReferenceException
        var beforeOpen = new HashSet<string>(Directory.GetFiles(tempDir, "audit-deferred-batch-*.json"), StringComparer.OrdinalIgnoreCase);
        var failingOpenTx = new TransactionalFakeStore { ExceptionToThrow = new InvalidOperationException("Batch DB down") };
        using var failOpenDec = new ResilientAuditStoreDecorator(
            failingOpenTx,
            new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailOpen },
            logger: null);
        var openBatchRecord = AuditRecordBuilder.BuildDefault();
        await failOpenDec.AppendBatchAsync(new[] { openBatchRecord }, conn);
        var leaked = Directory.GetFiles(tempDir, "audit-deferred-batch-*.json")
            .Where(f => !beforeOpen.Contains(f) && File.ReadAllText(f).Contains(openBatchRecord.Id.ToString()))
            .ToList();
        leaked.Should().BeEmpty();

        // Genesis record in batch rethrows even under FailOpen
        var genesisRecord = AuditRecordBuilder.BuildDefault() with { SecurityClassification = AuditSecurityClassification.Genesis };
        Func<Task> genesisBatchAct = () => failOpenDec.AppendBatchAsync(new[] { genesisRecord }, conn).AsTask();
        await genesisBatchAct.Should().ThrowAsync<InvalidOperationException>();

        // OperationCanceledException propagates with uncancelled token
        var oceTx = new TransactionalFakeStore { ExceptionToThrow = new OperationCanceledException("batch canceled") };
        using var oceDec = new ResilientAuditStoreDecorator(
            oceTx,
            new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailOpen });
        Func<Task> oceBatchAct = () => oceDec.AppendBatchAsync(new[] { record }, conn, cancellationToken: CancellationToken.None).AsTask();
        await oceBatchAct.Should().ThrowAsync<OperationCanceledException>();

        // Non-OCE propagates when CancellationToken IS cancelled
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Func<Task> cancelledBatchAct = () => failOpenDec.AppendBatchAsync(new[] { record }, conn, cancellationToken: cts.Token).AsTask();
        await cancelledBatchAct.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task SecurityAlertDecorator_TransactionalGuardsBatchLoopAndSinkFailureLogging_EnforcesContracts()
    {
        var conn = Substitute.For<IDbConnection>();
        var normalRecord = AuditRecordBuilder.BuildDefault();
        var genesisRecord = AuditRecordBuilder.BuildDefault() with { SecurityClassification = AuditSecurityClassification.Genesis };

        using var nonTxDec = new SecurityAlertAuditStoreDecorator(new NonTransactionalFakeStore());

        Func<Task> nullRec = () => nonTxDec.AppendAsync(null!, conn).AsTask();
        await nullRec.Should().ThrowAsync<ArgumentNullException>().WithParameterName("record");

        Func<Task> nullConn = () => nonTxDec.AppendAsync(normalRecord, null!).AsTask();
        await nullConn.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");

        Func<Task> nonTxSingle = () => nonTxDec.AppendAsync(normalRecord, conn).AsTask();
        (await nonTxSingle.Should().ThrowAsync<NotSupportedException>())
            .Which.Message.Should().Contain(nameof(NonTransactionalFakeStore))
            .And.Contain(nameof(ITransactionalAuditStore));

        Func<Task> nullBatch = () => nonTxDec.AppendBatchAsync(null!, conn).AsTask();
        await nullBatch.Should().ThrowAsync<ArgumentNullException>().WithParameterName("records");

        Func<Task> nullBatchConn = () => nonTxDec.AppendBatchAsync(new[] { normalRecord }, null!).AsTask();
        await nullBatchConn.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");

        // Empty batch returns early before checking ITransactionalAuditStore
        await nonTxDec.AppendBatchAsync(Array.Empty<AuditRecord>(), conn);

        Func<Task> nonTxBatch = () => nonTxDec.AppendBatchAsync(new[] { normalRecord }, conn).AsTask();
        (await nonTxBatch.Should().ThrowAsync<NotSupportedException>())
            .Which.Message.Should().Contain(nameof(NonTransactionalFakeStore))
            .And.Contain(nameof(ITransactionalAuditStore));

        // Transactional batch persists all records and emits alert strictly for qualifying records
        var txStore = new TransactionalFakeStore();
        var recordingSink = new RecordingAlertSink();
        using var txAlertDec = new SecurityAlertAuditStoreDecorator(txStore, new[] { recordingSink });
        await txAlertDec.AppendBatchAsync(new[] { normalRecord, genesisRecord }, conn);
        txStore.Appended.Should().HaveCount(2);
        recordingSink.Alerts.Should().ContainSingle(a => a.Record.Id == genesisRecord.Id && a.AlertCode == SecurityAlertAuditStoreDecorator.GenesisAlertCode);

        // Sink failure logs Error when logger is provided and swallows exception
        var logger = new RecordingLogger<SecurityAlertAuditStoreDecorator>();
        using var throwingWithLoggerDec = new SecurityAlertAuditStoreDecorator(
            new TransactionalFakeStore(),
            new[] { new ThrowingAlertSink() },
            logger: logger);
        await throwingWithLoggerDec.AppendAsync(genesisRecord);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Message.Contains("Security alert sink") && e.Message.Contains(nameof(ThrowingAlertSink)));

        // Sink failure without logger swallows exception without NullReferenceException
        using var throwingNoLoggerDec = new SecurityAlertAuditStoreDecorator(
            new TransactionalFakeStore(),
            new[] { new ThrowingAlertSink() },
            logger: null);
        await throwingNoLoggerDec.AppendAsync(genesisRecord);
    }
}
