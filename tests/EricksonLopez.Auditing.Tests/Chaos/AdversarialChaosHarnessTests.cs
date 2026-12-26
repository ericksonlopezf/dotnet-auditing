// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AwesomeAssertions;
using Azure;
using Azure.Security.KeyVault.Secrets;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.AzureKeyVault;
using EricksonLopez.Auditing.Outbox;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace EricksonLopez.Auditing.Tests.Chaos;

public sealed partial class AdversarialChaosHarnessTests
{
    private readonly ITestOutputHelper _output;

    public AdversarialChaosHarnessTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static HmacAuditIntegrityService CreateHmacService(IAuditIntegrityProvider? provider = null)
    {
        return new HmacAuditIntegrityService(
            provider ?? new TestAuditIntegrityProvider(),
            new HmacSha256AuditHashAlgorithm());
    }

    private static string GetRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "EricksonLopez.Auditing.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }

    private static string GetCurrentBuildConfiguration()
    {
        var tfmDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return tfmDir.Parent?.Name ?? "Release";
    }

    private static string GetCurrentTfm()
    {
        var tfmDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return tfmDir.Name;
    }

    private static AuditIntegrityVerificationResult VerifyInMemoryChain(
        IReadOnlyList<AuditRecord> records,
        HmacAuditIntegrityService hmac,
        bool preserveInsertionOrder = false)
    {
        string? expectedPrev = null;
        int count = 0;

        IEnumerable<AuditRecord> ordered = preserveInsertionOrder
            ? records
            : records.OrderBy(r => r.OccurredAt.UtcTicks).ThenBy(r => r.Id);

        foreach (var record in ordered)
        {
            count++;
            if (!string.Equals(record.PreviousHash, expectedPrev, StringComparison.Ordinal))
            {
                return new AuditIntegrityVerificationResult(
                    IsValid: false,
                    VerifiedCount: count,
                    FirstFailedRecordId: record.Id,
                    FailureReason: "Chain break: previous_hash does not match predecessor's integrity_hash.");
            }

            if (!hmac.Verify(record))
            {
                return new AuditIntegrityVerificationResult(
                    IsValid: false,
                    VerifiedCount: count,
                    FirstFailedRecordId: record.Id,
                    FailureReason: "Integrity hash mismatch: record content has been tampered with.");
            }

            expectedPrev = record.IntegrityHash;
        }

        return new AuditIntegrityVerificationResult(IsValid: true, VerifiedCount: count);
    }

    // CH-01: Intermittent TimeoutException (attempts 1..3 fail, attempt 4 succeeds)

    [Fact]
    public async Task CH01_IntermittentTimeoutExceptions_PollyRetriesRecalculatingPreviousHash_SingleRecordPersistedChainValid()
    {
        var hmac = CreateHmacService();
        var backingStore = new InMemoryAuditStore();
        var baselineDecorator = new IntegrityAuditStoreDecorator(backingStore, hmac);

        var t0 = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var genesis = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch01")
            .WithOccurredAt(t0)
            .WithAction("GENESIS")
            .WithResource("Doc", "doc-0")
            .Build();
        await baselineDecorator.AppendAsync(genesis);

        var concurrentRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch01")
            .WithOccurredAt(t0.AddSeconds(1))
            .WithAction("CONCURRENT_EXTERNAL")
            .WithResource("Doc", "doc-ext")
            .Build();
        var extHash = hmac.ComputeHash(concurrentRecord, backingStore.Records[0].IntegrityHash);
        var signedConcurrent = concurrentRecord with
        {
            PreviousHash = backingStore.Records[0].IntegrityHash,
            IntegrityHash = extHash
        };

        var faultStore = new FaultInjectingAuditStore(backingStore, failAttemptsBeforeSuccess: 3, onAttemptFailed: attempt =>
        {
            if (attempt == 3)
            {
                // Simulate another instance committing between attempt 3 and attempt 4
                backingStore.AppendAsync(signedConcurrent).AsTask().GetAwaiter().GetResult();
            }
        });

        var chaosDecorator = new IntegrityAuditStoreDecorator(faultStore, hmac);
        var targetRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch01")
            .WithOccurredAt(t0.AddSeconds(2))
            .WithAction("TARGET_OP")
            .WithResource("Doc", "doc-1")
            .Build();

        await chaosDecorator.AppendAsync(targetRecord);

        var persistedTarget = backingStore.Records.Where(r => r.Id == targetRecord.Id).ToList();
        var allRecords = backingStore.ForTenant("tenant-ch01");
        var verify = VerifyInMemoryChain(allRecords, hmac);

        _output.WriteLine($"CH-01: Attempts={faultStore.AppendAttempts}, Emitted=1, TargetPersisted={persistedTarget.Count}, TotalInStore={allRecords.Count}, Verify={verify.IsValid} ({verify.VerifiedCount})");

        faultStore.AppendAttempts.Should().Be(4);
        persistedTarget.Should().ContainSingle();
        persistedTarget[0].PreviousHash.Should().Be(signedConcurrent.IntegrityHash, "attempt 4 must recalculate PreviousHash to the latest chain head");
        allRecords.Should().HaveCount(3);
        verify.IsValid.Should().BeTrue();
        verify.VerifiedCount.Should().Be(3);
    }

    // CH-02: Ambiguous Commit (persists on attempt 1, then throws IOException)

    [Fact]
    public async Task CH02_AmbiguousCommit_PersistsThenThrowsIOException_PollyRetryDetectsIdempotency()
    {
        var hmac = CreateHmacService();
        var backingStore = new InMemoryAuditStore();

        var ambiguousStore = new AmbiguousCommitAuditStore(backingStore);
        var decorator = new IntegrityAuditStoreDecorator(ambiguousStore, hmac);

        var t0 = new DateTimeOffset(2026, 12, 13, 12, 10, 0, TimeSpan.Zero);
        var r1 = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch02")
            .WithOccurredAt(t0)
            .WithAction("CREATE")
            .WithResource("Order", "ord-ch02-1")
            .Build();

        await decorator.AppendAsync(r1);

        var r2 = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch02")
            .WithOccurredAt(t0.AddSeconds(1))
            .WithAction("UPDATE")
            .WithResource("Order", "ord-ch02-2")
            .Build();

        await decorator.AppendAsync(r2);

        var stored = backingStore.ForTenant("tenant-ch02");
        var verify = VerifyInMemoryChain(stored, hmac);

        _output.WriteLine($"CH-02 (InMemory): InnerAppendCalls={ambiguousStore.AppendCallCount}, Stored={stored.Count}, DistinctIds={stored.Select(x => x.Id).Distinct().Count()}, Verify={verify.IsValid} ({verify.VerifiedCount})");

        ambiguousStore.AppendCallCount.Should().Be(2, "attempt 2 must detect idempotency via IsRecordAlreadyPersistedAsync and skip duplicate AppendAsync");
        stored.Should().HaveCount(2);
        stored.Select(x => x.Id).Distinct().Should().HaveCount(2);
        verify.IsValid.Should().BeTrue();
        verify.VerifiedCount.Should().Be(2);

        // Also verify ambiguous commit over real SQLite store with PRIMARY KEY enforcement
        using var sqliteEnv = SqliteTestHost.Create();
        var sqliteAmbiguous = new AmbiguousCommitAuditStore(sqliteEnv.Store);
        var sqliteDecorator = new IntegrityAuditStoreDecorator(sqliteAmbiguous, hmac);

        var sqlRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch02-sqlite")
            .WithOccurredAt(t0)
            .WithAction("CREATE")
            .WithResource("Invoice", "inv-ch02-sql")
            .Build();

        await sqliteDecorator.AppendAsync(sqlRecord);
        var sqlVerify = await sqliteEnv.Verifier.VerifyChainAsync("tenant-ch02-sqlite", t0.AddMinutes(-1), t0.AddMinutes(1));

        _output.WriteLine($"CH-02 (SQLite): InnerAppendCalls={sqliteAmbiguous.AppendCallCount}, VerifiedCount={sqlVerify.VerifiedCount}, IsValid={sqlVerify.IsValid}");

        sqliteAmbiguous.AppendCallCount.Should().Be(1);
        sqlVerify.IsValid.Should().BeTrue();
        sqlVerify.VerifiedCount.Should().Be(1);
    }

    // CH-03: Silent Broken Store returning CompletedTask without persisting

    [Fact]
    public async Task CH03_SilentBrokenStore_DropsWritesSilently_DetectedViaVerifiedCountDiscrepancy()
    {
        var hmac = CreateHmacService();
        var silentStore = new SilentBrokenAuditStore();
        var decorator = new IntegrityAuditStoreDecorator(silentStore, hmac);

        const int emitted = 50;
        var baseTime = new DateTimeOffset(2026, 12, 13, 12, 20, 0, TimeSpan.Zero);

        for (int i = 0; i < emitted; i++)
        {
            var record = AuditRecordBuilder.Create()
                .WithTenant("tenant-ch03")
                .WithOccurredAt(baseTime.AddMilliseconds(i * 10))
                .WithAction($"ACTION_{i}")
                .WithResource("Item", $"item-{i}")
                .Build();
            await decorator.AppendAsync(record);
        }

        var queried = await decorator.QueryAsync(new AuditQuery
        {
            TenantId = "tenant-ch03",
            From = baseTime.AddMinutes(-1),
            To = baseTime.AddMinutes(1),
            PageSize = 100
        });
        var verify = VerifyInMemoryChain(queried.Records, hmac);
        int discrepancy = emitted - verify.VerifiedCount;

        _output.WriteLine($"CH-03: Emitted={emitted}, StoreAcceptedCalls={silentStore.ReceivedCalls}, Persisted={queried.Records.Count}, VerifiedCount={verify.VerifiedCount}, IsValid={verify.IsValid}, Discrepancy={discrepancy}");

        silentStore.ReceivedCalls.Should().Be(emitted);
        queried.Records.Should().BeEmpty();
        verify.IsValid.Should().BeTrue("an empty chain is vacuously valid, so VerifiedCount reconciliation is essential");
        verify.VerifiedCount.Should().Be(0);
        discrepancy.Should().Be(emitted);
    }

    // CH-04: Persistent DB Outage during 10,000-record burst with 50 BreakGlassActivated in FailOpen

    [Fact(Timeout = 120000)]
    public async Task CH04_PersistentOutage_10000RecordBurstWith50BreakGlass_FailOpenSwallowsStandardAndPropagatesAll50Critical()
    {
        var hmac = CreateHmacService();
        var outageStore = new AlwaysFailingAuditStore();
        var integrityDecorator = new IntegrityAuditStoreDecorator(outageStore, hmac);

        var config = new AuditConfiguration
        {
            DefaultFailureBehavior = AuditFailureBehavior.FailOpen
        };
        var logger = new CapturingLogger<ResilientAuditStoreDecorator>();
        var resilient = new ResilientAuditStoreDecorator(integrityDecorator, config, logger);

        const int totalRecords = 10_000;
        const int expectedBreakGlass = 50;
        const int expectedStandard = totalRecords - expectedBreakGlass;

        int standardSucceededFailOpen = 0;
        int standardThrew = 0;
        int breakGlassThrew = 0;
        int breakGlassSwallowed = 0;

        var baseTime = new DateTimeOffset(2026, 12, 13, 12, 30, 0, TimeSpan.Zero);
        using var gate = new SemaphoreSlim(2500, 2500);
        var tasks = new Task[totalRecords];

        for (int i = 0; i < totalRecords; i++)
        {
            int idx = i;
            bool isBreakGlass = idx % 200 == 0; // 10,000 / 200 = 50 exact BreakGlassActivated records
            tasks[idx] = Task.Run(async () =>
            {
                await gate.WaitAsync();
                try
                {
                    var builder = AuditRecordBuilder.Create()
                        .WithTenant($"tenant-ch04-{idx % 2500}")
                        .WithOccurredAt(baseTime.AddMilliseconds(idx))
                        .WithResource("Cluster", $"node-{idx}");

                    if (isBreakGlass)
                    {
                        builder
                            .WithAction(AuditAction.BreakGlassActivated)
                            .WithSecurityClassification(AuditSecurityClassification.BreakGlass);
                    }
                    else
                    {
                        builder.WithAction("DATA_READ");
                    }

                    var record = builder.Build();
                    try
                    {
                        await resilient.AppendAsync(record);
                        if (isBreakGlass)
                        {
                            Interlocked.Increment(ref breakGlassSwallowed);
                        }
                        else
                        {
                            Interlocked.Increment(ref standardSucceededFailOpen);
                        }
                    }
                    catch (TimeoutException)
                    {
                        if (isBreakGlass)
                        {
                            Interlocked.Increment(ref breakGlassThrew);
                        }
                        else
                        {
                            Interlocked.Increment(ref standardThrew);
                        }
                    }
                }
                finally
                {
                    gate.Release();
                }
            });
        }

        await Task.WhenAll(tasks);

        _output.WriteLine(
            $"CH-04: Emitted={totalRecords}, StandardFailOpen={standardSucceededFailOpen}, StandardThrew={standardThrew}, " +
            $"BreakGlassThrew={breakGlassThrew}, BreakGlassSwallowed={breakGlassSwallowed}, WarningsLogged={logger.WarningCount}, InnerCalls={outageStore.CallCount}");

        standardSucceededFailOpen.Should().Be(expectedStandard);
        standardThrew.Should().Be(0);
        breakGlassThrew.Should().Be(expectedBreakGlass);
        breakGlassSwallowed.Should().Be(0);
        logger.WarningCount.Should().Be(totalRecords);
    }

    // CH-05: DisposeAsync on BufferedAuditStoreDecorator while 40 producers hammer at full capacity

    [Fact(Timeout = 60000)]
    public async Task CH05_ConcurrentDisposeAsync_During40ProducerThreadsAtFullCapacity_AtomicDrainAndDeterministicRejection()
    {
        var hmac = CreateHmacService();
        var backingStore = new InMemoryAuditStore();
        var integrity = new IntegrityAuditStoreDecorator(backingStore, hmac);

        var options = new BufferedAuditStoreOptions
        {
            Capacity = 64,
            BatchSize = 16,
            FlushInterval = TimeSpan.FromMilliseconds(20),
            FullMode = BoundedChannelFullMode.Wait,
            WorkerCount = 4
        };
        var logger = new CapturingLogger<BufferedAuditStoreDecorator>();
        var buffered = new BufferedAuditStoreDecorator(integrity, options, logger);

        const int producerCount = 40;
        long accepted = 0;
        long rejectedObjectDisposed = 0;
        long rejectedChannelClosed = 0;
        long unexpectedErrors = 0;
        var unexpectedList = new ConcurrentBag<Exception>();

        using var stopSignal = new CancellationTokenSource();
        var warmUpReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var producers = Enumerable.Range(0, producerCount).Select(p => Task.Run(async () =>
        {
            int seq = 0;
            while (!stopSignal.IsCancellationRequested)
            {
                var record = AuditRecordBuilder.Create()
                    .WithTenant($"tenant-ch05-{p % 8}")
                    .WithAction($"HAMMER_{p}_{seq++}")
                    .WithResource("Stream", $"item-{p}-{seq}")
                    .Build();

                try
                {
                    await buffered.AppendAsync(record);
                    var current = Interlocked.Increment(ref accepted);
                    if (current >= 400)
                    {
                        warmUpReached.TrySetResult(true);
                    }
                }
                catch (ObjectDisposedException)
                {
                    Interlocked.Increment(ref rejectedObjectDisposed);
                    break;
                }
                catch (ChannelClosedException)
                {
                    Interlocked.Increment(ref rejectedChannelClosed);
                    break;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref unexpectedErrors);
                    unexpectedList.Add(ex);
                    break;
                }
            }
        })).ToArray();

        await warmUpReached.Task;

        Exception? disposeException = null;
        try
        {
            await buffered.DisposeAsync();
        }
        catch (Exception ex)
        {
            disposeException = ex;
        }
        finally
        {
            await stopSignal.CancelAsync();
        }

        await Task.WhenAll(producers);

        long persisted = backingStore.Count;
        long distinctIds = backingStore.Records.Select(r => r.Id).Distinct().Count();
        long lost = accepted - persisted;
        long duplicates = persisted - distinctIds;

        bool allInsertionChainsValid = true;
        bool allTimestampOrderChainsValid = true;
        for (int t = 0; t < 8; t++)
        {
            var tenantRecords = backingStore.ForTenant($"tenant-ch05-{t}");
            var verifyInsertion = VerifyInMemoryChain(tenantRecords, hmac, preserveInsertionOrder: true);
            if (!verifyInsertion.IsValid)
            {
                allInsertionChainsValid = false;
            }
            var verifyTimestamp = VerifyInMemoryChain(tenantRecords, hmac, preserveInsertionOrder: false);
            if (!verifyTimestamp.IsValid)
            {
                allTimestampOrderChainsValid = false;
            }
        }

        _output.WriteLine(
            $"CH-05: Accepted={accepted}, Persisted={persisted}, Lost={lost}, Duplicates={duplicates}, " +
            $"RejectedObjectDisposed={rejectedObjectDisposed}, RejectedChannelClosed={rejectedChannelClosed}, " +
            $"UnexpectedErrors={unexpectedErrors}, BackgroundLoggerErrors={logger.ErrorCount}, DisposeEx={disposeException?.GetType().Name ?? "None"}, " +
            $"InsertionChainsValid={allInsertionChainsValid}, TimestampOrderChainsValid={allTimestampOrderChainsValid}");

        disposeException.Should().BeNull();
        unexpectedErrors.Should().Be(0, string.Join("; ", unexpectedList.Select(e => e.ToString())));
        rejectedChannelClosed.Should().Be(0, "post-dispose writes must throw ObjectDisposedException deterministically rather than ChannelClosedException");
        logger.ErrorCount.Should().Be(0, "zero unhandled background exceptions should occur during DisposeAsync");
        persisted.Should().Be(accepted, "every write accepted before channel close must be drained and persisted");
        duplicates.Should().Be(0);
        buffered.DroppedRecordCount.Should().Be(0);
        allInsertionChainsValid.Should().BeTrue();
    }

    // CH-06: KMS Inaccessible (RequestFailedException / Timeout) -> No fallback to byte[0] or plaintext

    [Fact]
    public async Task CH06_KmsInaccessible_RequestFailedExceptionAndTimeout_NeverFallsBackToEmptyKeyOrPlaintext()
    {
        // Part A: AzureKeyVaultIntegrityProvider throws RequestFailedException (503) under FailClosed & FailOpen
        var failingSecretClient = Substitute.For<SecretClient>();
        failingSecretClient
            .GetSecret(Arg.Any<string>())
            .Returns<Response<KeyVaultSecret>>(_ => throw new RequestFailedException(503, "Key Vault service unavailable"));
        failingSecretClient
            .GetSecret(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Response<KeyVaultSecret>>(_ => throw new RequestFailedException(503, "Key Vault service unavailable"));

        using var akvIntegrityProvider = new AzureKeyVaultIntegrityProvider(failingSecretClient);
        var hmacWithAkv = new HmacAuditIntegrityService(akvIntegrityProvider, new HmacSha256AuditHashAlgorithm());

        var backingStore = new InMemoryAuditStore();
        var integrityDecorator = new IntegrityAuditStoreDecorator(backingStore, hmacWithAkv);

        var failClosedResilient = new ResilientAuditStoreDecorator(
            integrityDecorator,
            new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailClosed });

        var failOpenResilient = new ResilientAuditStoreDecorator(
            integrityDecorator,
            new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailOpen });

        var stdRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch06")
            .WithAction("READ_DOC")
            .AddChange("Ssn", "123-45-6789", "999-99-9999")
            .Build();

        Func<Task> actFailClosedIntegrity = async () => await failClosedResilient.AppendAsync(stdRecord);
        await actFailClosedIntegrity.Should().ThrowAsync<RequestFailedException>();
        backingStore.Count.Should().Be(0);

        Func<Task> actFailOpenIntegrity = async () => await failOpenResilient.AppendAsync(stdRecord);
        await actFailOpenIntegrity.Should().NotThrowAsync("standard record under FailOpen fails open without persisting a byte[0]-signed record");
        backingStore.Count.Should().Be(0, "must NEVER persist record signed with fallback empty key");

        var breakGlassRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch06")
            .WithAction(AuditAction.BreakGlassActivated)
            .WithSecurityClassification(AuditSecurityClassification.BreakGlass)
            .Build();

        Func<Task> actFailOpenBreakGlass = async () => await failOpenResilient.AppendAsync(breakGlassRecord);
        await actFailOpenBreakGlass.Should().ThrowAsync<RequestFailedException>();
        backingStore.Count.Should().Be(0);

        // Part B: AzureKeyVaultCryptoKeyProvider + AesGcmAuditFieldEncryptor + SensitivityAuditStoreDecorator
        var failingCryptoSecretClient = Substitute.For<SecretClient>();
        failingCryptoSecretClient
            .GetSecretAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task<Response<KeyVaultSecret>>>(_ => Task.FromException<Response<KeyVaultSecret>>(new RequestFailedException(503, "Key Vault timeout")));

        using var akvCryptoProvider = new AzureKeyVaultCryptoKeyProvider(failingCryptoSecretClient, cacheDuration: TimeSpan.Zero);
        var encryptor = new AesGcmAuditFieldEncryptor(akvCryptoProvider);

        var sensConfig = new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailClosed };
        sensConfig.EncryptedFields.Add("Email");
        var sensitivity = new AuditSensitivityPipeline(sensConfig, akvCryptoProvider, encryptor);

        var sensStore = new SensitivityAuditStoreDecorator(
            new IntegrityAuditStoreDecorator(backingStore, CreateHmacService()),
            sensitivity);
        var sensResilientClosed = new ResilientAuditStoreDecorator(sensStore, sensConfig);

        var piiRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch06")
            .WithActor(AuditActorType.User, "subject-ch06")
            .WithAction("UPDATE_PROFILE")
            .AddChange("Email", "alice@old.test", "alice@new.test")
            .Build();

        Func<Task> actFailClosedCrypto = async () => await sensResilientClosed.AppendAsync(piiRecord);
        await actFailClosedCrypto.Should().ThrowAsync<RequestFailedException>();
        backingStore.Count.Should().Be(0, "must NEVER persist plaintext PII when KMS is inaccessible");

        var failOpenSensConfig = new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailOpen };
        failOpenSensConfig.EncryptedFields.Add("Email");
        var sensResilientOpen = new ResilientAuditStoreDecorator(
            new SensitivityAuditStoreDecorator(
                new IntegrityAuditStoreDecorator(backingStore, CreateHmacService()),
                new AuditSensitivityPipeline(failOpenSensConfig, akvCryptoProvider, encryptor)),
            failOpenSensConfig);

        await sensResilientOpen.AppendAsync(piiRecord);
        backingStore.Count.Should().Be(0, "FailOpen must drop rather than persist unencrypted Email plaintext");

        // Part C: Rogue/broken KMS returning empty byte[0] key must be rejected by AesGcmAuditFieldEncryptor
        var emptyKeyProvider = new EmptyKeyCryptoProvider();
        var emptyKeyEncryptor = new AesGcmAuditFieldEncryptor(emptyKeyProvider);
        Func<Task> actEmptyKey = async () => await emptyKeyEncryptor.EncryptAsync("secret-pii", "tenant-ch06", "subject-ch06", Guid.NewGuid(), "Email");
        await actEmptyKey.Should().ThrowAsync<CryptographicException>();

        _output.WriteLine($"CH-06: FailClosed threw RequestFailedException, FailOpen dropped safely, Persisted={backingStore.Count}, EmptyKeyRejected=True");
    }

    // CH-07: Concurrent ShredKeyAsync(subjectA) + Encrypt + VerifyChainAsync

    [Fact(Timeout = 60000)]
    public async Task CH07_ConcurrentShredKeyAsync_WhileEncryptingAndVerifyingChain_NoCorruptionNoResurrectionValidHmac()
    {
        var hmac = CreateHmacService();
        var backingStore = new InMemoryAuditStore();
        var keyProvider = new InMemoryCryptoKeyProvider();
        var encryptor = new AesGcmAuditFieldEncryptor(keyProvider);

        var config = new AuditConfiguration();
        config.EncryptedFields.Add("NationalId");
        var sensitivity = new AuditSensitivityPipeline(config, keyProvider, encryptor);

        var pipelineStore = new SensitivityAuditStoreDecorator(
            new IntegrityAuditStoreDecorator(backingStore, hmac),
            sensitivity);

        const string tenantId = "tenant-ch07";
        const string subjectA = "subject-A";
        string scopedSubjectA = AesGcmAuditFieldEncryptor.FormatScopedSubjectId(tenantId, subjectA);

        // Seed 10 initial encrypted records
        for (int i = 0; i < 10; i++)
        {
            var seed = AuditRecordBuilder.Create()
                .WithTenant(tenantId)
                .WithActor(AuditActorType.User, subjectA)
                .WithAction($"SEED_{i}")
                .AddChange("NationalId", $"OLD-{i:D4}", $"NEW-SECRET-{i:D4}")
                .Build();
            await pipelineStore.AppendAsync(seed);
        }

        int encryptedSuccessCount = 10;
        int shreddedRejectionCount = 0;
        int verifyPassCount = 0;
        int verifyFailureCount = 0;
        var unexpectedErrors = new ConcurrentBag<Exception>();

        using var startGate = new ManualResetEventSlim(false);
        using var shredReady = new CountdownEvent(2);

        var encryptTask = Task.Run(async () =>
        {
            shredReady.Signal();
            startGate.Wait();

            for (int i = 0; i < 200; i++)
            {
                var ev = AuditRecordBuilder.Create()
                    .WithTenant(tenantId)
                    .WithActor(AuditActorType.User, subjectA)
                    .WithAction($"CONCURRENT_ENC_{i}")
                    .AddChange("NationalId", $"OLD-C-{i}", $"PLAINTEXT-NID-{i}")
                    .Build();

                try
                {
                    await pipelineStore.AppendAsync(ev);
                    Interlocked.Increment(ref encryptedSuccessCount);
                }
                catch (AuditKeyShreddedException)
                {
                    Interlocked.Increment(ref shreddedRejectionCount);
                }
                catch (Exception ex)
                {
                    unexpectedErrors.Add(ex);
                }
            }
        });

        var verifyTask = Task.Run(() =>
        {
            shredReady.Signal();
            startGate.Wait();

            for (int i = 0; i < 150; i++)
            {
                try
                {
                    var snapshot = backingStore.ForTenant(tenantId);
                    var verify = VerifyInMemoryChain(snapshot, hmac);
                    if (verify.IsValid)
                    {
                        Interlocked.Increment(ref verifyPassCount);
                    }
                    else
                    {
                        Interlocked.Increment(ref verifyFailureCount);
                    }
                }
                catch (Exception ex)
                {
                    unexpectedErrors.Add(ex);
                }
            }
        });

        var shredTask = Task.Run(async () =>
        {
            shredReady.Wait();
            startGate.Set();
            await Task.Yield();
            await keyProvider.ShredKeyAsync(scopedSubjectA);
            await keyProvider.ShredKeyAsync(scopedSubjectA); // idempotent double-shred
        });

        await Task.WhenAll(encryptTask, verifyTask, shredTask);

        // Post-shred invariants: no key resurrection, ciphertext decrypts to [SHREDDED], no plaintext persisted, chain valid
        Func<Task> actResurrect = async () => await keyProvider.GetEncryptionKeyAsync(scopedSubjectA);
        await actResurrect.Should().ThrowAsync<AuditKeyShreddedException>("shredded key must never be resurrected");
        keyProvider.IsKeyShredded(scopedSubjectA).Should().BeTrue();

        var finalRecords = backingStore.ForTenant(tenantId);
        var finalVerify = VerifyInMemoryChain(finalRecords, hmac);

        bool anyPlaintextLeaked = finalRecords.Any(r =>
            r.Changes is not null && r.Changes.Any(c =>
                (c.NewValue is not null && !c.NewValue.StartsWith(AesGcmAuditFieldEncryptor.EnvelopePrefix, StringComparison.Ordinal)) ||
                (c.OldValue is not null && !c.OldValue.StartsWith(AesGcmAuditFieldEncryptor.EnvelopePrefix, StringComparison.Ordinal))));

        var firstEncrypted = finalRecords[0];
        var decryptedAfterShred = await encryptor.DecryptAsync(
            firstEncrypted.Changes![0].NewValue!,
            tenantId,
            subjectA,
            firstEncrypted.Id,
            "NationalId");

        _output.WriteLine(
            $"CH-07: Emitted={10 + 200}, EncryptedPersisted={encryptedSuccessCount}, ShreddedRejections={shreddedRejectionCount}, " +
            $"VerifyPasses={verifyPassCount}, VerifyFailures={verifyFailureCount}, FinalCount={finalRecords.Count}, " +
            $"FinalChainValid={finalVerify.IsValid} ({finalVerify.VerifiedCount}), DecryptedAfterShred={decryptedAfterShred}, PlaintextLeak={anyPlaintextLeaked}");

        unexpectedErrors.Should().BeEmpty();
        verifyFailureCount.Should().Be(0);
        verifyPassCount.Should().Be(150);
        shreddedRejectionCount.Should().BeGreaterThan(0);
        (encryptedSuccessCount + shreddedRejectionCount).Should().Be(210);
        anyPlaintextLeaked.Should().BeFalse();
        decryptedAfterShred.Should().Be(AesGcmAuditFieldEncryptor.ShreddedPlaceholder);
        finalVerify.IsValid.Should().BeTrue();
        finalVerify.VerifiedCount.Should().Be(finalRecords.Count);
    }

    // CH-08: 1,000-record AppendBatchAsync mixing 20 tenants through Buffered + Integrity + SQLite

    [Fact(Timeout = 60000)]
    public async Task CH08_Mixed20TenantBatch1000Records_BufferedAndIntegrityAndSqliteSingleTenantStore_PartitionsCleanly()
    {
        using var sqliteEnv = SqliteTestHost.Create();
        var hmac = CreateHmacService();

        var integrity = new IntegrityAuditStoreDecorator(sqliteEnv.Store, hmac);
        var buffered = new BufferedAuditStoreDecorator(integrity, new BufferedAuditStoreOptions
        {
            Capacity = 2000,
            BatchSize = 100,
            FlushInterval = TimeSpan.FromMilliseconds(25),
            WorkerCount = 4
        });

        const int tenantCount = 20;
        const int recordsPerTenant = 50;
        const int total = tenantCount * recordsPerTenant;

        var baseTime = new DateTimeOffset(2026, 12, 13, 13, 0, 0, TimeSpan.Zero);
        var mixedBatch = new List<AuditRecord>(total);

        for (int i = 0; i < recordsPerTenant; i++)
        {
            for (int t = 0; t < tenantCount; t++)
            {
                mixedBatch.Add(AuditRecordBuilder.Create()
                    .WithTenant($"tenant-ch08-{t:D2}")
                    .WithOccurredAt(baseTime.AddMilliseconds((i * tenantCount) + t))
                    .WithAction("BATCH_OP")
                    .WithResource("Entity", $"ent-{t:D2}-{i:D2}")
                    .Build());
            }
        }

        // Confirm raw SqliteAuditStore rejects mixed-tenant batch directly
        Func<Task> rawMixedAct = async () => await sqliteEnv.Store.AppendBatchAsync(mixedBatch.Take(2).ToList());
        await rawMixedAct.Should().ThrowAsync<InvalidOperationException>();

        await buffered.AppendBatchAsync(mixedBatch);
        await buffered.DisposeAsync();

        int totalPersisted = 0;
        int validTenantChains = 0;
        var seenIds = new HashSet<Guid>();

        for (int t = 0; t < tenantCount; t++)
        {
            var tenantId = $"tenant-ch08-{t:D2}";
            var queryResult = await sqliteEnv.Store.QueryAsync(new AuditQuery
            {
                TenantId = tenantId,
                PageSize = 100
            });

            queryResult.Records.Should().HaveCount(recordsPerTenant);
            foreach (var r in queryResult.Records)
            {
                r.Context.TenantId.Value.Should().Be(tenantId);
                seenIds.Add(r.Id);
            }

            totalPersisted += queryResult.Records.Count;

            var verify = await sqliteEnv.Verifier.VerifyChainAsync(
                tenantId,
                baseTime.AddMinutes(-1),
                baseTime.AddMinutes(5));
            verify.IsValid.Should().BeTrue($"tenant {tenantId} chain must be valid: {verify.FailureReason}");
            verify.VerifiedCount.Should().Be(recordsPerTenant);
            if (verify.IsValid) validTenantChains++;
        }

        _output.WriteLine(
            $"CH-08: Emitted={total}, Persisted={totalPersisted}, UniqueIds={seenIds.Count}, Lost={total - totalPersisted}, " +
            $"Duplicates={totalPersisted - seenIds.Count}, ValidTenantChains={validTenantChains}/{tenantCount}, Dropped={buffered.DroppedRecordCount}");

        totalPersisted.Should().Be(total);
        seenIds.Count.Should().Be(total);
        validTenantChains.Should().Be(tenantCount);
    }

    // CH-09: Adversarial payload (2 MB strings, broken UTF-16 surrogates, \0, ~, |, #, sec1#, 1000 duplicate Fields)

    [Fact]
    public async Task CH09_AdversarialPayload_2MbStringsBrokenSurrogatesControlCharsDelimitersAnd1000DuplicateFields_FullPipeline()
    {
        var hmac = CreateHmacService();
        var config = new AuditConfiguration
        {
            MaxStringLength = 4000,
            EnableIntegrityChain = true,
            SanitizeContextMetadata = true
        };
        var sensitivity = new AuditSensitivityPipeline(config);
        var store = new InMemoryAuditStore();
        var pipeline = new IntegrityAuditStoreDecorator(store, hmac, sensitivityPipeline: sensitivity);

        // 2 MB UTF-16 string (1,048,576 chars = 2 MiB) + 2,097,152 char string, with \0, \r\n, delimiters, and surrogate boundary
        var prefixWithDelimiters = "a\0b~c|d#e sec1#key1#\r\n";
        var boundaryStr = new string('X', 3999 - prefixWithDelimiters.Length) + "\uD83D\uDE00" + new string('Y', 1_048_576);
        var twoMbPayload = prefixWithDelimiters + boundaryStr;
        var brokenSurrogateStr = "broken_\uD800_mid_\uDC00_end_\uD800";

        var adversarialChanges = new List<AuditChange>(1000);
        for (int i = 0; i < 1000; i++)
        {
            var val = i == 0
                ? twoMbPayload
                : i == 1
                    ? brokenSurrogateStr
                    : $"val~{i}|#{i % 17}sec1#key1#\0";
            adversarialChanges.Add(new AuditChange("DuplicateField", $"old~{i % 7}|#", val));
        }

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch09|~#sec1#")
            .WithActor(AuditActorType.User, "actor~|#09", twoMbPayload)
            .WithAction("ADVERSARIAL_~|#")
            .WithResource("Payload~|", "res#sec1#", "Agg~|", "agg#1")
            .WithErrorCode(brokenSurrogateStr + new string('Z', 5000))
            .WithUserAgent("UA\0\r\nsec1#|~" + new string('U', 1_048_576))
            .WithMetadata("adv~key#", twoMbPayload)
            .WithMetadata("broken", brokenSurrogateStr)
            .WithChanges(adversarialChanges)
            .Build();

        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        await pipeline.AppendAsync(record);
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        store.Count.Should().Be(1);
        var persisted = store.Records[0];

        // Verify sanitization & safe truncation
        persisted.Actor.DisplayName!.Should().NotContain("\0");
        persisted.Actor.DisplayName!.Should().NotContain("\r");
        persisted.Actor.DisplayName!.Should().NotContain("\n");
        persisted.Actor.DisplayName!.Length.Should().BeLessThanOrEqualTo(config.MaxStringLength + "[TRUNCATED]".Length);
        persisted.Actor.DisplayName!.Should().EndWith("[TRUNCATED]");
        // High surrogate at index 3999 (after stripping \0,\r,\n) must NOT be left dangling if split
        var displayBody = persisted.Actor.DisplayName[..^"[TRUNCATED]".Length];
        if (displayBody.Length > 0)
        {
            char.IsHighSurrogate(displayBody[^1]).Should().BeFalse("truncation must not leave a trailing high surrogate");
        }

        persisted.Changes.Should().HaveCount(1000);
        persisted.Changes![0].NewValue!.Should().NotContain("\0");
        persisted.Changes[0].NewValue!.Length.Should().BeLessThanOrEqualTo(config.MaxStringLength + "[TRUNCATED]".Length);

        // Verify direct HMAC check
        hmac.Verify(persisted).Should().BeTrue();

        // JSON round-trip (ChaosJsonContext) and re-verify HMAC
        var json = JsonSerializer.Serialize(persisted, ChaosJsonContext.Default.AuditRecord);
        var roundTripped = JsonSerializer.Deserialize(json, ChaosJsonContext.Default.AuditRecord);
        roundTripped.Should().NotBeNull();
        var roundTripVerify = hmac.Verify(roundTripped!);

        _output.WriteLine(
            $"CH-09: Emitted=1, Persisted={store.Count}, AllocBytes={allocBytes}, JsonLength={json.Length}, " +
            $"DirectHmacValid={hmac.Verify(persisted)}, RoundTripHmacValid={roundTripVerify}");

        roundTripVerify.Should().BeTrue("HMAC verification must remain deterministic after JSON round-trip even with broken surrogates, delimiters, and 1000 duplicate fields");
    }

    // CH-10: ActivityListener / IAuditSecurityAlertSink throwing exceptions under OpenTelemetry + SecurityAlert + Store

    [Fact]
    public async Task CH10_ObservabilityAndAlertSinkFailures_OpenTelemetryAndSecurityAlert_StorePersistenceIsolation()
    {
        var hmac = CreateHmacService();
        var backingStore = new InMemoryAuditStore();

        var throwingSink = new ThrowingSecurityAlertSink();
        var healthySink = new InMemoryAuditSecurityAlertSink();
        var alertLogger = new CapturingLogger<SecurityAlertAuditStoreDecorator>();

        var securityAlertDecorator = new SecurityAlertAuditStoreDecorator(
            new IntegrityAuditStoreDecorator(backingStore, hmac),
            new IAuditSecurityAlertSink[] { throwingSink, healthySink },
            logger: alertLogger);

        // Load real OpenTelemetryAuditStoreDecorator from OpenTelemetry.Tests build output
        var otelHost = OpenTelemetryTestHost.Create();
        var otelDecorator = otelHost.CreateStoreDecorator(securityAlertDecorator);

        // Part A: Throwing IAuditSecurityAlertSink must NOT abort or lose persistence
        var breakGlassRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch10")
            .WithAction(AuditAction.BreakGlassActivated)
            .WithSecurityClassification(AuditSecurityClassification.BreakGlass)
            .Build();

        await otelDecorator.AppendAsync(breakGlassRecord);

        backingStore.Count.Should().Be(1, "throwing IAuditSecurityAlertSink must not lose or abort persistence");
        healthySink.Alerts.Should().ContainSingle();
        alertLogger.ErrorOnlyCount.Should().Be(1);

        // Part B: Throwing ActivityListener (ActivityStarted & ActivityStopped) under OpenTelemetryAuditStoreDecorator
        int listenerStartedCaught = 0;
        int listenerStoppedCaught = 0;

        using (var throwingStartListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "EricksonLopez.Auditing",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = act =>
            {
                if (act.OperationName == "Audit.Append")
                {
                    throw new InvalidOperationException("Simulated ActivityStarted listener failure");
                }
            }
        })
        {
            ActivitySource.AddActivityListener(throwingStartListener);
            var recStartFail = AuditRecordBuilder.Create()
                .WithTenant("tenant-ch10")
                .WithAction("OTEL_START_FAIL")
                .Build();
            try
            {
                await otelDecorator.AppendAsync(recStartFail);
            }
            catch (InvalidOperationException)
            {
                listenerStartedCaught++;
            }
        }

        using (var throwingStopListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "EricksonLopez.Auditing",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = act =>
            {
                if (act.OperationName == "Audit.Append")
                {
                    throw new InvalidOperationException("Simulated ActivityStopped listener failure");
                }
            }
        })
        {
            ActivitySource.AddActivityListener(throwingStopListener);
            var recStopFail = AuditRecordBuilder.Create()
                .WithTenant("tenant-ch10")
                .WithAction("OTEL_STOP_FAIL")
                .Build();
            try
            {
                await otelDecorator.AppendAsync(recStopFail);
            }
            catch (InvalidOperationException)
            {
                listenerStoppedCaught++;
            }
        }

        var verify = VerifyInMemoryChain(backingStore.ForTenant("tenant-ch10"), hmac);

        _output.WriteLine(
            $"CH-10: Emitted=3, Persisted={backingStore.Count}, Lost={3 - backingStore.Count}, " +
            $"AlertSinkThrowingIsolated={backingStore.Count >= 1}, ListenerStartExceptions={listenerStartedCaught}, " +
            $"ListenerStopExceptions={listenerStoppedCaught}, ChainValid={verify.IsValid} ({verify.VerifiedCount})");

        // Assert observability isolation contract: neither AlertSink nor ActivityListener failures should lose or abort audit store persistence
        listenerStartedCaught.Should().Be(0, "ActivityListener.ActivityStarted failure must not abort store persistence");
        listenerStoppedCaught.Should().Be(0, "ActivityListener.ActivityStopped failure must not propagate after persistence");
        backingStore.Count.Should().Be(3);
        verify.IsValid.Should().BeTrue();
    }

    // CH-11: Simulated process restart with 200 pending outbox messages and 50 duplicate redeliveries

    [Fact(Timeout = 60000)]
    public async Task CH11_SimulatedProcessRestart_200PendingOutboxMessagesWith50DuplicateRedelivery_ConvergesCleanlyWithValidChain()
    {
        var hmac = CreateHmacService();
        var outboxStore = new PersistentSimulatedOutboxStore();
        var destinationStore = new InMemoryAuditStore();

        // Step 1: Enqueue 200 chained records into Outbox via IntegrityAuditStoreDecorator(OutboxAuditStore)
        var producerStore = new IntegrityAuditStoreDecorator(new OutboxAuditStore(outboxStore), hmac);
        var baseTime = new DateTimeOffset(2026, 12, 13, 13, 30, 0, TimeSpan.Zero);

        const int totalMessages = 200;
        const int crashAfterPersisting = 50;

        for (int i = 0; i < totalMessages; i++)
        {
            var r = AuditRecordBuilder.Create()
                .WithTenant("tenant-ch11")
                .WithOccurredAt(baseTime.AddMilliseconds(i * 10))
                .WithAction($"OUTBOX_OP_{i:D3}")
                .WithResource("Job", $"job-{i:D3}")
                .Build();
            await producerStore.AppendAsync(r);
        }

        outboxStore.PendingCount.Should().Be(totalMessages);

        // Step 2: Process 1 delivers first 50 messages to destinationStore, then simulates crash BEFORE MarkProcessedAsync
        var crashingOutboxView = new CrashBeforeMarkProcessedOutboxStore(outboxStore, crashAfterMarkCalls: 0);
        using (var preCrashProcessor = new OutboxBackgroundProcessor(
            crashingOutboxView,
            destinationStore,
            batchSize: crashAfterPersisting,
            pollInterval: TimeSpan.FromMilliseconds(10),
            reader: destinationStore))
        {
            await preCrashProcessor.ProcessPendingBatchAsync();
        }

        // First 50 records are already in destinationStore, yet all 200 remain pending in outboxStore!
        destinationStore.Count.Should().Be(crashAfterPersisting);
        outboxStore.PendingCount.Should().Be(totalMessages);

        // Step 3: Simulated process restart with brand-new OutboxBackgroundProcessor (empty _dispatchedIds)
        using var restartedProcessor = new OutboxBackgroundProcessor(
            outboxStore,
            destinationStore,
            batchSize: 50,
            pollInterval: TimeSpan.FromMilliseconds(10),
            reader: destinationStore);

        int totalProcessedAfterRestart = 0;
        int batchProcessed;
        do
        {
            batchProcessed = await restartedProcessor.ProcessPendingBatchAsync();
            totalProcessedAfterRestart += batchProcessed;
        }
        while (batchProcessed > 0);

        var finalRecords = destinationStore.ForTenant("tenant-ch11");
        var distinctIds = finalRecords.Select(r => r.Id).Distinct().Count();
        var verify = VerifyInMemoryChain(finalRecords, hmac);

        // Also confirm a new post-restart OutboxAuditStore (with destination reader) appends #201 chained to #200
        var postRestartProducer = new IntegrityAuditStoreDecorator(new OutboxAuditStore(outboxStore, destinationStore), hmac);
        var r201 = AuditRecordBuilder.Create()
            .WithTenant("tenant-ch11")
            .WithOccurredAt(baseTime.AddMilliseconds(totalMessages * 10))
            .WithAction("POST_RESTART_OP")
            .WithResource("Job", "job-200")
            .Build();
        await postRestartProducer.AppendAsync(r201);
        await restartedProcessor.ProcessPendingBatchAsync();

        var finalWith201 = destinationStore.ForTenant("tenant-ch11");
        var verifyWith201 = VerifyInMemoryChain(finalWith201, hmac);

        _output.WriteLine(
            $"CH-11: Emitted=200 (+1 post-restart), PersistedPreRestart=50, ProcessedOnRestart={totalProcessedAfterRestart}, " +
            $"ConvergedCount={finalRecords.Count}, DistinctIds={distinctIds}, Duplicates={finalRecords.Count - distinctIds}, " +
            $"Verify200={verify.IsValid} ({verify.VerifiedCount}), Verify201={verifyWith201.IsValid} ({verifyWith201.VerifiedCount})");

        totalProcessedAfterRestart.Should().Be(totalMessages);
        finalRecords.Should().HaveCount(totalMessages);
        distinctIds.Should().Be(totalMessages);
        outboxStore.PendingCount.Should().Be(0);
        verify.IsValid.Should().BeTrue();
        verify.VerifiedCount.Should().Be(totalMessages);
        verifyWith201.IsValid.Should().BeTrue();
        verifyWith201.VerifiedCount.Should().Be(totalMessages + 1);
    }

    // CH-12: Deliberate 1-bit corruption on integrity_hash, previous_hash, changes_json, and occurred_at

    [Fact(Timeout = 60000)]
    public async Task CH12_Deliberate1BitCorruption_IntegrityHashPreviousHashChangesJsonOccurredAt_DetectedAcrossSqliteAndVerifiers()
    {
        var hmac = CreateHmacService();
        const string tenantId = "tenant-ch12";
        var t0 = new DateTimeOffset(2026, 12, 13, 14, 0, 0, 123, TimeSpan.Zero);

        var cleanRecords = new List<AuditRecord>(5);
        using var baselineSqlite = SqliteTestHost.Create();
        var integrity = new IntegrityAuditStoreDecorator(baselineSqlite.Store, hmac);

        for (int i = 0; i < 5; i++)
        {
            var r = AuditRecordBuilder.Create()
                .WithTenant(tenantId)
                .WithOccurredAt(t0.AddSeconds(i))
                .WithAction($"OP_{i}")
                .WithResource("Account", $"acc-{i}")
                .AddChange("Balance", $"{100 + i}", $"{200 + i}")
                .Build();
            await integrity.AppendAsync(r);
        }

        var persisted = (await baselineSqlite.Store.QueryAsync(new AuditQuery { TenantId = tenantId, PageSize = 10 })).Records;
        persisted.Should().HaveCount(5);
        cleanRecords.AddRange(persisted);

        var baselineVerify = await baselineSqlite.Verifier.VerifyChainAsync(tenantId, t0.AddMinutes(-1), t0.AddMinutes(5));
        baselineVerify.IsValid.Should().BeTrue();
        baselineVerify.VerifiedCount.Should().Be(5);

        var targetRecord = cleanRecords[2]; // Record #3 (index 2)
        var targetId = targetRecord.Id;

        // Test 1: 1-bit flip on integrity_hash in real SQLite DB
        var integrityCorruptedResult = await RunSqliteTamperAsync(
            cleanRecords,
            targetId,
            "integrity_hash",
            FlipLowestBitOfAsciiChar(targetRecord.IntegrityHash!, 0),
            hmac,
            t0);
        integrityCorruptedResult.IsValid.Should().BeFalse();
        integrityCorruptedResult.FirstFailedRecordId.Should().Be(targetId);
        integrityCorruptedResult.FailureReason.Should().Contain("Integrity hash mismatch");

        // Test 2: 1-bit flip on previous_hash in real SQLite DB
        var prevHashCorruptedResult = await RunSqliteTamperAsync(
            cleanRecords,
            targetId,
            "previous_hash",
            FlipLowestBitOfAsciiChar(targetRecord.PreviousHash!, 0),
            hmac,
            t0);
        prevHashCorruptedResult.IsValid.Should().BeFalse();
        prevHashCorruptedResult.FirstFailedRecordId.Should().Be(targetId);
        prevHashCorruptedResult.FailureReason.Should().Contain("Chain break");

        // Test 3: 1-bit flip on changes (changes_json) in real SQLite DB
        var originalChangesJson = SerializeChangesJson(targetRecord.Changes!);
        int balanceValIndex = originalChangesJson.IndexOf("202", StringComparison.Ordinal);
        balanceValIndex.Should().BeGreaterThanOrEqualTo(0);
        var tamperedChangesJson = FlipLowestBitOfAsciiChar(originalChangesJson, balanceValIndex);
        var changesCorruptedResult = await RunSqliteTamperAsync(
            cleanRecords,
            targetId,
            "changes",
            tamperedChangesJson,
            hmac,
            t0);
        changesCorruptedResult.IsValid.Should().BeFalse();
        changesCorruptedResult.FirstFailedRecordId.Should().Be(targetId);
        changesCorruptedResult.FailureReason.Should().Contain("Integrity hash mismatch");

        // Test 4: 1-bit flip on occurred_at (millisecond digit) in real SQLite DB
        var originalOccurredAtStr = targetRecord.OccurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        int dotIndex = originalOccurredAtStr.IndexOf('.');
        dotIndex.Should().BeGreaterThan(0);
        var tamperedOccurredAtMs = FlipLowestBitOfAsciiChar(originalOccurredAtStr, dotIndex + 3); // 3rd fractional digit = 1 ms
        var occurredAtMsCorruptedResult = await RunSqliteTamperAsync(
            cleanRecords,
            targetId,
            "occurred_at",
            tamperedOccurredAtMs,
            hmac,
            t0);
        occurredAtMsCorruptedResult.IsValid.Should().BeFalse();
        occurredAtMsCorruptedResult.FirstFailedRecordId.Should().Be(targetId);
        occurredAtMsCorruptedResult.FailureReason.Should().Contain("Integrity hash mismatch");

        // Cross-check the other 4 SQL verifiers (PostgreSQL, SqlServer, MySql, Oracle) with 1-bit corrupted rows
        var sqlVerifierHost = SqlVerifiersHost.Create();
        var verifierNames = new[] { "PostgreSql", "SqlServer", "MySql", "Oracle" };
        int allVerifierChecks = 0;

        foreach (var verifierName in verifierNames)
        {
            foreach (var field in new[] { "integrity_hash", "previous_hash", "changes_json", "occurred_at" })
            {
                var res = await sqlVerifierHost.VerifyCorruptedRowAsync(verifierName, cleanRecords, 2, field, hmac, t0);
                res.IsValid.Should().BeFalse($"{verifierName} verifier must detect 1-bit corruption on {field}");
                res.FirstFailedRecordId.Should().Be(targetId, $"{verifierName} verifier must pinpoint FirstFailedRecordId for {field}");
                if (field == "previous_hash")
                {
                    res.FailureReason.Should().Contain("Chain break");
                }
                else
                {
                    res.FailureReason.Should().Contain("Integrity hash mismatch");
                }
                allVerifierChecks++;
            }
        }

        _output.WriteLine(
            $"CH-12: SQLite 4/4 corruptions detected (integrity_hash->{integrityCorruptedResult.FirstFailedRecordId}, " +
            $"previous_hash->{prevHashCorruptedResult.FirstFailedRecordId}, changes->{changesCorruptedResult.FirstFailedRecordId}, " +
            $"occurred_at->{occurredAtMsCorruptedResult.FirstFailedRecordId}); Cross-SQL-Verifiers={allVerifierChecks}/16 detected");
    }

    private static string SerializeChangesJson(IReadOnlyList<AuditChange> changes)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            for (int i = 0; i < changes.Count; i++)
            {
                var c = changes[i];
                writer.WriteStartObject();
                writer.WriteString("field", c.Field);
                writer.WriteString("oldValue", c.OldValue);
                writer.WriteString("newValue", c.NewValue);
                writer.WriteBoolean("isRedacted", c.IsRedacted);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string FlipLowestBitOfAsciiChar(string input, int index)
    {
        var chars = input.ToCharArray();
        chars[index] = (char)(chars[index] ^ 1);
        return new string(chars);
    }

    private static async Task<AuditIntegrityVerificationResult> RunSqliteTamperAsync(
        IReadOnlyList<AuditRecord> cleanRecords,
        Guid targetId,
        string columnName,
        string tamperedValue,
        HmacAuditIntegrityService hmac,
        DateTimeOffset t0)
    {
        using var env = SqliteTestHost.Create();
        await env.Store.AppendBatchAsync(cleanRecords);
        env.ExecuteRogueUpdate(targetId, columnName, tamperedValue);
        return await env.Verifier.VerifyChainAsync("tenant-ch12", t0.AddMinutes(-1), t0.AddMinutes(5));
    }

    // Test Doubles & Cross-Assembly Hosts

    [JsonSerializable(typeof(AuditRecord))]
    [JsonSerializable(typeof(IReadOnlyList<AuditRecord>))]
    [JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
    [JsonSerializable(typeof(Dictionary<string, string>))]
    [JsonSerializable(typeof(System.Collections.Immutable.ImmutableDictionary<string, string>))]
    private sealed partial class ChaosJsonContext : JsonSerializerContext
    {
    }

    private sealed class EmptyKeyCryptoProvider : IAuditCryptoKeyProvider
    {
        public ValueTask<byte[]> GetEncryptionKeyAsync(string subjectId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Array.Empty<byte>());

        public ValueTask ShredKeyAsync(string subjectId, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class FaultInjectingAuditStore : IAuditStore
    {
        private readonly IAuditStore _inner;
        private readonly int _failAttemptsBeforeSuccess;
        private readonly Action<int>? _onAttemptFailed;

        public int AppendAttempts { get; private set; }

        public FaultInjectingAuditStore(
            IAuditStore inner,
            int failAttemptsBeforeSuccess,
            Action<int>? onAttemptFailed = null)
        {
            _inner = inner;
            _failAttemptsBeforeSuccess = failAttemptsBeforeSuccess;
            _onAttemptFailed = onAttemptFailed;
        }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            AppendAttempts++;
            if (AppendAttempts <= _failAttemptsBeforeSuccess)
            {
                _onAttemptFailed?.Invoke(AppendAttempts);
                throw new TimeoutException($"Simulated transient timeout on attempt {AppendAttempts}.");
            }

            return _inner.AppendAsync(record, cancellationToken);
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default) =>
            _inner.AppendBatchAsync(records, cancellationToken);

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
            _inner.QueryAsync(query, cancellationToken);
    }

    private sealed class AmbiguousCommitAuditStore : IAuditStore
    {
        private readonly IAuditStore _inner;
        private bool _threwOnce;

        public int AppendCallCount { get; private set; }

        public AmbiguousCommitAuditStore(IAuditStore inner)
        {
            _inner = inner;
        }

        public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            AppendCallCount++;
            await _inner.AppendAsync(record, cancellationToken).ConfigureAwait(false);
            if (!_threwOnce)
            {
                _threwOnce = true;
                throw new IOException("Simulated ambiguous network drop after commit.");
            }
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default) =>
            _inner.AppendBatchAsync(records, cancellationToken);

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
            _inner.QueryAsync(query, cancellationToken);
    }

    private sealed class SilentBrokenAuditStore : IAuditStore
    {
        public int ReceivedCalls { get; private set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            ReceivedCalls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            ReceivedCalls += records.Count;
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
    }

    private sealed class AlwaysFailingAuditStore : IAuditStore
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            throw new TimeoutException("Persistent database outage.");
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            throw new TimeoutException("Persistent database outage.");
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
            throw new TimeoutException("Persistent database outage.");
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private int _warningCount;
        private int _errorOnlyCount;
        private int _criticalCount;

        public int WarningCount => Volatile.Read(ref _warningCount);
        public int ErrorOnlyCount => Volatile.Read(ref _errorOnlyCount);
        public int CriticalCount => Volatile.Read(ref _criticalCount);
        public int ErrorCount => ErrorOnlyCount + CriticalCount;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Interlocked.Increment(ref _warningCount);
            if (logLevel == LogLevel.Error) Interlocked.Increment(ref _errorOnlyCount);
            if (logLevel == LogLevel.Critical) Interlocked.Increment(ref _criticalCount);
        }
    }

    private sealed class ThrowingSecurityAlertSink : IAuditSecurityAlertSink
    {
        public ValueTask EmitAlertAsync(AuditSecurityAlert alert, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated SIEM alert sink failure.");
    }

    private sealed class PersistentSimulatedOutboxStore : IOutboxMessageStore
    {
        private sealed class Entry
        {
            public OutboxAuditMessage Message { get; init; } = null!;
            public bool Processed { get; set; }
            public int FailureCount { get; set; }
        }

        private readonly List<Entry> _entries = new();
        private readonly object _lock = new();

        public int PendingCount
        {
            get
            {
                lock (_lock)
                {
                    return _entries.Count(e => !e.Processed);
                }
            }
        }

        public ValueTask AppendMessageAsync(string eventType, string payload, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                _entries.Add(new Entry
                {
                    Message = new OutboxAuditMessage(Guid.NewGuid(), eventType, payload, DateTimeOffset.UtcNow)
                });
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask<IReadOnlyList<OutboxAuditMessage>> FetchPendingAsync(int batchSize, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                IReadOnlyList<OutboxAuditMessage> pending = _entries
                    .Where(e => !e.Processed)
                    .Take(batchSize)
                    .Select(e => e.Message)
                    .ToList();
                return ValueTask.FromResult(pending);
            }
        }

        public ValueTask MarkProcessedAsync(Guid messageId, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                var found = _entries.FirstOrDefault(e => e.Message.Id == messageId);
                if (found is not null)
                {
                    found.Processed = true;
                }
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask MarkFailedAsync(Guid messageId, string errorMessage, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                var found = _entries.FirstOrDefault(e => e.Message.Id == messageId);
                if (found is not null)
                {
                    found.FailureCount++;
                }
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CrashBeforeMarkProcessedOutboxStore : IOutboxMessageStore
    {
        private readonly PersistentSimulatedOutboxStore _inner;
        private readonly int _crashAfterMarkCalls;
        private int _markCalls;

        public CrashBeforeMarkProcessedOutboxStore(PersistentSimulatedOutboxStore inner, int crashAfterMarkCalls)
        {
            _inner = inner;
            _crashAfterMarkCalls = crashAfterMarkCalls;
        }

        public ValueTask AppendMessageAsync(string eventType, string payload, CancellationToken cancellationToken = default) =>
            _inner.AppendMessageAsync(eventType, payload, cancellationToken);

        public ValueTask<IReadOnlyList<OutboxAuditMessage>> FetchPendingAsync(int batchSize, CancellationToken cancellationToken = default) =>
            _inner.FetchPendingAsync(batchSize, cancellationToken);

        public ValueTask MarkProcessedAsync(Guid messageId, CancellationToken cancellationToken = default)
        {
            if (_markCalls >= _crashAfterMarkCalls)
            {
                throw new IOException("Simulated process crash before outbox MarkProcessedAsync commit.");
            }

            _markCalls++;
            return _inner.MarkProcessedAsync(messageId, cancellationToken);
        }

        public ValueTask MarkFailedAsync(Guid messageId, string errorMessage, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class SharedDefaultPluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public SharedDefaultPluginLoadContext(string pluginPath)
            : base(isCollectible: false)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);
        }

        [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "Test-only cross-assembly chaos harness.")]
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            foreach (var loaded in Default.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return loaded;
                }
            }

            var defaultCandidate = Path.Combine(AppContext.BaseDirectory, $"{assemblyName.Name}.dll");
            if (File.Exists(defaultCandidate))
            {
                return Default.LoadFromAssemblyPath(defaultCandidate);
            }

            var resolved = _resolver.ResolveAssemblyToPath(assemblyName);
            return resolved is not null ? LoadFromAssemblyPath(resolved) : null;
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            var resolved = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return resolved is not null ? LoadUnmanagedDllFromPath(resolved) : IntPtr.Zero;
        }
    }

    private sealed class SqliteTestHost : IDisposable
    {
        private static readonly SharedDefaultPluginLoadContext PluginContext = CreateIntegrationLoadContext();
        private readonly string _dbPath;
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicMethods)]
        private readonly Type _sqliteConnectionType;

        public IAuditStore Store { get; }
        public IAuditIntegrityVerifier Verifier { get; }

        private SqliteTestHost(
            string dbPath,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicMethods)] Type sqliteConnectionType,
            IAuditStore store,
            IAuditIntegrityVerifier verifier)
        {
            _dbPath = dbPath;
            _sqliteConnectionType = sqliteConnectionType;
            Store = store;
            Verifier = verifier;
        }

        [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "Test-only cross-assembly chaos harness.")]
        [UnconditionalSuppressMessage("Trimming", "IL2067:Target parameter has DynamicallyAccessedMembers", Justification = "Test-only cross-assembly chaos harness.")]
        [UnconditionalSuppressMessage("Trimming", "IL2072:Target parameter has DynamicallyAccessedMembers", Justification = "Test-only cross-assembly chaos harness.")]
        [UnconditionalSuppressMessage("Trimming", "IL2075:Target object has DynamicallyAccessedMembers", Justification = "Test-only cross-assembly chaos harness.")]
        public static SqliteTestHost Create()
        {
            // Ensure core assemblies are loaded in Default ALC before plugin resolution
            _ = typeof(AuditRecord).Assembly;
            _ = typeof(IntegrityAuditStoreDecorator).Assembly;
            _ = typeof(InMemoryAuditStore).Assembly;

            var repoRoot = GetRepoRoot();
            var cfg = GetCurrentBuildConfiguration();
            var tfm = GetCurrentTfm();
            var integrationBinDir = Path.Combine(repoRoot, "tests", "EricksonLopez.Auditing.IntegrationTests", "bin", cfg, tfm);

            var sqliteAsm = PluginContext.LoadFromAssemblyPath(Path.Combine(integrationBinDir, "EricksonLopez.Auditing.Sqlite.dll"));
            var msSqliteAsm = PluginContext.LoadFromAssemblyPath(Path.Combine(integrationBinDir, "Microsoft.Data.Sqlite.dll"));

            var sqliteConnType = msSqliteAsm.GetType("Microsoft.Data.Sqlite.SqliteConnection", throwOnError: true)!;
            var optionsType = sqliteAsm.GetType("EricksonLopez.Auditing.Sqlite.SqliteAuditStoreOptions", throwOnError: true)!;
            var storeType = sqliteAsm.GetType("EricksonLopez.Auditing.Sqlite.SqliteAuditStore", throwOnError: true)!;
            var verifierType = sqliteAsm.GetType("EricksonLopez.Auditing.Sqlite.SqliteAuditIntegrityVerifier", throwOnError: true)!;

            var dbPath = Path.Combine(Path.GetTempPath(), $"audit_chaos_{Guid.NewGuid():N}.db");
            var schemaPath = Path.Combine(repoRoot, "src", "EricksonLopez.Auditing.Sqlite", "Migrations", "001_initial_schema.sql");
            var schemaSql = File.ReadAllText(schemaPath);

            using (var initConn = (DbConnection)Activator.CreateInstance(sqliteConnType, $"Data Source={dbPath}")!)
            {
                initConn.Open();
                using var cmd = initConn.CreateCommand();
                cmd.CommandText = schemaSql;
                cmd.ExecuteNonQuery();
            }

            var options = Activator.CreateInstance(optionsType)!;
            optionsType.GetProperty("ConnectionFactory")!.SetValue(
                options,
                new Func<IDbConnection>(() => (IDbConnection)Activator.CreateInstance(sqliteConnType, $"Data Source={dbPath}")!));
            optionsType.GetProperty("Table")!.SetValue(options, "audit_records");

            var store = (IAuditStore)Activator.CreateInstance(storeType, options, null)!;
            var hmac = CreateHmacService();
            var verifier = (IAuditIntegrityVerifier)Activator.CreateInstance(verifierType, options, hmac)!;

            return new SqliteTestHost(dbPath, sqliteConnType, store, verifier);
        }

        public void ExecuteRogueUpdate(Guid recordId, string columnName, string tamperedValue)
        {
            using var conn = (DbConnection)Activator.CreateInstance(_sqliteConnectionType, $"Data Source={_dbPath}")!;
            conn.Open();

            using (var dropCmd = conn.CreateCommand())
            {
                dropCmd.CommandText = "DROP TRIGGER IF EXISTS tr_audit_records_no_update;";
                dropCmd.ExecuteNonQuery();
            }

            try
            {
                using var updateCmd = conn.CreateCommand();
                updateCmd.CommandText = $"UPDATE audit_records SET {columnName} = @Val WHERE id = @Id;";
                var pVal = updateCmd.CreateParameter();
                pVal.ParameterName = "@Val";
                pVal.Value = tamperedValue;
                updateCmd.Parameters.Add(pVal);

                var pId = updateCmd.CreateParameter();
                pId.ParameterName = "@Id";
                pId.Value = recordId.ToString();
                updateCmd.Parameters.Add(pId);

                int rows = updateCmd.ExecuteNonQuery();
                rows.Should().Be(1);
            }
            finally
            {
                using var restoreCmd = conn.CreateCommand();
                restoreCmd.CommandText = """
                    CREATE TRIGGER IF NOT EXISTS tr_audit_records_no_update
                    BEFORE UPDATE ON audit_records
                    BEGIN
                        SELECT RAISE(ABORT, 'Audit records are immutable and append-only.');
                    END;
                    """;
                restoreCmd.ExecuteNonQuery();
            }
        }

        [UnconditionalSuppressMessage("Trimming", "IL2075:Target object has DynamicallyAccessedMembers", Justification = "Test-only cross-assembly chaos harness.")]
        public void Dispose()
        {
            var clearAllPools = _sqliteConnectionType.GetMethod("ClearAllPools", BindingFlags.Public | BindingFlags.Static);
            clearAllPools?.Invoke(null, null);
            if (File.Exists(_dbPath))
            {
                try { File.Delete(_dbPath); } catch { }
            }
        }

        private static SharedDefaultPluginLoadContext CreateIntegrationLoadContext()
        {
            var repoRoot = GetRepoRoot();
            var cfg = GetCurrentBuildConfiguration();
            var tfm = GetCurrentTfm();
            var pluginDll = Path.Combine(
                repoRoot,
                "tests",
                "EricksonLopez.Auditing.IntegrationTests",
                "bin",
                cfg,
                tfm,
                "EricksonLopez.Auditing.IntegrationTests.dll");
            return new SharedDefaultPluginLoadContext(pluginDll);
        }
    }

    private sealed class OpenTelemetryTestHost
    {
        private static readonly SharedDefaultPluginLoadContext OtelPluginContext = CreateOtelLoadContext();
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        private readonly Type _decoratorType;

        private OpenTelemetryTestHost([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type decoratorType)
        {
            _decoratorType = decoratorType;
        }

        [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "Test-only cross-assembly chaos harness.")]
        [UnconditionalSuppressMessage("Trimming", "IL2067:Target parameter has DynamicallyAccessedMembers", Justification = "Test-only cross-assembly chaos harness.")]
        [UnconditionalSuppressMessage("Trimming", "IL2072:Target parameter has DynamicallyAccessedMembers", Justification = "Test-only cross-assembly chaos harness.")]
        public static OpenTelemetryTestHost Create()
        {
            _ = typeof(AuditRecord).Assembly;
            _ = typeof(IntegrityAuditStoreDecorator).Assembly;

            var repoRoot = GetRepoRoot();
            var cfg = GetCurrentBuildConfiguration();
            var tfm = GetCurrentTfm();
            var otelDll = Path.Combine(
                repoRoot,
                "tests",
                "EricksonLopez.Auditing.OpenTelemetry.Tests",
                "bin",
                cfg,
                tfm,
                "EricksonLopez.Auditing.OpenTelemetry.dll");
            var asm = OtelPluginContext.LoadFromAssemblyPath(otelDll);
            var decoratorType = asm.GetType("EricksonLopez.Auditing.OpenTelemetry.OpenTelemetryAuditStoreDecorator", throwOnError: true)!;
            return new OpenTelemetryTestHost(decoratorType);
        }

        public IAuditStore CreateStoreDecorator(IAuditStore innerStore)
        {
            return (IAuditStore)Activator.CreateInstance(_decoratorType, innerStore, null)!;
        }

        private static SharedDefaultPluginLoadContext CreateOtelLoadContext()
        {
            var repoRoot = GetRepoRoot();
            var cfg = GetCurrentBuildConfiguration();
            var tfm = GetCurrentTfm();
            var pluginDll = Path.Combine(
                repoRoot,
                "tests",
                "EricksonLopez.Auditing.OpenTelemetry.Tests",
                "bin",
                cfg,
                tfm,
                "EricksonLopez.Auditing.OpenTelemetry.Tests.dll");
            return new SharedDefaultPluginLoadContext(pluginDll);
        }
    }

    private sealed class SqlVerifiersHost
    {
        private static readonly SharedDefaultPluginLoadContext PluginContext = CreateIntegrationLoadContext();
        private readonly string _integrationBinDir;

        private SqlVerifiersHost(string integrationBinDir)
        {
            _integrationBinDir = integrationBinDir;
        }

        public static SqlVerifiersHost Create()
        {
            _ = typeof(AuditRecord).Assembly;
            _ = typeof(IntegrityAuditStoreDecorator).Assembly;

            var repoRoot = GetRepoRoot();
            var cfg = GetCurrentBuildConfiguration();
            var tfm = GetCurrentTfm();
            var dir = Path.Combine(repoRoot, "tests", "EricksonLopez.Auditing.IntegrationTests", "bin", cfg, tfm);
            return new SqlVerifiersHost(dir);
        }

        [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "Test-only cross-assembly chaos harness.")]
        [UnconditionalSuppressMessage("Trimming", "IL2072:Target parameter has DynamicallyAccessedMembers", Justification = "Test-only cross-assembly chaos harness.")]
        [UnconditionalSuppressMessage("Trimming", "IL2075:Target object has DynamicallyAccessedMembers", Justification = "Test-only cross-assembly chaos harness.")]
        public async ValueTask<AuditIntegrityVerificationResult> VerifyCorruptedRowAsync(
            string providerName,
            List<AuditRecord> cleanRecords,
            int corruptIndex,
            string corruptField,
            HmacAuditIntegrityService hmac,
            DateTimeOffset t0)
        {
            var asmName = $"EricksonLopez.Auditing.{providerName}";
            var asm = PluginContext.LoadFromAssemblyPath(Path.Combine(_integrationBinDir, $"{asmName}.dll"));
            var optionsType = asm.GetType($"{asmName}.{providerName}AuditStoreOptions", throwOnError: true)!;
            var verifierType = asm.GetType($"{asmName}.{providerName}AuditIntegrityVerifier", throwOnError: true)!;

            var conn = new VerifierFakeDbConnection(providerName, cleanRecords, corruptIndex, corruptField);
            var options = Activator.CreateInstance(optionsType)!;
            optionsType.GetProperty("ConnectionFactory")!.SetValue(options, new Func<IDbConnection>(() => conn));

            var verifier = (IAuditIntegrityVerifier)Activator.CreateInstance(verifierType, options, hmac)!;
            return await verifier.VerifyChainAsync(cleanRecords[0].Context.TenantId.Value, t0.AddMinutes(-1), t0.AddMinutes(5));
        }

        private static SharedDefaultPluginLoadContext CreateIntegrationLoadContext()
        {
            var repoRoot = GetRepoRoot();
            var cfg = GetCurrentBuildConfiguration();
            var tfm = GetCurrentTfm();
            var pluginDll = Path.Combine(
                repoRoot,
                "tests",
                "EricksonLopez.Auditing.IntegrationTests",
                "bin",
                cfg,
                tfm,
                "EricksonLopez.Auditing.IntegrationTests.dll");
            return new SharedDefaultPluginLoadContext(pluginDll);
        }
    }

    private sealed class VerifierFakeDbConnection : DbConnection
    {
        private readonly string _providerName;
        private readonly IReadOnlyList<AuditRecord> _cleanRecords;
        private readonly int _corruptIndex;
        private readonly string _corruptField;
        private ConnectionState _state = ConnectionState.Closed;

        public VerifierFakeDbConnection(
            string providerName,
            IReadOnlyList<AuditRecord> cleanRecords,
            int corruptIndex,
            string corruptField)
        {
            _providerName = providerName;
            _cleanRecords = cleanRecords;
            _corruptIndex = corruptIndex;
            _corruptField = corruptField;
        }

        [AllowNull]
        public override string ConnectionString { get; set; } = "FakeVerifier";
        public override string Database => _providerName;
        public override string DataSource => _providerName;
        public override string ServerVersion => "1.0";
        public override ConnectionState State => _state;

        public override void ChangeDatabase(string databaseName) { }
        public override void Close() => _state = ConnectionState.Closed;
        public override void Open() => _state = ConnectionState.Open;

        public override Task OpenAsync(CancellationToken cancellationToken)
        {
            _state = ConnectionState.Open;
            return Task.CompletedTask;
        }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new VerifierFakeDbTransaction(this);
        protected override ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken) =>
            ValueTask.FromResult<DbTransaction>(new VerifierFakeDbTransaction(this));

        protected override DbCommand CreateDbCommand() => new VerifierFakeDbCommand(this);

        internal static bool IsPredecessorScalarQuery(string sql) =>
            sql.Contains("integrity_hash", StringComparison.OrdinalIgnoreCase) &&
            sql.Contains("occurred_at <", StringComparison.OrdinalIgnoreCase) &&
            !sql.Contains("action_code", StringComparison.OrdinalIgnoreCase);

        internal static bool IsMainSelectQuery(string sql) =>
            sql.Contains("action_code", StringComparison.OrdinalIgnoreCase);

        internal VerifierFakeDataReader CreateCorruptedReader() =>
            new VerifierFakeDataReader(_providerName, _cleanRecords, _corruptIndex, _corruptField);
    }

    private sealed class VerifierFakeDbTransaction : DbTransaction
    {
        private readonly DbConnection _conn;
        public VerifierFakeDbTransaction(DbConnection conn) => _conn = conn;
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;
        protected override DbConnection DbConnection => _conn;
        public override void Commit() { }
        public override void Rollback() { }
    }

    private sealed class VerifierFakeDbCommand : DbCommand
    {
        private readonly VerifierFakeDbConnection _conn;
        private readonly VerifierFakeParameterCollection _parameters = new();

        public VerifierFakeDbCommand(VerifierFakeDbConnection conn) => _conn = conn;

        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => _parameters;
        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken) => Task.FromResult(0);
        public override object? ExecuteScalar() => VerifierFakeDbConnection.IsPredecessorScalarQuery(CommandText) ? null : null;
        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken) => Task.FromResult<object?>(null);
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new VerifierFakeParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) =>
            VerifierFakeDbConnection.IsMainSelectQuery(CommandText)
                ? (DbDataReader)_conn.CreateCorruptedReader()
                : new EmptyDataReader();

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
            Task.FromResult(ExecuteDbDataReader(behavior));
    }

    private sealed class VerifierFakeParameter : DbParameter
    {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class VerifierFakeParameterCollection : DbParameterCollection
    {
        private readonly List<DbParameter> _items = new();
        public override int Count => _items.Count;
        public override object SyncRoot => _items;
        public override int Add(object value) { _items.Add((DbParameter)value); return _items.Count - 1; }
        public override void AddRange(Array values) { foreach (DbParameter p in values) _items.Add(p); }
        public override void Clear() => _items.Clear();
        public override bool Contains(object value) => _items.Contains((DbParameter)value);
        public override bool Contains(string value) => _items.Any(p => p.ParameterName == value);
        public override void CopyTo(Array array, int index) => ((System.Collections.ICollection)_items).CopyTo(array, index);
        public override System.Collections.IEnumerator GetEnumerator() => _items.GetEnumerator();
        protected override DbParameter GetParameter(int index) => _items[index];
        protected override DbParameter GetParameter(string parameterName) => _items.First(p => p.ParameterName == parameterName);
        public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);
        public override int IndexOf(string parameterName) => _items.FindIndex(p => p.ParameterName == parameterName);
        public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);
        public override void Remove(object value) => _items.Remove((DbParameter)value);
        public override void RemoveAt(int index) => _items.RemoveAt(index);
        public override void RemoveAt(string parameterName) => _items.RemoveAll(p => p.ParameterName == parameterName);
        protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) { }
    }

    private sealed class EmptyDataReader : DbDataReader
    {
        public override object this[int ordinal] => throw new NotSupportedException();
        public override object this[string name] => throw new NotSupportedException();
        public override int Depth => 0;
        public override int FieldCount => 0;
        public override bool HasRows => false;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
        public override string GetDataTypeName(int ordinal) => string.Empty;
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override System.Collections.IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
        public override Type GetFieldType(int ordinal) => typeof(object);
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override string GetName(int ordinal) => string.Empty;
        public override int GetOrdinal(string name) => -1;
        public override string GetString(int ordinal) => string.Empty;
        public override object GetValue(int ordinal) => DBNull.Value;
        public override int GetValues(object[] values) => 0;
        public override bool IsDBNull(int ordinal) => true;
        public override bool NextResult() => false;
        public override bool Read() => false;
    }

    private sealed class VerifierFakeDataReader : DbDataReader
    {
        private readonly string[] _columns;
        private readonly List<object?[]> _rows;
        private int _index = -1;

        public VerifierFakeDataReader(
            string providerName,
            IReadOnlyList<AuditRecord> cleanRecords,
            int corruptIndex,
            string corruptField)
        {
            bool isOracle = string.Equals(providerName, "Oracle", StringComparison.Ordinal);
            bool isMySql = string.Equals(providerName, "MySql", StringComparison.Ordinal);
            bool isPostgreSql = string.Equals(providerName, "PostgreSql", StringComparison.Ordinal);

            _columns = isOracle
                ? new[]
                {
                    "ID", "OCCURRED_AT", "TENANT_ID", "SOURCE",
                    "ACTOR_TYPE", "ACTOR_ID", "ACTOR_NAME",
                    "ACTION_CODE", "RESOURCE_TYPE", "RESOURCE_ID", "AGGREGATE_TYPE", "AGGREGATE_ID",
                    "OUTCOME", "ERROR_CODE",
                    "CORRELATION_ID", "CAUSATION_ID", "REQUEST_ID", "IP_ADDRESS", "USER_AGENT", "IDEMPOTENCY_KEY",
                    "CHANGES_JSON", "INTEGRITY_HASH", "PREVIOUS_HASH",
                    "KEY_ID", "EXECUTION_PLANE", "ORGANIZATION_ID", "SECURITY_CLASSIFICATION",
                    "IMPERSONATOR_TYPE", "IMPERSONATOR_ID", "IMPERSONATOR_NAME",
                    "IMPERSONATION_JUSTIFICATION", "IMPERSONATION_TICKET", "IMPERSONATION_SESSION_ID",
                    "METADATA_JSON"
                }
                : new[]
                {
                    "Id", "OccurredAt", "TenantId", "Source",
                    "ActorType", "ActorId", "ActorName",
                    "ActionCode", "ResourceType", "ResourceId", "AggregateType", "AggregateId",
                    "Outcome", "ErrorCode",
                    "CorrelationId", "CausationId", "RequestId", "IpAddress", "UserAgent", "IdempotencyKey",
                    "ChangesJson", "IntegrityHash", "PreviousHash",
                    "ExecutionPlane", "OrganizationId", "SecurityClassification",
                    "ImpersonatorType", "ImpersonatorId", "ImpersonatorName",
                    "ImpersonationJustification", "ImpersonationTicket", "ImpersonationSessionId",
                    "MetadataJson", "KeyId"
                };

            _rows = new List<object?[]>(cleanRecords.Count);
            for (int i = 0; i < cleanRecords.Count; i++)
            {
                var r = cleanRecords[i];
                var integrityHash = r.IntegrityHash!;
                var prevHash = r.PreviousHash;
                var changesJson = SerializeChangesJson(r.Changes!);
                var occurredAt = r.OccurredAt.ToUniversalTime();

                if (i == corruptIndex)
                {
                    switch (corruptField)
                    {
                        case "integrity_hash":
                            integrityHash = FlipLowestBitOfAsciiChar(integrityHash, 0);
                            break;
                        case "previous_hash":
                            prevHash = FlipLowestBitOfAsciiChar(prevHash!, 0);
                            break;
                        case "changes_json":
                            int idx = changesJson.IndexOf("202", StringComparison.Ordinal);
                            changesJson = FlipLowestBitOfAsciiChar(changesJson, idx);
                            break;
                        case "occurred_at":
                            occurredAt = occurredAt.AddMilliseconds(1);
                            break;
                    }
                }

                object idVal = (isOracle || isMySql) ? r.Id.ToString() : r.Id;
                object occurredVal = isMySql ? (object)occurredAt.UtcDateTime : occurredAt;
                object actorTypeVal = isPostgreSql ? (short)r.Actor.Type : (int)r.Actor.Type;
                object outcomeVal = isPostgreSql ? (short)r.Outcome : (int)r.Outcome;
                object planeVal = isPostgreSql ? (short)r.Context.ExecutionPlane : (int)r.Context.ExecutionPlane;
                object classVal = isPostgreSql ? (short)r.SecurityClassification : (int)r.SecurityClassification;

                if (isOracle)
                {
                    _rows.Add(new object?[]
                    {
                        idVal, occurredVal, r.Context.TenantId.Value, r.Context.Source,
                        actorTypeVal, r.Actor.Id, r.Actor.DisplayName,
                        r.Action.Code, r.Resource.Type, r.Resource.Id, r.Resource.AggregateType, r.Resource.AggregateId,
                        outcomeVal, r.ErrorCode,
                        r.Context.CorrelationId, r.Context.CausationId, r.Context.RequestId, r.Context.IpAddress, r.Context.UserAgent, r.Context.IdempotencyKey,
                        changesJson, integrityHash, prevHash,
                        r.KeyId, planeVal, r.Context.OrganizationId, classVal,
                        null, null, null, null, null, null, null
                    });
                }
                else
                {
                    _rows.Add(new object?[]
                    {
                        idVal, occurredVal, r.Context.TenantId.Value, r.Context.Source,
                        actorTypeVal, r.Actor.Id, r.Actor.DisplayName,
                        r.Action.Code, r.Resource.Type, r.Resource.Id, r.Resource.AggregateType, r.Resource.AggregateId,
                        outcomeVal, r.ErrorCode,
                        r.Context.CorrelationId, r.Context.CausationId, r.Context.RequestId, r.Context.IpAddress, r.Context.UserAgent, r.Context.IdempotencyKey,
                        changesJson, integrityHash, prevHash,
                        planeVal, r.Context.OrganizationId, classVal,
                        null, null, null, null, null, null, null, r.KeyId
                    });
                }
            }
        }

        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(GetOrdinal(name));
        public override int Depth => 0;
        public override int FieldCount => _columns.Length;
        public override bool HasRows => _rows.Count > 0;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override bool Read() => ++_index < _rows.Count;
        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());
        public override bool NextResult() => false;
        public override string GetName(int ordinal) => _columns[ordinal];
        public override int GetOrdinal(string name) => Array.FindIndex(_columns, c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
        public override object GetValue(int ordinal) => _rows[_index][ordinal] ?? DBNull.Value;
        public override bool IsDBNull(int ordinal) => _rows[_index][ordinal] is null;
        [UnconditionalSuppressMessage("Trimming", "IL2073:Return value of method does not satisfy DynamicallyAccessedMembers", Justification = "Test-only FakeDbDataReader.")]
        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
        public override Type GetFieldType(int ordinal) => _rows.Count > 0 && _rows[0][ordinal] is { } v ? v.GetType() : typeof(string);
        public override string GetDataTypeName(int ordinal) => GetFieldType(ordinal).Name;
        public override int GetValues(object[] values)
        {
            int count = Math.Min(values.Length, _columns.Length);
            for (int i = 0; i < count; i++) values[i] = GetValue(i);
            return count;
        }
        public override bool GetBoolean(int ordinal) => Convert.ToBoolean(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override byte GetByte(int ordinal) => Convert.ToByte(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
        public override char GetChar(int ordinal) => Convert.ToChar(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
        public override DateTime GetDateTime(int ordinal) => Convert.ToDateTime(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override double GetDouble(int ordinal) => Convert.ToDouble(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override float GetFloat(int ordinal) => Convert.ToSingle(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);
        public override short GetInt16(int ordinal) => Convert.ToInt16(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override int GetInt32(int ordinal) => Convert.ToInt32(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override long GetInt64(int ordinal) => Convert.ToInt64(GetValue(ordinal), CultureInfo.InvariantCulture);
        public override string GetString(int ordinal) => Convert.ToString(GetValue(ordinal), CultureInfo.InvariantCulture) ?? string.Empty;
        public override System.Collections.IEnumerator GetEnumerator() => new DbEnumerator(this);
    }
}
