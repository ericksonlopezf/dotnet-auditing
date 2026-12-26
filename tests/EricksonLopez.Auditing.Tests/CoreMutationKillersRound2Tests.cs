// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class CoreMutationKillersRound2Tests
{
    private static AuditRecord CreateRecord(
        string tenantId = "tenant-1",
        string actorId = "user-1",
        string? actorDisplayName = "User One",
        AuditAction? action = null,
        AuditOutcome outcome = AuditOutcome.Success,
        AuditSecurityClassification classification = AuditSecurityClassification.Standard,
        AuditImpersonation? impersonation = null,
        AuditExecutionPlane plane = AuditExecutionPlane.Unspecified,
        string? organizationId = null,
        string? correlationId = null,
        string? causationId = null,
        string? requestId = null,
        string? ipAddress = null,
        string? userAgent = null,
        string? errorCode = null,
        string? keyId = null,
        string? integrityHash = null,
        IReadOnlyList<AuditChange>? changes = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        DateTimeOffset? occurredAt = null,
        Guid? id = null)
    {
        return new AuditRecord
        {
            Id = id ?? AuditId.NewId(),
            OccurredAt = occurredAt ?? new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero),
            Actor = new AuditActor(AuditActorType.User, actorId, actorDisplayName),
            Action = action ?? AuditAction.Create,
            Resource = new AuditResource("Order", "order-1"),
            Outcome = outcome,
            ErrorCode = errorCode,
            Changes = changes,
            IntegrityHash = integrityHash,
            KeyId = keyId,
            Impersonation = impersonation,
            SecurityClassification = classification,
            Context = new AuditContext(
                TenantId: new TenantId(tenantId),
                Source: "UnitTest",
                CorrelationId: correlationId,
                CausationId: causationId,
                RequestId: requestId,
                IpAddress: ipAddress,
                UserAgent: userAgent,
                Metadata: metadata)
            {
                ExecutionPlane = plane,
                OrganizationId = organizationId
            }
        };
    }

    private sealed class CategoryMarker
    {
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class SpyKeyProvider : IAuditCryptoKeyProvider
    {
        private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
        public List<byte[]> IssuedBuffers { get; } = new();
        public List<string> RequestedSubjectIds { get; } = new();
        public byte[]? FixedKeyToReturn { get; set; }
        public Exception? ExceptionToThrow { get; set; }
        public bool ReturnNullKey { get; set; }

        public ValueTask<byte[]> GetEncryptionKeyAsync(string subjectId, CancellationToken cancellationToken = default)
        {
            RequestedSubjectIds.Add(subjectId);
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            if (ReturnNullKey)
            {
                return ValueTask.FromResult<byte[]>(null!);
            }

            byte[] copy;
            if (FixedKeyToReturn is not null)
            {
                copy = (byte[])FixedKeyToReturn.Clone();
            }
            else
            {
                if (!_keys.TryGetValue(subjectId, out var stored))
                {
                    stored = RandomNumberGenerator.GetBytes(32);
                    _keys[subjectId] = stored;
                }

                copy = (byte[])stored.Clone();
            }

            IssuedBuffers.Add(copy);
            return ValueTask.FromResult(copy);
        }

        public ValueTask ShredKeyAsync(string subjectId, CancellationToken cancellationToken = default)
        {
            _keys.Remove(subjectId);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CustomFieldEncryptor : IAuditFieldEncryptor
    {
        public List<(string Plaintext, string SubjectId)> Calls { get; } = new();

        public ValueTask<string> EncryptAsync(string plaintext, string subjectId, CancellationToken cancellationToken = default)
        {
            Calls.Add((plaintext, subjectId));
            return ValueTask.FromResult($"CUSTOM:{subjectId}:{plaintext}");
        }

        public ValueTask<string> DecryptAsync(string ciphertext, string subjectId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ciphertext);
    }

    private sealed class CountingSensitivityPipeline : IAuditSensitivityPipeline
    {
        public int CallCount { get; private set; }
        public Func<AuditRecord, CancellationToken, ValueTask<AuditRecord>>? Handler { get; set; }

        public ValueTask<AuditRecord> SanitizeAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (Handler is not null)
            {
                return Handler(record, cancellationToken);
            }

            return ValueTask.FromResult(record);
        }

        public ValueTask<IReadOnlyList<AuditChange>?> ApplyAsync(IReadOnlyList<AuditChange>? changes, string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(changes);
    }

    private sealed class PlainRecordingStore : IAuditStore
    {
        public List<AuditRecord> Appended { get; } = new();
        public List<IReadOnlyList<AuditRecord>> Batches { get; } = new();
        public int AppendBatchCallCount { get; private set; }
        public int QueryCallCount { get; private set; }
        public bool AcceptNullRecordsSilently { get; set; }
        public Func<AuditRecord, ValueTask>? OnAppend { get; set; }
        public Func<IReadOnlyList<AuditRecord>, ValueTask>? OnAppendBatch { get; set; }
        public Func<AuditQuery, ValueTask<AuditQueryResult>>? OnQuery { get; set; }

        public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (OnAppend is not null)
            {
                await OnAppend(record).ConfigureAwait(false);
                return;
            }

            if (record is null && AcceptNullRecordsSilently)
            {
                return;
            }

            Appended.Add(record!);
        }

        public async ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            AppendBatchCallCount++;
            if (OnAppendBatch is not null)
            {
                await OnAppendBatch(records).ConfigureAwait(false);
                return;
            }

            var copy = records.ToArray();
            Batches.Add(copy);
            Appended.AddRange(copy);
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            QueryCallCount++;
            if (OnQuery is not null)
            {
                return OnQuery(query);
            }

            var matches = Appended.Where(r => r.Context.TenantId == query.TenantId).ToArray();
            return ValueTask.FromResult(new AuditQueryResult(matches, null, false));
        }
    }

    private sealed class ChainHeadRecordingStore : ITransactionalAuditStore, IAuditChainHeadProvider, ITransactionalAuditChainHeadProvider, IAsyncDisposable, IDisposable
    {
        public List<AuditRecord> Appended { get; } = new();
        public Dictionary<string, string?> Heads { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string?> TxHeads { get; } = new(StringComparer.Ordinal);
        public int AppendBatchCallCount { get; private set; }
        public int QueryCallCount { get; private set; }
        public int SyncDisposeCount { get; private set; }
        public int AsyncDisposeCount { get; private set; }
        public Func<IReadOnlyList<AuditRecord>, CancellationToken, ValueTask>? OnAppendBatch { get; set; }
        public Func<AuditRecord, CancellationToken, ValueTask>? OnAppend { get; set; }
        public Func<AuditQuery, CancellationToken, ValueTask<AuditQueryResult>>? OnQuery { get; set; }

        public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (OnAppend is not null)
            {
                await OnAppend(record, cancellationToken).ConfigureAwait(false);
                return;
            }

            Appended.Add(record);
            Heads[record.Context.TenantId.Value] = record.IntegrityHash;
        }

        public async ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            AppendBatchCallCount++;
            if (OnAppendBatch is not null)
            {
                await OnAppendBatch(records, cancellationToken).ConfigureAwait(false);
                return;
            }

            foreach (var r in records)
            {
                Appended.Add(r);
                Heads[r.Context.TenantId.Value] = r.IntegrityHash;
            }
        }

        public ValueTask AppendAsync(AuditRecord record, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => AppendAsync(record, cancellationToken);

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => AppendBatchAsync(records, cancellationToken);

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            QueryCallCount++;
            if (OnQuery is not null)
            {
                return OnQuery(query, cancellationToken);
            }

            var matches = Appended.Where(r => r.Context.TenantId == query.TenantId).ToArray();
            return ValueTask.FromResult(new AuditQueryResult(matches, null, false));
        }

        public ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Heads.GetValueOrDefault(tenantId.Value));

        public ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(TxHeads.TryGetValue(tenantId.Value, out var txHead) ? txHead : Heads.GetValueOrDefault(tenantId.Value));

        public void Dispose() => SyncDisposeCount++;

        public ValueTask DisposeAsync()
        {
            AsyncDisposeCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SyncOnlyStore : IAuditStore, IDisposable
    {
        public int SyncDisposeCount { get; private set; }
        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
        public void Dispose() => SyncDisposeCount++;
    }

    private sealed class StubDbConnection : IDbConnection
    {
        [AllowNull]
        public string ConnectionString { get; set; } = string.Empty;
        public int ConnectionTimeout => 30;
        public string Database => "stub";
        public ConnectionState State => ConnectionState.Open;
        public IDbTransaction BeginTransaction() => throw new NotSupportedException();
        public IDbTransaction BeginTransaction(IsolationLevel il) => throw new NotSupportedException();
        public void ChangeDatabase(string databaseName) { }
        public void Close() { }
        public IDbCommand CreateCommand() => throw new NotSupportedException();
        public void Dispose() { }
        public void Open() { }
    }

    private sealed class RotatingIntegrityKeyProvider : IAuditIntegrityProvider
    {
        private readonly byte[] _keyV1 = SHA256.HashData(Encoding.UTF8.GetBytes("v1"));
        private readonly byte[] _keyV2 = SHA256.HashData(Encoding.UTF8.GetBytes("v2"));
        public string? CurrentKeyId { get; set; }

        public string? GetCurrentKeyId(TenantId tenantId) => CurrentKeyId;

        public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId)
            => string.Equals(CurrentKeyId, "key-v2", StringComparison.Ordinal) ? _keyV2 : _keyV1;

        public ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId)
            => string.Equals(keyId, "key-v2", StringComparison.Ordinal) ? _keyV2 : _keyV1;
    }

    private sealed class StubContextProvider : IAuditContextProvider
    {
        public AuditContext? Context { get; set; }
        public AuditContext GetCurrentContext() => Context!;
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;
        public FakeTimeProvider(DateTimeOffset now) => _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class SpyAlertSink : IAuditSecurityAlertSink
    {
        public Func<AuditSecurityAlert, CancellationToken, ValueTask>? OnEmit { get; set; }
        public List<AuditSecurityAlert> Alerts { get; } = new();

        public ValueTask EmitAlertAsync(AuditSecurityAlert alert, CancellationToken cancellationToken = default)
        {
            if (OnEmit is not null)
            {
                return OnEmit(alert, cancellationToken);
            }

            Alerts.Add(alert);
            return ValueTask.CompletedTask;
        }
    }

    // 1. AesGcmAuditFieldEncryptor

    /// <summary>Kills argument guards, null-tenant formatting, already-encrypted bypass, nonce randomness, key zeroing, and AAD/shredded error paths.</summary>
    [Fact]
    public async Task AesGcmAuditFieldEncryptor_KillsGuardsZeroingAndErrorPaths()
    {
        var keyProvider = new SpyKeyProvider();
        var encryptor = new AesGcmAuditFieldEncryptor(keyProvider);
        var recordId = Guid.NewGuid();

        Action badScoped = () => AesGcmAuditFieldEncryptor.FormatScopedSubjectId("t1", "   ");
        badScoped.Should().Throw<ArgumentException>();
        AesGcmAuditFieldEncryptor.FormatScopedSubjectId(null!, "sub-1").Should().Be("t:0:|s:5:sub-1");

        Func<Task> encNullPlain1 = async () => await encryptor.EncryptAsync(null!, "sub-1");
        Func<Task> encBadSub1 = async () => await encryptor.EncryptAsync("p", " ");
        Func<Task> encNullPlain2 = async () => await encryptor.EncryptAsync(null!, "t1", "sub-1", recordId, "Email");
        Func<Task> encBadSub2 = async () => await encryptor.EncryptAsync("p", "t1", "   ", recordId, "Email");
        Func<Task> encBadField2 = async () => await encryptor.EncryptAsync("p", "t1", "sub-1", recordId, "   ");
        Func<Task> decNullCipher1 = async () => await encryptor.DecryptAsync(null!, "sub-1");
        Func<Task> decBadSub1 = async () => await encryptor.DecryptAsync("c", " ");
        Func<Task> decNullCipher2 = async () => await encryptor.DecryptAsync(null!, "t1", "sub-1", recordId, "Email");
        Func<Task> decBadSub2 = async () => await encryptor.DecryptAsync("c", "t1", "   ", recordId, "Email");
        Func<Task> decBadField2 = async () => await encryptor.DecryptAsync("c", "t1", "sub-1", recordId, " ");

        await encNullPlain1.Should().ThrowAsync<ArgumentNullException>();
        await encBadSub1.Should().ThrowAsync<ArgumentException>();
        await encNullPlain2.Should().ThrowAsync<ArgumentNullException>();
        await encBadSub2.Should().ThrowAsync<ArgumentException>();
        await encBadField2.Should().ThrowAsync<ArgumentException>();
        await decNullCipher1.Should().ThrowAsync<ArgumentNullException>();
        await decBadSub1.Should().ThrowAsync<ArgumentException>();
        await decNullCipher2.Should().ThrowAsync<ArgumentNullException>();
        await decBadSub2.Should().ThrowAsync<ArgumentException>();
        await decBadField2.Should().ThrowAsync<ArgumentException>();

        // Already-encrypted value is returned verbatim without touching keyProvider
        var preEncrypted = AesGcmAuditFieldEncryptor.EnvelopePrefix + "already";
        (await encryptor.EncryptAsync(preEncrypted, "sub-1")).Should().Be(preEncrypted);
        keyProvider.RequestedSubjectIds.Should().BeEmpty();

        // Plaintext decrypt bypass
        (await encryptor.DecryptAsync("not-encrypted", "sub-1")).Should().Be("not-encrypted");
        keyProvider.RequestedSubjectIds.Should().BeEmpty();

        // Random nonce produces distinct ciphertexts and key buffer is zeroed
        var c1 = await encryptor.EncryptAsync("hello", "t1", "sub-1", recordId, "Email");
        var c2 = await encryptor.EncryptAsync("hello", "t1", "sub-1", recordId, "Email");
        c1.Should().NotBe(c2);
        keyProvider.IssuedBuffers.Should().HaveCount(2);
        foreach (var buf in keyProvider.IssuedBuffers)
        {
            buf.Should().OnlyContain(b => b == 0);
        }

        // Decrypt also zeroes key buffer
        var dec = await encryptor.DecryptAsync(c1, "t1", "sub-1", recordId, "Email");
        dec.Should().Be("hello");
        keyProvider.IssuedBuffers.Last().Should().OnlyContain(b => b == 0);

        // Null tenant AAD vs "Stryker was here!" vs "t1" using shared constant key
        var staticKeyProvider = new SpyKeyProvider { FixedKeyToReturn = RandomNumberGenerator.GetBytes(32) };
        var staticEnc = new AesGcmAuditFieldEncryptor(staticKeyProvider);
        var nullTenantCipher = await staticEnc.EncryptAsync("pii", null!, "sub-1", recordId, "Email");
        (await staticEnc.DecryptAsync(nullTenantCipher, null!, "sub-1", recordId, "Email")).Should().Be("pii");

        Func<Task> wrongTenantStryker = async () => await staticEnc.DecryptAsync(nullTenantCipher, "Stryker was here!", "sub-1", recordId, "Email");
        Func<Task> wrongTenantOther = async () => await staticEnc.DecryptAsync(nullTenantCipher, "t1", "sub-1", recordId, "Email");
        await wrongTenantStryker.Should().ThrowAsync<CryptographicException>();
        await wrongTenantOther.Should().ThrowAsync<CryptographicException>();

        // Shredded / missing / null / empty / invalid-length keys on Decrypt
        keyProvider.ExceptionToThrow = new AuditKeyShreddedException("sub-1");
        (await encryptor.DecryptAsync(c1, "sub-1")).Should().Be(AesGcmAuditFieldEncryptor.ShreddedPlaceholder);

        keyProvider.ExceptionToThrow = new KeyNotFoundException("missing");
        (await encryptor.DecryptAsync(c1, "sub-1")).Should().Be(AesGcmAuditFieldEncryptor.ShreddedPlaceholder);

        keyProvider.ExceptionToThrow = null;
        keyProvider.ReturnNullKey = true;
        (await encryptor.DecryptAsync(c1, "sub-1")).Should().Be(AesGcmAuditFieldEncryptor.ShreddedPlaceholder);

        keyProvider.ReturnNullKey = false;
        keyProvider.FixedKeyToReturn = Array.Empty<byte>();
        (await encryptor.DecryptAsync(c1, "sub-1")).Should().Be(AesGcmAuditFieldEncryptor.ShreddedPlaceholder);

        keyProvider.FixedKeyToReturn = new byte[16];
        Func<Task> badLenDec = async () => await encryptor.DecryptAsync(c1, "sub-1");
        var badEx = await badLenDec.Should().ThrowAsync<CryptographicException>();
        badEx.Which.Message.Should().Contain("sub-1").And.Contain("32");
    }

    // 2. AuditBuilderHelper & AuditingServiceCollectionExtensions

    [Fact]
    public async Task AuditBuilderHelper_KillsDecoratorTrackingAndManualPreservationMutants()
    {
        // Toggle buffering on, off, on, alerts on, off -> verifies DecoratedStoreRegistration & BaseDescriptor restoration
        var services = new ServiceCollection();
        var builder = services.AddAuditing(cfg => cfg.DefaultFailureBehavior = AuditFailureBehavior.FailClosed);
        services.AddSingleton<IAuditStore, PlainRecordingStore>();

        builder.EnableBuffering();
        using (var sp1 = services.BuildServiceProvider())
        {
            sp1.GetRequiredService<IAuditStore>().Should().BeOfType<BufferedAuditStoreDecorator>();
        }

        // Remove BufferedAuditStoreOptions and reapply -> restores PlainRecordingStore
        for (int i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(BufferedAuditStoreOptions))
            {
                services.RemoveAt(i);
            }
        }
        builder.ApplyDecorators();
        int countAfterDisable = services.Count;

        using (var sp2 = services.BuildServiceProvider())
        {
            sp2.GetRequiredService<IAuditStore>().Should().BeOfType<PlainRecordingStore>();
        }

        // Re-enable buffering -> registration.CurrentDescriptor was updated, so only +1 descriptor (options), not +2
        builder.EnableBuffering();
        services.Count.Should().Be(countAfterDisable + 1);

        // Add alerts then disable both -> restores PlainRecordingStore again
        builder.EnableSecurityAlerts();
        for (int i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType == typeof(BufferedAuditStoreOptions))
            {
                services.RemoveAt(i);
            }
        }
        var cfgDescriptor = services.Last(d => d.ServiceType == typeof(AuditConfiguration));
        ((AuditConfiguration)cfgDescriptor.ImplementationInstance!).EnableSecurityAlerts = false;
        builder.ApplyDecorators();

        using (var sp3 = services.BuildServiceProvider())
        {
            sp3.GetRequiredService<IAuditStore>().Should().BeOfType<PlainRecordingStore>();
        }

        // Buffering + Integrity sanitizes ONLY once (Integrity receives null sensitivity pipeline)
        var spyServices = new ServiceCollection();
        var spyPipeline = new CountingSensitivityPipeline();
        spyServices.AddAuditing(c =>
        {
            c.EnableIntegrityChain = true;
            c.DefaultFailureBehavior = AuditFailureBehavior.FailClosed;
        })
        .UseStore<PlainRecordingStore>()
        .EnableBuffering(o => o.FlushInterval = TimeSpan.FromMilliseconds(20));
        spyServices.AddSingleton<IAuditSensitivityPipeline>(spyPipeline);
        spyServices.AddSingleton<IAuditIntegrityProvider>(new RotatingIntegrityKeyProvider());

        await using (var spySp = spyServices.BuildServiceProvider())
        {
            var store = spySp.GetRequiredService<IAuditStore>();
            await store.AppendAsync(CreateRecord());
            await ((IAsyncDisposable)store).DisposeAsync();
        }
        spyPipeline.CallCount.Should().Be(1);

        // Unsupported ServiceDescriptor registration throws InvalidOperationException in ResolveBaseStore
        var badServices = new ServiceCollection();
        badServices.AddSingleton(typeof(IAuditStore), "not-an-audit-store");
        var badBuilder = badServices.AddAuditing(c => c.EnableSecurityAlerts = true);
        badBuilder.ApplyDecorators();
        using (var badSp = badServices.BuildServiceProvider())
        {
            Action resolveBad = () => badSp.GetRequiredService<IAuditStore>();
            resolveBad.Should().Throw<InvalidOperationException>()
                .WithMessage("Unsupported IAuditStore ServiceDescriptor registration.");
        }
    }

    /// <summary>Kills IsAlreadySatisfiedManualDecorator instance/type branches and index-0 registration scan.</summary>
    [Fact]
    public void AuditBuilderHelper_KillsManualDecoratorAndIndexZeroScanMutants()
    {
        var inner = new PlainRecordingStore();
        var integritySvc = new HmacAuditIntegrityService(new RotatingIntegrityKeyProvider(), new HmacSha256AuditHashAlgorithm());

        // Instance manual decorators
        var alertOnly = new SecurityAlertAuditStoreDecorator(inner);
        AssertInstanceManual(alertOnly, alerts: true, integrity: false, buffering: false, resilience: false, expectPreserved: true);
        AssertInstanceManual(alertOnly, alerts: true, integrity: true, buffering: false, resilience: false, expectPreserved: false);
        AssertInstanceManual(alertOnly, alerts: true, integrity: false, buffering: true, resilience: false, expectPreserved: false);

        var integrityOnly = new IntegrityAuditStoreDecorator(inner, integritySvc);
        AssertInstanceManual(integrityOnly, alerts: false, integrity: true, buffering: true, resilience: false, expectPreserved: false);

        using var bufferedOnly = new BufferedAuditStoreDecorator(inner);
        AssertInstanceManual(bufferedOnly, alerts: false, integrity: false, buffering: true, resilience: true, expectPreserved: false);

        // ImplementationType manual decorators
        AssertTypeManual(typeof(IntegrityAuditStoreDecorator), alerts: false, integrity: true, buffering: false, resilience: false, expectPreserved: true);
        AssertTypeManual(typeof(IntegrityAuditStoreDecorator), alerts: true, integrity: true, buffering: false, resilience: false, expectPreserved: false);
        AssertTypeManual(typeof(IntegrityAuditStoreDecorator), alerts: false, integrity: true, buffering: true, resilience: false, expectPreserved: false);
        AssertTypeManual(typeof(IntegrityAuditStoreDecorator), alerts: false, integrity: true, buffering: false, resilience: true, expectPreserved: false);

        AssertTypeManual(typeof(BufferedAuditStoreDecorator), alerts: false, integrity: false, buffering: true, resilience: false, expectPreserved: true);
        AssertTypeManual(typeof(BufferedAuditStoreDecorator), alerts: true, integrity: false, buffering: true, resilience: false, expectPreserved: false);
        AssertTypeManual(typeof(BufferedAuditStoreDecorator), alerts: false, integrity: true, buffering: true, resilience: false, expectPreserved: false);
        AssertTypeManual(typeof(BufferedAuditStoreDecorator), alerts: false, integrity: false, buffering: true, resilience: true, expectPreserved: false);

        AssertTypeManual(typeof(SecurityAlertAuditStoreDecorator), alerts: true, integrity: false, buffering: false, resilience: false, expectPreserved: true);
        AssertTypeManual(typeof(SecurityAlertAuditStoreDecorator), alerts: true, integrity: true, buffering: false, resilience: false, expectPreserved: false);
        AssertTypeManual(typeof(SecurityAlertAuditStoreDecorator), alerts: true, integrity: false, buffering: true, resilience: false, expectPreserved: false);
        AssertTypeManual(typeof(SecurityAlertAuditStoreDecorator), alerts: true, integrity: false, buffering: false, resilience: true, expectPreserved: false);
        AssertTypeManual(typeof(SecurityAlertAuditStoreDecorator), alerts: false, integrity: true, buffering: false, resilience: false, expectPreserved: false);

        AssertTypeManual(typeof(ResilientAuditStoreDecorator), alerts: false, integrity: false, buffering: false, resilience: true, expectPreserved: true);
        AssertTypeManual(typeof(ResilientAuditStoreDecorator), alerts: true, integrity: false, buffering: false, resilience: true, expectPreserved: false);
        AssertTypeManual(typeof(ResilientAuditStoreDecorator), alerts: false, integrity: true, buffering: false, resilience: true, expectPreserved: false);
        AssertTypeManual(typeof(ResilientAuditStoreDecorator), alerts: false, integrity: false, buffering: true, resilience: true, expectPreserved: false);
        AssertTypeManual(typeof(ResilientAuditStoreDecorator), alerts: false, integrity: true, buffering: false, resilience: false, expectPreserved: false);

        // DecoratedStoreRegistration located at index 0
        var idxServices = new ServiceCollection();
        var cfg = new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailClosed, EnableSecurityAlerts = true };
        idxServices.AddSingleton(cfg);
        idxServices.AddSingleton<IAuditStore, PlainRecordingStore>();
        var idxBuilder = new TestAuditBuilder(idxServices);
        idxBuilder.ApplyDecorators();

        // Move DecoratedStoreRegistration to index 0 (idxServices has Config[0], IAuditStore[1], PlainRecordingStore[2], DecoratedStoreRegistration[3])
        var regDesc = idxServices.Last(d => d.ImplementationInstance?.GetType().Name == "DecoratedStoreRegistration");
        idxServices.Remove(regDesc);
        idxServices.Insert(0, regDesc);

        cfg.EnableSecurityAlerts = false;
        idxBuilder.ApplyDecorators();
        using var idxSp = idxServices.BuildServiceProvider();
        idxSp.GetRequiredService<IAuditStore>().Should().BeOfType<PlainRecordingStore>();
    }

    private sealed class TestAuditBuilder : IAuditBuilder
    {
        public TestAuditBuilder(IServiceCollection services) => Services = services;
        public IServiceCollection Services { get; }
        public IAuditBuilder UseActorProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
            where TProvider : class, IAuditActorProvider => this;
        public IAuditBuilder EnableIntegrityChain() => this;
        public IAuditBuilder UseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
            where TStore : class, IAuditStore => this;
    }

    private static void AssertInstanceManual(
        IAuditStore instance,
        bool alerts,
        bool integrity,
        bool buffering,
        bool resilience,
        bool expectPreserved)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new AuditConfiguration
        {
            EnableSecurityAlerts = alerts,
            EnableIntegrityChain = integrity,
            DefaultFailureBehavior = resilience ? AuditFailureBehavior.FailOpen : AuditFailureBehavior.FailClosed
        });
        if (buffering)
        {
            services.AddSingleton(new BufferedAuditStoreOptions());
        }
        services.AddSingleton<IAuditStore>(instance);
        var builder = new TestAuditBuilder(services);
        builder.ApplyDecorators();

        var desc = services.Last(d => d.ServiceType == typeof(IAuditStore));
        if (expectPreserved)
        {
            desc.ImplementationInstance.Should().BeSameAs(instance);
        }
        else
        {
            desc.ImplementationFactory.Should().NotBeNull();
        }
    }

    private static void AssertTypeManual(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type implType,
        bool alerts,
        bool integrity,
        bool buffering,
        bool resilience,
        bool expectPreserved)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new AuditConfiguration
        {
            EnableSecurityAlerts = alerts,
            EnableIntegrityChain = integrity,
            DefaultFailureBehavior = resilience ? AuditFailureBehavior.FailOpen : AuditFailureBehavior.FailClosed
        });
        if (buffering)
        {
            services.AddSingleton(new BufferedAuditStoreOptions());
        }
        services.AddSingleton(typeof(IAuditStore), implType);
        var builder = new TestAuditBuilder(services);
        builder.ApplyDecorators();

        var desc = services.Last(d => d.ServiceType == typeof(IAuditStore));
        if (expectPreserved)
        {
            desc.ImplementationType.Should().Be(implType);
            desc.ImplementationFactory.Should().BeNull();
        }
        else
        {
            desc.ImplementationFactory.Should().NotBeNull();
        }
    }

    /// <summary>Kills AuditConfiguration default and AuditingServiceCollectionExtensions TimeProvider/index-0/break mutants.</summary>
    [Fact]
    public void ServiceCollectionExtensions_KillsDefaultRegistrationsAndEnableSecurityAlertsMutants()
    {
        new AuditConfiguration().FailClosedOnImpersonation.Should().BeTrue();

        var services = new ServiceCollection();
        var builder = services.AddAuditing(c => c.DefaultFailureBehavior = AuditFailureBehavior.FailClosed);
        services.AddSingleton<IAuditStore>(new PlainRecordingStore());
        builder.EnableSecurityAlerts();

        using var sp = services.BuildServiceProvider();
        sp.GetService<TimeProvider>().Should().BeSameAs(TimeProvider.System);
        var auditTime = sp.GetService<IAuditTimeProvider>();
        auditTime.Should().NotBeNull();
        auditTime!.GetUtcNow().Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        sp.GetRequiredService<AuditConfiguration>().EnableSecurityAlerts.Should().BeTrue();
        sp.GetRequiredService<IAuditStore>().Should().BeOfType<SecurityAlertAuditStoreDecorator>();

        // Two AuditConfiguration instances: EnableSecurityAlerts only updates the last one (break;)
        var multiServices = new ServiceCollection();
        var cfg1 = new AuditConfiguration();
        var cfg2 = new AuditConfiguration();
        multiServices.AddSingleton(cfg1);
        multiServices.AddSingleton(cfg2);
        new TestAuditBuilder(multiServices).EnableSecurityAlerts();
        cfg2.EnableSecurityAlerts.Should().BeTrue();
        cfg1.EnableSecurityAlerts.Should().BeFalse();
    }

    // 3. AuditLogger

    /// <summary>Kills all precedence, metadata merging, Source resolution, and ValidateTarget mutants in AuditLogger.</summary>
    [Fact]
    public async Task AuditLogger_KillsPrecedenceMetadataAndValidationMutants()
    {
        var store = new PlainRecordingStore();
        var actor = new AuditActor(AuditActorType.User, "actor-1", "Actor");
        var ctxProvider = new StubContextProvider();
        var logger = new AuditLogger<CategoryMarker>(store, new StaticActorProvider(actor), ctxProvider);
        var noProviderLogger = new AuditLogger<CategoryMarker>(store, new StaticActorProvider(actor));

        // 1. Scope SecurityClassification without impersonation, and overriding impersonation default
        using (AuditScope.Begin().WithSecurityClassification(AuditSecurityClassification.SecuritySensitive))
        {
            await noProviderLogger.LogAsync(AuditAction.Read, new AuditResource("Doc", "1"), AuditOutcome.Success);
        }
        store.Appended.Last().SecurityClassification.Should().Be(AuditSecurityClassification.SecuritySensitive);

        var imp = AuditImpersonation.ForSupportSession("op-9", "T-9", "Investigate");
        using (AuditScope.Begin().WithImpersonation(imp).WithSecurityClassification(AuditSecurityClassification.SecuritySensitive))
        {
            await noProviderLogger.LogAsync(AuditAction.Read, new AuditResource("Doc", "1"), AuditOutcome.Success);
        }
        store.Appended.Last().SecurityClassification.Should().Be(AuditSecurityClassification.SecuritySensitive);

        // No scope classification, no impersonation -> Standard
        await noProviderLogger.LogAsync(AuditAction.Read, new AuditResource("Doc", "1"), AuditOutcome.Success);
        store.Appended.Last().SecurityClassification.Should().Be(AuditSecurityClassification.Standard);
        store.Appended.Last().Context.Source.Should().Be("Unknown");

        // _contextProvider != null returning null + scope == null -> Source == CategoryMarker
        ctxProvider.Context = null;
        await logger.LogAsync(AuditAction.Read, new AuditResource("Doc", "1"), AuditOutcome.Success);
        store.Appended.Last().Context.Source.Should().Be(nameof(CategoryMarker));

        // _contextProvider == null + scope != null -> Source == CategoryMarker, empty metadata -> null
        using (AuditScope.Begin())
        {
            await noProviderLogger.LogAsync(AuditAction.Read, new AuditResource("Doc", "1"), AuditOutcome.Success);
        }
        store.Appended.Last().Context.Source.Should().Be(nameof(CategoryMarker));
        store.Appended.Last().Context.Metadata.Should().BeNull();

        // Scope metadata Source override + whitespace ignored
        using (AuditScope.Begin().WithMetadata("Source", "BillingService"))
        {
            await noProviderLogger.LogAsync(AuditAction.Read, new AuditResource("Doc", "1"), AuditOutcome.Success);
        }
        store.Appended.Last().Context.Source.Should().Be("BillingService");

        using (AuditScope.Begin().WithMetadata("Source", "   "))
        {
            await noProviderLogger.LogAsync(AuditAction.Read, new AuditResource("Doc", "1"), AuditOutcome.Success);
        }
        store.Appended.Last().Context.Source.Should().Be(nameof(CategoryMarker));

        // Self-impersonation ValidateTarget throws
        var selfImp = AuditImpersonation.ForSupportSession("actor-1", "T-1", "Self");
        using (AuditScope.Begin().WithImpersonation(selfImp))
        {
            Func<Task> act = async () => await noProviderLogger.LogAsync(AuditAction.Read, new AuditResource("Doc", "1"), AuditOutcome.Success);
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        // baseContext != null precedence checks
        ctxProvider.Context = new AuditContext(
            TenantId: new TenantId("ctx-t"),
            Source: "CtxSource",
            CorrelationId: null,
            CausationId: null,
            Metadata: ImmutableDictionary<string, string>.Empty)
        {
            ExecutionPlane = AuditExecutionPlane.Tenant,
            OrganizationId = "org-ctx"
        };

        // Scope fills CorrelationId, CausationId, overrides Plane; OrganizationId falls back to ctx
        using (AuditScope.Begin().WithCorrelationId("sc-corr").WithCausationId("sc-caus").WithExecutionPlane(AuditExecutionPlane.Control))
        {
            await logger.LogAsync(AuditAction.Read, new AuditResource("Doc", "1"), AuditOutcome.Success);
        }
        var ctxRec1 = store.Appended.Last().Context;
        ctxRec1.CorrelationId.Should().Be("sc-corr");
        ctxRec1.CausationId.Should().Be("sc-caus");
        ctxRec1.ExecutionPlane.Should().Be(AuditExecutionPlane.Control);
        ctxRec1.OrganizationId.Should().Be("org-ctx");
        ctxRec1.Metadata.Should().BeNull();

        // baseContext wins over scope for CorrelationId & CausationId; baseContext ExecutionPlane preserved when scope unset
        ctxProvider.Context = ctxProvider.Context with
        {
            CorrelationId = "ctx-corr",
            CausationId = "ctx-caus",
            Metadata = null
        };
        using (AuditScope.Begin().WithCorrelationId("sc-corr").WithCausationId("sc-caus").WithMetadata("a", "1"))
        {
            await logger.LogAsync(AuditAction.Read, new AuditResource("Doc", "1"), AuditOutcome.Success);
        }
        var ctxRec2 = store.Appended.Last().Context;
        ctxRec2.CorrelationId.Should().Be("ctx-corr");
        ctxRec2.CausationId.Should().Be("ctx-caus");
        ctxRec2.ExecutionPlane.Should().Be(AuditExecutionPlane.Tenant);
        ctxRec2.Metadata.Should().ContainKey("a").WhoseValue.Should().Be("1");

        // No scope, baseContext CausationId preserved
        await logger.LogAsync(AuditAction.Read, new AuditResource("Doc", "1"), AuditOutcome.Success);
        store.Appended.Last().Context.CausationId.Should().Be("ctx-caus");
    }

    private sealed class StaticActorProvider : IAuditActorProvider
    {
        private readonly AuditActor _actor;
        public StaticActorProvider(AuditActor actor) => _actor = actor;
        public AuditActor GetCurrentActor() => _actor;
    }

    // 4. AuditRecordBuilder

    /// <summary>Kills all precedence, metadata merging, and validation mutants in AuditRecordBuilder.</summary>
    [Fact]
    public void AuditRecordBuilder_KillsPrecedenceAndMetadataMutants()
    {
        AuditRecordBuilder.BuildDefault().Actor.DisplayName.Should().Be("Alice");

        Action emptyMeta = () => AuditRecordBuilder.Create().WithMetadata("", "v");
        emptyMeta.Should().Throw<ArgumentException>();

        var genesisWithPlane = AuditRecordBuilder.Create()
            .WithExecutionPlane(AuditExecutionPlane.Bootstrap)
            .AsGenesisActivity(AuditExecutionPlane.Control)
            .Build();
        genesisWithPlane.Context.ExecutionPlane.Should().Be(AuditExecutionPlane.Bootstrap);

        Action selfImp = () => AuditRecordBuilder.Create()
            .WithActor(AuditActorType.SystemProcess, "sys")
            .WithSupportImpersonation("op1", "T-1", "just")
            .Build();
        selfImp.Should().Throw<InvalidOperationException>();

        var scopeActor = new AuditActor(AuditActorType.User, "scope-user", "Scope User");
        var scopeImp = AuditImpersonation.ForSupportSession("op-1", "T-1", "Scope support");
        var builderImp = AuditImpersonation.ForSupportSession("op-2", "T-2", "Builder support");

        using (var scope = AuditScope.Begin()
            .WithTenant("scope-t")
            .WithActor(scopeActor)
            .WithCorrelationId("sc-corr")
            .WithCausationId("sc-caus")
            .WithImpersonation(scopeImp)
            .WithSecurityClassification(AuditSecurityClassification.SecuritySensitive))
        {
            // Inherit everything from scope
            var inherited = AuditRecordBuilder.Create().Build();
            inherited.Context.TenantId.Value.Should().Be("scope-t");
            inherited.Actor.Should().Be(scopeActor);
            inherited.Context.CorrelationId.Should().Be("sc-corr");
            inherited.Context.CausationId.Should().Be("sc-caus");
            inherited.Impersonation.Should().Be(scopeImp);
            inherited.SecurityClassification.Should().Be(AuditSecurityClassification.SecuritySensitive);
            inherited.Context.Metadata.Should().BeNull();

            // Builder explicitly overrides scope (including explicit "default" tenant)
            var overridden = AuditRecordBuilder.Create()
                .WithTenant("default")
                .WithCorrelationId("b-corr")
                .WithCausationId("b-caus")
                .WithImpersonation(builderImp)
                .Build();
            overridden.Context.TenantId.Value.Should().Be("default");
            overridden.Context.CorrelationId.Should().Be("b-corr");
            overridden.Context.CausationId.Should().Be("b-caus");
            overridden.Impersonation.Should().Be(builderImp);

            // Empty scope + empty builder metadata -> null
            var bothEmpty = AuditRecordBuilder.Create()
                .WithMetadata(new Dictionary<string, string>())
                .Build();
            bothEmpty.Context.Metadata.Should().BeNull();

            // Populated scope + null builder metadata -> ReferenceEquals scope.EffectiveMetadata
            scope.WithMetadata("a", "1");
            var scopeOnly = AuditRecordBuilder.Create().Build();
            ReferenceEquals(scopeOnly.Context.Metadata, scope.EffectiveMetadata).Should().BeTrue();

            // Populated scope + empty builder metadata -> ReferenceEquals scope.EffectiveMetadata
            var scopePlusEmpty = AuditRecordBuilder.Create()
                .WithMetadata(new Dictionary<string, string>())
                .Build();
            ReferenceEquals(scopePlusEmpty.Context.Metadata, scope.EffectiveMetadata).Should().BeTrue();

            // Populated scope + populated builder metadata -> merged
            var merged = AuditRecordBuilder.Create().WithMetadata("b", "2").Build();
            merged.Context.Metadata.Should().ContainKey("a").And.ContainKey("b");
        }

        // No scope + empty builder metadata -> null
        var emptyOnly = AuditRecordBuilder.Create()
            .WithMetadata(new Dictionary<string, string>())
            .Build();
        emptyOnly.Context.Metadata.Should().BeNull();
    }

    // 5. AuditScope

    /// <summary>Kills AuditScope effective fallback, guard, and GC-observable disposal mutants.</summary>
    [Fact]
    public async Task AuditScope_KillsGuardsInheritanceAndDisposeMutants()
    {
        using (var root = AuditScope.Begin().WithMetadata("k", "v").WithTenant(new TenantId("t-struct")).WithSecurityClassification(AuditSecurityClassification.SecuritySensitive))
        {
            root.TenantId.Should().Be(new TenantId("t-struct"));
            ReferenceEquals(root.EffectiveMetadata, root.Metadata).Should().BeTrue();
            root.EffectiveSecurityClassification.Should().Be(AuditSecurityClassification.SecuritySensitive);

            var a1 = new AuditActor(AuditActorType.User, "u1");
            var a2 = new AuditActor(AuditActorType.User, "u2");
            root.WithActor(a1).WithOrganizationId("org-parent");

            using var child = AuditScope.Begin(new Dictionary<string, string> { ["OrganizationId"] = "   " })
                .WithActor(a2)
                .WithSecurityClassification(AuditSecurityClassification.BreakGlass);

            child.EffectiveActor.Should().Be(a2);
            child.EffectiveOrganizationId.Should().Be("org-parent");
            child.EffectiveSecurityClassification.Should().Be(AuditSecurityClassification.BreakGlass);

            using var inheritOnly = AuditScope.Begin();
            inheritOnly.EffectiveSecurityClassification.Should().Be(AuditSecurityClassification.BreakGlass);

            Action badCorr = () => root.WithCorrelationId(" ");
            Action badCaus = () => root.WithCausationId(" ");
            Action badActor = () => root.WithActor(null!);
            Action badOrg = () => root.WithOrganizationId(" ");
            Action badImp = () => root.WithImpersonation(null!);

            badCorr.Should().Throw<ArgumentException>();
            badCaus.Should().Throw<ArgumentException>();
            badActor.Should().Throw<ArgumentNullException>();
            badOrg.Should().Throw<ArgumentException>();
            badImp.Should().Throw<ArgumentNullException>();
        }

        // Cross-thread dispose when current thread has _current.Value == null
        AuditScope? crossThreadScope = null;
        await Task.Run(() => { crossThreadScope = AuditScope.Begin(); });
        crossThreadScope!.Dispose();
        AuditScope.Current.Should().BeNull();

        // Verify Dispose clears AsyncLocal reference (kills Interlocked.Exchange == 0 & do/while multi-dispose chain)
        var (wrOuter, wrInner) = CreateAndDisposeNestedOutOfOrder();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        wrOuter.IsAlive.Should().BeFalse();
        wrInner.IsAlive.Should().BeFalse();
        AuditScope.Current.Should().BeNull();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Outer, WeakReference Inner) CreateAndDisposeNestedOutOfOrder()
    {
        var outer = AuditScope.Begin();
        var inner = AuditScope.Begin();
        var wrOuter = new WeakReference(outer);
        var wrInner = new WeakReference(inner);
        outer.Dispose();
        inner.Dispose();
        return (wrOuter, wrInner);
    }

    // 6. AuditSensitivityPipeline

    /// <summary>Kills constructor precedence, context/impersonation/metadata sanitization, encryption, truncation, and HMAC mutants.</summary>
    [Fact]
    public async Task AuditSensitivityPipeline_KillsRemainingBranchAndBoundaryMutants()
    {
        var customEnc = new CustomFieldEncryptor();
        var keyProvider = new SpyKeyProvider();
        var cfg = new AuditConfiguration { MaxStringLength = 20 };
        cfg.EncryptedFields.Add("Email");

        new AuditSensitivityPipeline(cfg, keyProvider: null, fieldEncryptor: customEnc).FieldEncryptor.Should().BeSameAs(customEnc);
        new AuditSensitivityPipeline(cfg, keyProvider: keyProvider, fieldEncryptor: customEnc).FieldEncryptor.Should().BeSameAs(customEnc);
        new AuditSensitivityPipeline(cfg, keyProvider: keyProvider, fieldEncryptor: null).FieldEncryptor.Should().BeOfType<AesGcmAuditFieldEncryptor>();

        // 1. Context CrLf stripping & ReferenceEquals preservation when only ErrorCode changes
        var pipeline = new AuditSensitivityPipeline(cfg, keyProvider);
        var cleanContextRecord = CreateRecord(
            correlationId: "corr-ok",
            causationId: "caus-ok",
            requestId: "req-ok",
            ipAddress: "127.0.0.1",
            userAgent: "ua-ok",
            organizationId: "org-ok",
            actorDisplayName: "Clean User",
            errorCode: "ERR\r\n1");

        var sanitizedErrOnly = await pipeline.SanitizeAsync(cleanContextRecord);
        sanitizedErrOnly.ErrorCode.Should().Be("ERR1");
        ReferenceEquals(sanitizedErrOnly.Context, cleanContextRecord.Context).Should().BeTrue();
        ReferenceEquals(sanitizedErrOnly.Actor, cleanContextRecord.Actor).Should().BeTrue();

        var dirtyContextRecord = CreateRecord(
            correlationId: "c\r\n1",
            causationId: "ca\r\n2",
            requestId: "r\r\n3",
            ipAddress: "1.2.\r\n3.4",
            userAgent: "ua\r\n5",
            organizationId: "org\r\n6",
            errorCode: "e\r\n7",
            metadata: new Dictionary<string, string> { ["note"] = "a\r\nb", ["nullVal"] = null! });

        var sanitizedCtx = await pipeline.SanitizeAsync(dirtyContextRecord);
        sanitizedCtx.Context.CorrelationId.Should().Be("c1");
        sanitizedCtx.Context.CausationId.Should().Be("ca2");
        sanitizedCtx.Context.RequestId.Should().Be("r3");
        sanitizedCtx.Context.IpAddress.Should().Be("1.2.3.4");
        sanitizedCtx.Context.UserAgent.Should().Be("ua5");
        sanitizedCtx.Context.OrganizationId.Should().Be("org6");
        sanitizedCtx.ErrorCode.Should().Be("e7");
        sanitizedCtx.Context.Metadata!["note"].Should().Be("ab");
        sanitizedCtx.Context.Metadata!["nullVal"].Should().Be(string.Empty);

        // 2. ApplyAsync default subject fallback
        var encChange = new[] { new AuditChange("Email", "old@example.com", null) };
        await pipeline.ApplyAsync(encChange, "explicit-t");
        await pipeline.ApplyAsync(encChange, null!);
        await pipeline.ApplyAsync(encChange, "");
        await pipeline.ApplyAsync(encChange, "   ");
        keyProvider.RequestedSubjectIds.Should().Equal("explicit-t", "default", "default", "default");

        // 3. IsRedacted combinations & CrLf preservation in changes & OldValue encryption when NewValue is null
        var alreadyRedacted = new[] { AuditChange.Redacted("Card") };
        var redactedRes = await pipeline.ApplyAsync(alreadyRedacted, "t1");
        ReferenceEquals(redactedRes, alreadyRedacted).Should().BeTrue();

        var partialRedacted1 = new[] { new AuditChange("Card", "old", null, IsRedacted: true) };
        var partialRedacted2 = new[] { new AuditChange("Card", null, "new", IsRedacted: true) };
        (await pipeline.ApplyAsync(partialRedacted1, "t1"))![0].OldValue.Should().BeNull();
        (await pipeline.ApplyAsync(partialRedacted2, "t1"))![0].NewValue.Should().BeNull();

        var crlfChanges = new[] { new AuditChange("Notes", "a\r\nb", "c\r\nd") };
        var crlfRes = await pipeline.ApplyAsync(crlfChanges, "t1");
        crlfRes![0].OldValue.Should().Be("a\r\nb");
        crlfRes![0].NewValue.Should().Be("c\r\nd");

        var oldOnlyEnc = new[] { new AuditChange("Email", "secret@example.com", null) };
        var oldOnlyEncRes = await pipeline.ApplyAsync(oldOnlyEnc, "t1");
        oldOnlyEncRes![0].OldValue.Should().StartWith(AesGcmAuditFieldEncryptor.EnvelopePrefix);
        oldOnlyEncRes![0].NewValue.Should().BeNull();

        // Encrypted field when no encryptor configured
        var noEncPipeline = new AuditSensitivityPipeline(cfg);
        var noEncRes = await noEncPipeline.ApplyAsync(oldOnlyEnc, "t1");
        noEncRes![0].OldValue.Should().Be("secret@example.com");

        // Custom IAuditFieldEncryptor (non-AesGcm) tenantId != null vs null
        var customPipeline = new AuditSensitivityPipeline(cfg, fieldEncryptor: customEnc);
        var customRec = CreateRecord(tenantId: "t-custom", actorId: "u-custom", changes: new[] { new AuditChange("Email", "a", "b") });
        await customPipeline.SanitizeAsync(customRec);
        await customPipeline.ApplyAsync(new[] { new AuditChange("Email", "c", null) }, "t-apply");
        customEnc.Calls.Should().Contain(x => x.SubjectId == AesGcmAuditFieldEncryptor.FormatScopedSubjectId("t-custom", "u-custom"));
        customEnc.Calls.Should().Contain(x => x.SubjectId == "t-apply");

        // 4. BoundMetadata (SanitizeContextMetadata = false)
        var noSanitizeCfg = new AuditConfiguration { SanitizeContextMetadata = false, MaxStringLength = 20 };
        var boundPipeline = new AuditSensitivityPipeline(noSanitizeCfg);
        var nullMetaRec = CreateRecord(metadata: null);
        ReferenceEquals((await boundPipeline.SanitizeAsync(nullMetaRec)).Context.Metadata, null).Should().BeTrue();

        var emptyMetaRec = CreateRecord(metadata: ImmutableDictionary<string, string>.Empty);
        ReferenceEquals((await boundPipeline.SanitizeAsync(emptyMetaRec)).Context.Metadata, emptyMetaRec.Context.Metadata).Should().BeTrue();

        var mixedMetaRec = CreateRecord(metadata: new Dictionary<string, string>
        {
            ["clean"] = "ok",
            ["Password"] = "pw\r\n1",
            ["NullKey"] = null!,
            ["dirty"] = "x\r\ny"
        });
        var boundedMeta = (await boundPipeline.SanitizeAsync(mixedMetaRec)).Context.Metadata!;
        boundedMeta["clean"].Should().Be("ok");
        boundedMeta["Password"].Should().Be("pw1");
        boundedMeta["NullKey"].Should().Be(string.Empty);
        boundedMeta["dirty"].Should().Be("xy");

        // 5. SanitizeImpersonation
        var cleanImp = AuditImpersonation.ForSupportSession("op-1", "T-1", "Valid reason", impersonatorDisplayName: "Op One");
        var cleanImpRec = CreateRecord(impersonation: cleanImp, classification: AuditSecurityClassification.PrivilegedControl);
        ReferenceEquals((await pipeline.SanitizeAsync(cleanImpRec)).Impersonation, cleanImp).Should().BeTrue();

        var dirtyJustImp = AuditImpersonation.ForSupportSession("op-1", "T-1", "Need\r\naccess", impersonatorDisplayName: "Op One");
        var dirtyJustRes = await pipeline.SanitizeAsync(cleanImpRec with { Impersonation = dirtyJustImp });
        dirtyJustRes.Impersonation!.Justification.Should().Be("Needaccess");
        dirtyJustRes.Impersonation!.ImpersonatorDisplayName.Should().Be("Op One");

        var dirtyDispImp = AuditImpersonation.ForSupportSession("op-1", "T-1", "Valid reason", impersonatorDisplayName: "Op\r\nOne");
        var dirtyDispRes = await pipeline.SanitizeAsync(cleanImpRec with { Impersonation = dirtyDispImp });
        dirtyDispRes.Impersonation!.ImpersonatorDisplayName.Should().Be("OpOne");

        // 6. Control char at index 0 & IsAlreadyTruncated boundaries (20 + 11 = 31)
        var shortAlreadyTruncated = "0123456789ABCD[TRUNCATED]"; // len 25 > 20, <= 31, and > 9 (20 - 11)
        var exactSurrogateTruncated = new string('a', 19) + "\uD83D" + "[TRUNCATED]"; // len 31 == 20 + 11; re-truncation would back up past high surrogate to len 30
        var overTruncated = new string('a', 21) + "[TRUNCATED]";
        var expectedOverTruncated = new string('a', 20) + "[TRUNCATED]";
        var boundaryRec = CreateRecord(
            errorCode: "\0leading-null",
            userAgent: shortAlreadyTruncated,
            requestId: exactSurrogateTruncated,
            correlationId: overTruncated);
        var boundaryRes = await pipeline.SanitizeAsync(boundaryRec);
        boundaryRes.ErrorCode.Should().Be("leading-null");
        boundaryRes.Context.UserAgent.Should().Be(shortAlreadyTruncated);
        boundaryRes.Context.RequestId.Should().Be(exactSurrogateTruncated);
        boundaryRes.Context.CorrelationId.Should().Be(expectedOverTruncated);

        // 7. HashValueKeyed guards and exact digest
        byte[] hmacKey = Encoding.UTF8.GetBytes("super-secret-hmac-key");
        Action hashNull = () => AuditSensitivityPipeline.HashValueKeyed(null!, hmacKey);
        Action hashEmptyKey = () => AuditSensitivityPipeline.HashValueKeyed("val", ReadOnlySpan<byte>.Empty);
        hashNull.Should().Throw<ArgumentNullException>().WithParameterName("value");
        var emptyKeyEx = hashEmptyKey.Should().Throw<ArgumentException>();
        emptyKeyEx.Which.Message.Should().StartWith("HMAC pseudonymization key cannot be empty.");

        var expectedHex = Convert.ToHexString(HMACSHA256.HashData(hmacKey, Encoding.UTF8.GetBytes("val"))).ToLowerInvariant();
        AuditSensitivityPipeline.HashValueKeyed("val", hmacKey).Should().Be(expectedHex);
    }

    // 7. BufferedAuditStoreDecorator & BufferedAuditStoreOptions

    /// <summary>Kills dispose/channel guards, chain-head forwarding, drop telemetry, multi-worker partitioning, tie-break sort, DLQ crypto/ACL, and key zeroing.</summary>
    [Fact]
    public async Task BufferedAuditStoreDecorator_KillsGuardsForwardingSortingAndDlqMutants()
    {
        // Options null key setter
        var opts = new BufferedAuditStoreOptions { DeadLetterEncryptionKey = RandomNumberGenerator.GetBytes(32) };
        opts.DeadLetterEncryptionKey = null;
        opts.DeadLetterEncryptionKey.Should().BeNull();

        // Disposed guards before & during SanitizeAsync (AppendAsync & AppendBatchAsync)
        var spyPipe = new CountingSensitivityPipeline();
        var inner = new ChainHeadRecordingStore();
        var buf1 = new BufferedAuditStoreDecorator(inner, new BufferedAuditStoreOptions { FlushInterval = TimeSpan.FromMilliseconds(20) }, sensitivityPipeline: spyPipe);
        await buf1.DisposeAsync();
        await buf1.DisposeAsync(); // second DisposeAsync is no-op (kills return; -> ;)
        inner.AsyncDisposeCount.Should().Be(1);

        Func<Task> appendAfterDispose = async () => await buf1.AppendAsync(CreateRecord());
        Func<Task> batchAfterDispose = async () => await buf1.AppendBatchAsync(new[] { CreateRecord() });
        await appendAfterDispose.Should().ThrowAsync<ObjectDisposedException>();
        await batchAfterDispose.Should().ThrowAsync<ObjectDisposedException>();
        spyPipe.CallCount.Should().Be(0);

        // Dispose during SanitizeAsync (ObjectDisposedException with null InnerException)
        var sanitizeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSanitize = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        spyPipe.Handler = async (rec, ct) =>
        {
            sanitizeStarted.TrySetResult();
            await releaseSanitize.Task.ConfigureAwait(false);
            return rec;
        };
        var bufMid = new BufferedAuditStoreDecorator(new PlainRecordingStore(), new BufferedAuditStoreOptions { FlushInterval = TimeSpan.FromMilliseconds(20) }, sensitivityPipeline: spyPipe);
        var midAppendTask = bufMid.AppendAsync(CreateRecord()).AsTask();
        await sanitizeStarted.Task;
        var midDisposeTask = bufMid.DisposeAsync().AsTask();
        releaseSanitize.SetResult();
        await midDisposeTask;
        var midEx = await Assert.ThrowsAsync<ObjectDisposedException>(() => midAppendTask);
        midEx.InnerException.Should().BeNull();

        // Same mid-SanitizeAsync race for AppendBatchAsync
        var bStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        spyPipe.Handler = async (rec, ct) =>
        {
            bStart.TrySetResult();
            await bRelease.Task.ConfigureAwait(false);
            return rec;
        };
        var bufMidBatch = new BufferedAuditStoreDecorator(new PlainRecordingStore(), new BufferedAuditStoreOptions { FlushInterval = TimeSpan.FromMilliseconds(20) }, sensitivityPipeline: spyPipe);
        var midBatchTask = bufMidBatch.AppendBatchAsync(new[] { CreateRecord() }).AsTask();
        await bStart.Task;
        var midBatchDispose = bufMidBatch.DisposeAsync().AsTask();
        bRelease.SetResult();
        await midBatchDispose;
        var midBatchEx = await Assert.ThrowsAsync<ObjectDisposedException>(() => midBatchTask);
        midBatchEx.InnerException.Should().BeNull();

        // Blocked on full channel when DisposeAsync closes channel (ChannelClosedException -> ObjectDisposedException)
        var blockFlush = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingStore = new PlainRecordingStore
        {
            OnAppendBatch = async _ =>
            {
                flushStarted.TrySetResult();
                await blockFlush.Task.ConfigureAwait(false);
            }
        };
        var fullBuf = new BufferedAuditStoreDecorator(blockingStore, new BufferedAuditStoreOptions
        {
            Capacity = 1,
            BatchSize = 1,
            FullMode = BoundedChannelFullMode.Wait,
            FlushInterval = TimeSpan.FromMilliseconds(10)
        });
        await fullBuf.AppendAsync(CreateRecord());
        await flushStarted.Task;
        await fullBuf.AppendAsync(CreateRecord()); // fills capacity=1 while worker is blocked in OnAppendBatch
        var blockedWriteTask = fullBuf.AppendAsync(CreateRecord()).AsTask();
        var blockedBatchTask = fullBuf.AppendBatchAsync(new[] { CreateRecord() }).AsTask();
        await Task.Delay(30);
        var closeTask = fullBuf.DisposeAsync().AsTask();
        blockFlush.SetResult();
        await closeTask;
        await Assert.ThrowsAsync<ObjectDisposedException>(() => blockedWriteTask);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => blockedBatchTask);

        // Chain head forwarding (IAuditChainHeadProvider, ITransactionalAuditChainHeadProvider, plain fallback)
        var headStore = new ChainHeadRecordingStore();
        headStore.Heads["t1"] = "head-hash-1";
        headStore.TxHeads["t1"] = "tx-head-hash-1";
        await using (var headBuf = new BufferedAuditStoreDecorator(headStore))
        {
            (await headBuf.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().Be("head-hash-1");
            using var conn = new StubDbConnection();
            (await headBuf.GetLatestIntegrityHashAsync(new TenantId("t1"), conn, null)).Should().Be("tx-head-hash-1");
            headStore.QueryCallCount.Should().Be(0);
        }

        var plainStore = new PlainRecordingStore();
        await using (var plainBuf = new BufferedAuditStoreDecorator(plainStore))
        {
            (await plainBuf.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().BeNull();
            plainStore.Appended.Add(CreateRecord(tenantId: "t1", integrityHash: "plain-h1"));
            (await plainBuf.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().Be("plain-h1");
        }

        // OnItemDropped telemetry + logger + callback
        var dropLogger = new CapturingLogger<BufferedAuditStoreDecorator>();
        var droppedList = new List<AuditRecord>();
        var dropGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropWorkerBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropInner = new PlainRecordingStore
        {
            OnAppendBatch = async _ =>
            {
                dropWorkerBusy.TrySetResult();
                await dropGate.Task.ConfigureAwait(false);
            }
        };
        var dropBuf = new BufferedAuditStoreDecorator(dropInner, new BufferedAuditStoreOptions
        {
            Capacity = 1,
            BatchSize = 1,
            FullMode = BoundedChannelFullMode.DropWrite,
            FlushInterval = TimeSpan.FromMilliseconds(10),
            OnRecordDropped = r => droppedList.Add(r)
        }, dropLogger);
        var firstRec = CreateRecord(tenantId: "drop-t", action: AuditAction.Delete);
        await dropBuf.AppendAsync(firstRec);
        await dropWorkerBusy.Task;
        await dropBuf.AppendAsync(CreateRecord(tenantId: "drop-t", action: AuditAction.Delete)); // queued
        var thirdRec = CreateRecord(tenantId: "drop-t", action: AuditAction.Delete);
        await dropBuf.AppendAsync(thirdRec); // dropped
        dropGate.SetResult();
        await dropBuf.DisposeAsync();
        dropBuf.DroppedRecordCount.Should().BeGreaterThan(0);
        droppedList.Should().Contain(r => r.Id == thirdRec.Id);
        dropLogger.Entries.Should().Contain(e => e.Level == LogLevel.Critical && e.Message.Contains("drop-t") && e.Message.Contains(AuditAction.Delete.Code));

        // ProcessQueueAsync loop error catch (FlushInterval > uint.MaxValue ms) with logger & without logger
        var loopLogger = new CapturingLogger<BufferedAuditStoreDecorator>();
        var loopBufWithLog = new BufferedAuditStoreDecorator(new PlainRecordingStore(), new BufferedAuditStoreOptions
        {
            BatchSize = 10,
            FlushInterval = TimeSpan.FromDays(60)
        }, loopLogger);
        await loopBufWithLog.AppendAsync(CreateRecord());
        await loopBufWithLog.DisposeAsync();
        loopLogger.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("Unexpected error"));

        var loopBufNoLog = new BufferedAuditStoreDecorator(new PlainRecordingStore(), new BufferedAuditStoreOptions
        {
            BatchSize = 10,
            FlushInterval = TimeSpan.FromDays(60)
        });
        await loopBufNoLog.AppendAsync(CreateRecord());
        await loopBufNoLog.DisposeAsync();

        // Multi-tenant batch partitioning + tie-breaker sort by Id when OccurredAt is identical
        var sameTime = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var highId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var lowId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var batchRecorder = new PlainRecordingStore();
        await using (var sortBuf = new BufferedAuditStoreDecorator(batchRecorder, new BufferedAuditStoreOptions
        {
            BatchSize = 10,
            FlushInterval = TimeSpan.FromMilliseconds(30),
            WorkerCount = 1
        }))
        {
            await sortBuf.AppendBatchAsync(new[]
            {
                CreateRecord(tenantId: "tA", occurredAt: sameTime, id: highId),
                CreateRecord(tenantId: "tB", occurredAt: sameTime, id: highId),
                CreateRecord(tenantId: "tA", occurredAt: sameTime, id: lowId)
            });
        }
        batchRecorder.Batches.Should().HaveCount(2);
        foreach (var batch in batchRecorder.Batches)
        {
            batch.Select(r => r.Context.TenantId.Value).Distinct().Should().ContainSingle();
        }
        var tABatch = batchRecorder.Batches.Single(b => b[0].Context.TenantId.Value == "tA");
        tABatch.Select(r => r.Id).Should().Equal(lowId, highId);

        // Multi-worker partitioning: blocking one tenant on Worker 0 does not block another tenant on Worker 1
        string tenantBucket0 = FindTenantForBucket(0, 2);
        string tenantBucket1 = FindTenantForBucket(1, 2);
        var bucket0Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBucket0 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bucket1Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var multiWorkerStore = new PlainRecordingStore
        {
            OnAppendBatch = async recs =>
            {
                if (recs[0].Context.TenantId.Value == tenantBucket0)
                {
                    bucket0Entered.TrySetResult();
                    await releaseBucket0.Task.ConfigureAwait(false);
                }
                else if (recs[0].Context.TenantId.Value == tenantBucket1)
                {
                    bucket1Done.TrySetResult();
                }
            }
        };
        await using (var multiWorkerBuf = new BufferedAuditStoreDecorator(multiWorkerStore, new BufferedAuditStoreOptions
        {
            WorkerCount = 2,
            BatchSize = 1,
            FlushInterval = TimeSpan.FromMilliseconds(10)
        }))
        {
            await multiWorkerBuf.AppendAsync(CreateRecord(tenantId: tenantBucket0));
            await bucket0Entered.Task;
            await multiWorkerBuf.AppendAsync(CreateRecord(tenantId: tenantBucket1));
            await bucket1Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            releaseBucket0.SetResult();
        }

        // 2-record mixed-tenant batch must split into 2 single-tenant AppendBatchAsync calls (kills != -> == in IsSingleTenant)
        var twoTenantRecorder = new PlainRecordingStore();
        await using (var twoTenantBuf = new BufferedAuditStoreDecorator(twoTenantRecorder, new BufferedAuditStoreOptions
        {
            BatchSize = 10,
            FlushInterval = TimeSpan.FromMilliseconds(30),
            WorkerCount = 1
        }))
        {
            await twoTenantBuf.AppendBatchAsync(new[]
            {
                CreateRecord(tenantId: "t1"),
                CreateRecord(tenantId: "t2")
            });
        }
        twoTenantRecorder.Batches.Should().HaveCount(2);
        foreach (var batch in twoTenantRecorder.Batches)
        {
            batch.Select(r => r.Context.TenantId.Value).Distinct().Should().ContainSingle();
        }

        // Fast-flush when BatchSize is reached immediately and via 3-item staggered accumulation (kills < -> <= and < -> >)
        var fastFlushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastFlushStore = new PlainRecordingStore
        {
            OnAppendBatch = recs =>
            {
                if (recs.Count == 2)
                {
                    fastFlushed.TrySetResult();
                }
                return ValueTask.CompletedTask;
            }
        };
        await using (var fastFlushBuf = new BufferedAuditStoreDecorator(fastFlushStore, new BufferedAuditStoreOptions
        {
            BatchSize = 2,
            FlushInterval = TimeSpan.FromSeconds(10)
        }))
        {
            await fastFlushBuf.AppendBatchAsync(new[] { CreateRecord(), CreateRecord() });
            await fastFlushed.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
        }

        var staggerFlushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staggerBatches = new List<IReadOnlyList<AuditRecord>>();
        var staggerRecorder = new PlainRecordingStore
        {
            OnAppendBatch = recs =>
            {
                staggerBatches.Add(recs.ToArray());
                if (recs.Count == 3)
                {
                    staggerFlushed.TrySetResult();
                }
                return ValueTask.CompletedTask;
            }
        };
        await using (var staggerBuf = new BufferedAuditStoreDecorator(staggerRecorder, new BufferedAuditStoreOptions
        {
            BatchSize = 3,
            FlushInterval = TimeSpan.FromSeconds(10)
        }))
        {
            await staggerBuf.AppendAsync(CreateRecord());
            await Task.Delay(40);
            await staggerBuf.AppendAsync(CreateRecord());
            await Task.Delay(40);
            await staggerBuf.AppendAsync(CreateRecord());
            await staggerFlushed.Task.WaitAsync(TimeSpan.FromMilliseconds(1500));
        }
        staggerRecorder.AppendBatchCallCount.Should().Be(1);
        staggerBatches.Should().ContainSingle();
        staggerBatches[0].Should().HaveCount(3);

        // EncryptDeadLetterBatch / DecryptDeadLetterBatch edge cases
        byte[] dlqKey = RandomNumberGenerator.GetBytes(32);
        Action nullBatchEnc = () => BufferedAuditStoreDecorator.EncryptDeadLetterBatch(null!, dlqKey);
        Action badKeyEnc = () => BufferedAuditStoreDecorator.EncryptDeadLetterBatch(new[] { CreateRecord() }, new byte[16]);
        Action badKeyDec = () => BufferedAuditStoreDecorator.DecryptDeadLetterBatch(new byte[40], new byte[16]);
        nullBatchEnc.Should().Throw<ArgumentNullException>();
        badKeyEnc.Should().Throw<ArgumentException>().WithMessage("*32*");
        badKeyDec.Should().Throw<ArgumentException>().WithMessage("*32*");

        var sameBatch = new[] { CreateRecord() };
        var enc1 = BufferedAuditStoreDecorator.EncryptDeadLetterBatch(sameBatch, dlqKey);
        var enc2 = BufferedAuditStoreDecorator.EncryptDeadLetterBatch(sameBatch, dlqKey);
        enc1.AsSpan().SequenceEqual(enc2).Should().BeFalse();

        // Exact 29-byte valid AES-GCM payload (0-byte plaintext) bypasses length guard (< 29) and hits JSON deserialization
        var zeroPlainPayload = new byte[1 + 12 + 16];
        zeroPlainPayload[0] = 0x01;
        using (var aes = new AesGcm(dlqKey, 16))
        {
            aes.Encrypt(zeroPlainPayload.AsSpan(1, 12), ReadOnlySpan<byte>.Empty, Span<byte>.Empty, zeroPlainPayload.AsSpan(13, 16));
        }
        Action decZero = () => BufferedAuditStoreDecorator.DecryptDeadLetterBatch(zeroPlainPayload, dlqKey);
        decZero.Should().Throw<JsonException>();

        // DLQ write restricts Windows ACLs & DisposeAsync/Dispose zero DLQ key and honor single dispose
        var dlqDir = Path.Combine(Path.GetTempPath(), $"aud-r2-dlq-{Guid.NewGuid():N}");
        try
        {
            var syncStore = new SyncOnlyStore();
            var throwingForDlq = new AlwaysThrowingAuditStore();
            var encDlqBuf = new BufferedAuditStoreDecorator(throwingForDlq, new BufferedAuditStoreOptions
            {
                BatchSize = 1,
                FlushInterval = TimeSpan.FromMilliseconds(10),
                DeadLetterDirectory = dlqDir,
                EncryptDeadLetterQueue = true
            });
            await encDlqBuf.AppendAsync(CreateRecord());
            var keyMem = encDlqBuf.EffectiveDeadLetterEncryptionKey!.Value;
            await encDlqBuf.DisposeAsync();
            keyMem.ToArray().Should().OnlyContain(b => b == 0);

            if (OperatingSystem.IsWindows())
            {
                AssertWindowsDlqAcls(dlqDir);
            }

            // Synchronous Dispose() twice & key zeroing
            var syncBuf = new BufferedAuditStoreDecorator(syncStore, new BufferedAuditStoreOptions
            {
                EncryptDeadLetterQueue = true
            });
            var syncKeyMem = syncBuf.EffectiveDeadLetterEncryptionKey!.Value;
            syncBuf.Dispose();
            syncBuf.Dispose();
            syncStore.SyncDisposeCount.Should().Be(1);
            syncKeyMem.ToArray().Should().OnlyContain(b => b == 0);
        }
        finally
        {
            if (Directory.Exists(dlqDir))
            {
                Directory.Delete(dlqDir, recursive: true);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void AssertWindowsDlqAcls(string dlqDir)
    {
        var currentUser = WindowsIdentity.GetCurrent().User!;
        var dirAcl = new DirectoryInfo(dlqDir).GetAccessControl();
        dirAcl.AreAccessRulesProtected.Should().BeTrue();
        var dirRules = dirAcl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        dirRules.Should().ContainSingle();
        foreach (var r in dirRules)
        {
            r.IsInherited.Should().BeFalse();
            r.IdentityReference.Equals(currentUser).Should().BeTrue();
            r.InheritanceFlags.Should().Be(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        }

        var dlqFiles = Directory.GetFiles(dlqDir);
        dlqFiles.Should().NotBeEmpty();
        AssertWindowsProtectedFileAcls(dlqFiles[0]);
    }

    [SupportedOSPlatform("windows")]
    private static void AssertWindowsProtectedFileAcls(string filePath)
    {
        var currentUser = WindowsIdentity.GetCurrent().User!;
        var fileAcl = new FileInfo(filePath).GetAccessControl();
        fileAcl.AreAccessRulesProtected.Should().BeTrue();
        var fileRules = fileAcl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        fileRules.Should().ContainSingle();
        fileRules[0].IsInherited.Should().BeFalse();
        fileRules[0].IdentityReference.Equals(currentUser).Should().BeTrue();
    }

    private static string FindTenantForBucket(int targetBucket, int workerCount)
    {
        for (int i = 0; i < 1000; i++)
        {
            string candidate = $"tenant-bucket-{i}";
            uint hash = (uint)StringComparer.Ordinal.GetHashCode(candidate);
            if ((int)(hash % (uint)workerCount) == targetBucket)
            {
                return candidate;
            }
        }
        throw new InvalidOperationException("Could not find tenant hash bucket.");
    }

    // 8. InMemoryCryptoKeyProvider

    /// <summary>Kills argument, cancellation, and shred-state mutants in InMemoryCryptoKeyProvider.</summary>
    [Fact]
    public async Task InMemoryCryptoKeyProvider_KillsGuardsAndCancellationMutants()
    {
        var provider = new InMemoryCryptoKeyProvider();
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();

        Func<Task> getBlank = async () => await provider.GetEncryptionKeyAsync(" ");
        Func<Task> getCanceled = async () => await provider.GetEncryptionKeyAsync("sub-1", canceledCts.Token);
        Func<Task> shredBlank = async () => await provider.ShredKeyAsync(" ");
        Func<Task> shredCanceled = async () => await provider.ShredKeyAsync("sub-1", canceledCts.Token);
        Action isShreddedBlank = () => provider.IsKeyShredded(" ");

        await getBlank.Should().ThrowAsync<ArgumentException>();
        await getCanceled.Should().ThrowAsync<OperationCanceledException>();
        await shredBlank.Should().ThrowAsync<ArgumentException>();
        await shredCanceled.Should().ThrowAsync<OperationCanceledException>();
        isShreddedBlank.Should().Throw<ArgumentException>();

        await provider.GetEncryptionKeyAsync("sub-1");
        var keysField = typeof(InMemoryCryptoKeyProvider).GetField("_keys", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var keysDict = (ConcurrentDictionary<string, byte[]>)keysField.GetValue(provider)!;
        var internalKey = keysDict["sub-1"];
        internalKey.Should().HaveCount(32);

        await provider.ShredKeyAsync("sub-1");
        keysDict.ContainsKey("sub-1").Should().BeFalse();
        internalKey.Should().OnlyContain(b => b == 0);

        await provider.ShredKeyAsync("never-created");
        provider.IsKeyShredded("sub-1").Should().BeTrue();
        provider.IsKeyShredded("never-created").Should().BeTrue();
    }

    // 9. IntegrityAuditStoreDecorator

    /// <summary>Kills KeyedSemaphoreSlim injection, retry idempotency, transactional sanitization, key rotation, and cancellation mutants.</summary>
    [Fact]
    public async Task IntegrityAuditStoreDecorator_KillsRetryKeyRotationAndIdempotencyMutants()
    {
        var keyProvider = new RotatingIntegrityKeyProvider { CurrentKeyId = "key-v2" };
        var integritySvc = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var customLocks = new KeyedSemaphoreSlim();

        // 1. Custom KeyedSemaphoreSlim is used & first-attempt AppendAsync avoids QueryAsync
        var inFlightObserved = 0;
        var headStore = new ChainHeadRecordingStore
        {
            OnAppend = (rec, _) =>
            {
                inFlightObserved = customLocks.ActiveLockCount;
                return ValueTask.CompletedTask;
            }
        };
        await using (var dec = new IntegrityAuditStoreDecorator(headStore, integritySvc, customLocks))
        {
            await dec.AppendAsync(CreateRecord(tenantId: "t1"));
            inFlightObserved.Should().Be(1);
            headStore.QueryCallCount.Should().Be(0);

            // First-attempt AppendBatchAsync also avoids QueryAsync
            await dec.AppendBatchAsync(new[] { CreateRecord(tenantId: "t1") });
            headStore.QueryCallCount.Should().Be(0);
        }

        // 2. AppendBatchAsync retry idempotency (all persisted before transient throw -> no duplicate append)
        var batchRetryStore = new ChainHeadRecordingStore();
        int batchAttempts = 0;
        batchRetryStore.OnAppendBatch = (recs, _) =>
        {
            batchAttempts++;
            foreach (var r in recs)
            {
                batchRetryStore.Appended.Add(r);
                batchRetryStore.Heads[r.Context.TenantId.Value] = r.IntegrityHash;
            }
            if (batchAttempts == 1)
            {
                throw new IOException("transient after commit");
            }
            return ValueTask.CompletedTask;
        };
        await using (var batchDec = new IntegrityAuditStoreDecorator(batchRetryStore, integritySvc))
        {
            await batchDec.AppendBatchAsync(new[] { CreateRecord(tenantId: "t1"), CreateRecord(tenantId: "t1") });
            batchAttempts.Should().Be(1);
            batchRetryStore.Appended.Should().HaveCount(2);
            batchRetryStore.QueryCallCount.Should().BeGreaterThanOrEqualTo(2);
        }

        // Partial batch persistence (1 of 2 persisted) -> AreAllRecordsPersistedAsync returns false -> retries batch
        var partialStore = new ChainHeadRecordingStore();
        int partialAttempts = 0;
        partialStore.OnAppendBatch = (recs, _) =>
        {
            partialAttempts++;
            if (partialAttempts == 1)
            {
                partialStore.Appended.Add(recs[0]);
                throw new IOException("partial failure");
            }
            partialStore.Appended.Add(recs[1]);
            return ValueTask.CompletedTask;
        };
        await using (var partialDec = new IntegrityAuditStoreDecorator(partialStore, integritySvc))
        {
            await partialDec.AppendBatchAsync(new[] { CreateRecord(tenantId: "t1"), CreateRecord(tenantId: "t1") });
            partialAttempts.Should().Be(2);
            partialStore.Appended.Should().HaveCount(2);
        }

        // 3. Transactional AppendBatchAsync with and without sensitivityPipeline
        var txStore = new ChainHeadRecordingStore();
        var sensitivity = new AuditSensitivityPipeline(new AuditConfiguration());
        using var conn = new StubDbConnection();
        await using (var txWithSens = new IntegrityAuditStoreDecorator(txStore, integritySvc, sensitivityPipeline: sensitivity))
        {
            var rWithSecret = CreateRecord(
                changes: new[]
                {
                    new AuditChange("Password", "s1", "s2"),
                    new AuditChange("Email", "a@b.com", "c@d.com")
                },
                metadata: new Dictionary<string, string> { ["Password"] = "secret-meta" });
            await txWithSens.AppendBatchAsync(new[] { rWithSecret }, conn, transaction: null);
            var persisted = txStore.Appended.Single();
            persisted.Changes!.Should().HaveCount(1);
            persisted.Changes![0].Field.Should().Be("Email");
            persisted.Context.Metadata!["Password"].Should().Be(AuditSensitivityPipeline.RedactedLiteral);
        }
        await using (var txNoSens = new IntegrityAuditStoreDecorator(txStore, integritySvc, sensitivityPipeline: null))
        {
            var rWithSecret2 = CreateRecord(changes: new[]
            {
                new AuditChange("Password", "s1", "s2")
            });
            await txNoSens.AppendBatchAsync(new[] { rWithSecret2 }, conn, transaction: null);
            txStore.Appended.Should().HaveCount(2);
            txStore.Appended.Last().Changes!.Should().HaveCount(1);
            txStore.Appended.Last().Changes![0].Field.Should().Be("Password");
        }

        // 4. Key rotation KeyId resolution
        var rotStore = new ChainHeadRecordingStore();
        await using (var rotDec = new IntegrityAuditStoreDecorator(rotStore, integritySvc))
        {
            await rotDec.AppendAsync(CreateRecord(keyId: null));
            rotStore.Appended.Last().KeyId.Should().Be("key-v2");

            await rotDec.AppendAsync(CreateRecord(keyId: "   "));
            rotStore.Appended.Last().KeyId.Should().Be("key-v2");

            await rotDec.AppendAsync(CreateRecord(keyId: "key-v1"));
            rotStore.Appended.Last().KeyId.Should().Be("key-v1");

            keyProvider.CurrentKeyId = "   ";
            await rotDec.AppendAsync(CreateRecord(keyId: null));
            rotStore.Appended.Last().KeyId.Should().BeNull();
        }

        // 5. IsRecordAlreadyPersistedAsync finds target at index >= 1 & rethrows OperationCanceledException when canceled
        var sameTime = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var otherRec = CreateRecord(tenantId: "t1", occurredAt: sameTime);
        var targetRec = CreateRecord(tenantId: "t1", occurredAt: sameTime);
        var multiMatchStore = new ChainHeadRecordingStore();
        multiMatchStore.Appended.Add(otherRec);
        int appendCalls = 0;
        multiMatchStore.OnAppend = (rec, _) =>
        {
            appendCalls++;
            multiMatchStore.Appended.Add(rec);
            if (appendCalls == 1)
            {
                throw new IOException("transient");
            }
            return ValueTask.CompletedTask;
        };
        await using (var idxDec = new IntegrityAuditStoreDecorator(multiMatchStore, integritySvc))
        {
            await idxDec.AppendAsync(targetRec);
            appendCalls.Should().Be(1);
            multiMatchStore.Appended.Should().HaveCount(2);
        }

        using var cts = new CancellationTokenSource();
        var cancelStore = new ChainHeadRecordingStore();
        int cancelAppendCalls = 0;
        cancelStore.OnAppend = (_, _) =>
        {
            cancelAppendCalls++;
            if (cancelAppendCalls == 1)
            {
                throw new TimeoutException("transient before retry query");
            }
            return ValueTask.CompletedTask;
        };
        cancelStore.OnQuery = (_, ct) =>
        {
            cts.Cancel();
            throw new OperationCanceledException(ct);
        };
        await using (var cancelDec = new IntegrityAuditStoreDecorator(cancelStore, integritySvc))
        {
            Func<Task> act = async () => await cancelDec.AppendAsync(CreateRecord(), cts.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();
            cancelAppendCalls.Should().Be(1);
        }
    }

    // 10. ResilientAuditStoreDecorator

    /// <summary>Kills FailOpen cancellation handling, batch buffer bypass, chain-head forwarding, Dispose, and deferred file ACL hardening.</summary>
    [Fact]
    public async Task ResilientAuditStoreDecorator_KillsCancellationBypassForwardingAndDeferredAclMutants()
    {
        var failOpenCfg = new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.FailOpen };

        // 1. FailOpen propagates when caller token is canceled even if store throws InvalidOperationException
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        await using (var res = new ResilientAuditStoreDecorator(new AlwaysThrowingAuditStore(), failOpenCfg))
        {
            Func<Task> singleCanceled = async () => await res.AppendAsync(CreateRecord(), canceledCts.Token);
            Func<Task> batchCanceled = async () => await res.AppendBatchAsync(new[] { CreateRecord() }, canceledCts.Token);
            await singleCanceled.Should().ThrowAsync<InvalidOperationException>();
            await batchCanceled.Should().ThrowAsync<InvalidOperationException>();
        }

        // FailOpen propagates OperationCanceledException from inner store even when caller token is not canceled
        var oceStore = new PlainRecordingStore
        {
            OnAppend = _ => throw new OperationCanceledException("internal timeout"),
            OnAppendBatch = _ => throw new OperationCanceledException("internal batch timeout")
        };
        await using (var resOce = new ResilientAuditStoreDecorator(oceStore, failOpenCfg))
        {
            Func<Task> singleOce = async () => await resOce.AppendAsync(CreateRecord());
            Func<Task> batchOce = async () => await resOce.AppendBatchAsync(new[] { CreateRecord() });
            await singleOce.Should().ThrowAsync<OperationCanceledException>();
            await batchOce.Should().ThrowAsync<OperationCanceledException>();
        }

        // 2. AppendBatchAsync bypasses BufferedAuditStoreDecorator when batch contains mandatory fail-closed record
        //    AND kills BufferedAuditStoreDecorator.AppendBypassingBufferAsync null/disposed guards
        var innerBypass = new PlainRecordingStore { AcceptNullRecordsSilently = true };
        var spyPipe = new CountingSensitivityPipeline();
        var buf = new BufferedAuditStoreDecorator(innerBypass, new BufferedAuditStoreOptions
        {
            FlushInterval = TimeSpan.FromMinutes(5),
            BatchSize = 100
        }, sensitivityPipeline: spyPipe);
        var resBypass = new ResilientAuditStoreDecorator(buf, failOpenCfg);

        var normalRec = CreateRecord();
        var breakGlassRec = CreateRecord(classification: AuditSecurityClassification.BreakGlass);
        await resBypass.AppendBatchAsync(new[] { normalRec, breakGlassRec });
        innerBypass.Appended.Should().HaveCount(2);

        // Null record inside mandatory batch hits AppendBypassingBufferAsync(null!)
        var noPipeBuf = new BufferedAuditStoreDecorator(innerBypass);
        var resNoPipe = new ResilientAuditStoreDecorator(noPipeBuf, failOpenCfg);
        Func<Task> nullInBypassBatch = async () => await resNoPipe.AppendBatchAsync(new[] { breakGlassRec, null! });
        await nullInBypassBatch.Should().ThrowAsync<ArgumentNullException>();
        await resNoPipe.DisposeAsync();

        // Mid-sanitize dispose during AppendBypassingBufferAsync
        var bypassStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bypassRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        spyPipe.Handler = async (r, ct) =>
        {
            bypassStarted.TrySetResult();
            await bypassRelease.Task.ConfigureAwait(false);
            return r;
        };
        var midBypassInner = new PlainRecordingStore();
        var midBypassBuf = new BufferedAuditStoreDecorator(midBypassInner, sensitivityPipeline: spyPipe);
        await using var midBypassRes = new ResilientAuditStoreDecorator(midBypassBuf, failOpenCfg);
        var midBypassTask = midBypassRes.AppendAsync(breakGlassRec).AsTask();
        await bypassStarted.Task;
        var midBypassDispose = midBypassBuf.DisposeAsync().AsTask();
        bypassRelease.SetResult();
        await midBypassDispose;
        await Assert.ThrowsAsync<ObjectDisposedException>(() => midBypassTask);
        midBypassInner.Appended.Should().BeEmpty();

        // Disposed before AppendBypassingBufferAsync
        spyPipe.Handler = null;
        int callsBeforeDisposed = spyPipe.CallCount;
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await midBypassRes.AppendAsync(breakGlassRec));
        spyPipe.CallCount.Should().Be(callsBeforeDisposed);
        await resBypass.DisposeAsync();

        // 3. Chain-head forwarding & plain fallback + Dispose()
        var headStore = new ChainHeadRecordingStore();
        headStore.Heads["t1"] = "res-head";
        headStore.TxHeads["t1"] = "res-tx-head";
        await using (var resHead = new ResilientAuditStoreDecorator(headStore, failOpenCfg))
        {
            (await resHead.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().Be("res-head");
            using var conn = new StubDbConnection();
            (await resHead.GetLatestIntegrityHashAsync(new TenantId("t1"), conn, null)).Should().Be("res-tx-head");
            headStore.QueryCallCount.Should().Be(0);
        }

        var plainStore = new PlainRecordingStore();
        await using (var resPlain = new ResilientAuditStoreDecorator(plainStore, failOpenCfg))
        {
            (await resPlain.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().BeNull();
            plainStore.Appended.Add(CreateRecord(tenantId: "t1", integrityHash: "res-plain-h1"));
            (await resPlain.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().Be("res-plain-h1");
        }

        var syncStore = new SyncOnlyStore();
        using (var resSync = new ResilientAuditStoreDecorator(syncStore, failOpenCfg))
        {
        }
        syncStore.SyncDisposeCount.Should().Be(1);

        // 4. Deferred single & batch write restrict file permissions on Windows
        var deferredCfg = new AuditConfiguration { DefaultFailureBehavior = AuditFailureBehavior.Deferred };
        var deferredRec = CreateRecord();
        var batchDeferredRec = CreateRecord();
        var batchMarker = batchDeferredRec.Id.ToString("D");
        var singleDeferredPath = Path.Combine(Path.GetTempPath(), $"audit-deferred-{deferredRec.Id:N}.json");
        var testStartedUtc = DateTime.UtcNow;
        string? myBatchPath = null;
        try
        {
            await using var deferredRes = new ResilientAuditStoreDecorator(new AlwaysThrowingAuditStore(), deferredCfg);
            await deferredRes.AppendAsync(deferredRec);
            await deferredRes.AppendBatchAsync(new[] { batchDeferredRec });

            foreach (var candidate in Directory.GetFiles(Path.GetTempPath(), "audit-deferred-batch-*.json"))
            {
                try
                {
                    if (File.GetCreationTimeUtc(candidate) < testStartedUtc.AddSeconds(-1))
                    {
                        continue;
                    }

                    if (File.ReadAllText(candidate).Contains(batchMarker, StringComparison.OrdinalIgnoreCase))
                    {
                        myBatchPath = candidate;
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Stale 0-ACE file from prior mutant runs or concurrent TFM cleanup
                }
            }

            File.Exists(singleDeferredPath).Should().BeTrue();
            myBatchPath.Should().NotBeNull();

            if (OperatingSystem.IsWindows())
            {
                AssertWindowsProtectedFileAcls(singleDeferredPath);
                AssertWindowsProtectedFileAcls(myBatchPath!);
            }
        }
        finally
        {
            if (File.Exists(singleDeferredPath))
            {
                File.Delete(singleDeferredPath);
            }
            if (myBatchPath is not null && File.Exists(myBatchPath))
            {
                File.Delete(myBatchPath);
            }
        }
    }

    // 11. SecurityAlertAuditStoreDecorator

    /// <summary>Kills TimeProvider, guards, empty batch short-circuit, chain-head forwarding, ticket summary, log severity, and OCE rethrow.</summary>
    [Fact]
    public async Task SecurityAlertAuditStoreDecorator_KillsRemainingMutants()
    {
        var fixedTime = new DateTimeOffset(2026, 1, 15, 8, 30, 0, TimeSpan.Zero);
        var fakeTime = new FakeTimeProvider(fixedTime);
        var alertLogger = new CapturingLogger<SecurityAlertAuditStoreDecorator>();
        var sink1 = new SpyAlertSink();
        var sink2 = new SpyAlertSink();

        var headStore = new ChainHeadRecordingStore();
        headStore.Heads["t1"] = "alert-head";

        await using (var dec = new SecurityAlertAuditStoreDecorator(headStore, new[] { sink1, sink2 }, fakeTime, alertLogger))
        {
            Func<Task> appendNull = async () => await dec.AppendAsync(null!);
            await appendNull.Should().ThrowAsync<ArgumentNullException>();

            Func<Task> txAppendNullConn = async () => await dec.AppendAsync(CreateRecord(), null!);
            await txAppendNullConn.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");

            await dec.AppendBatchAsync(Array.Empty<AuditRecord>());
            headStore.Appended.Should().BeEmpty();
            headStore.AppendBatchCallCount.Should().Be(0);

            (await dec.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().Be("alert-head");
            headStore.QueryCallCount.Should().Be(0);

            // TicketReference included in summary + Warning log level
            var imp = AuditImpersonation.ForSupportSession("op-1", "TICKET-999", "Support");
            var impRec = CreateRecord(impersonation: imp, classification: AuditSecurityClassification.PrivilegedControl);
            await dec.AppendAsync(impRec);

            sink1.Alerts.Should().ContainSingle(a => a.EmittedAt == fixedTime && a.Summary.Contains("TICKET-999"));
            alertLogger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("SECURITY AUDIT ALERT") && !e.Message.Contains("CRITICAL SECURITY"));

            // Critical alert logged at LogLevel.Critical
            var genesisRec = CreateRecord(classification: AuditSecurityClassification.Genesis);
            await dec.AppendAsync(genesisRec);
            alertLogger.Entries.Should().Contain(e => e.Level == LogLevel.Critical && e.Message.Contains("CRITICAL SECURITY AUDIT ALERT"));

            // OperationCanceledException when token is canceled propagates and stops subsequent sinks
            using var cts = new CancellationTokenSource();
            sink1.OnEmit = (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return ValueTask.CompletedTask;
            };
            int sink2CountBefore = sink2.Alerts.Count;
            Func<Task> canceledAlert = async () => await dec.AppendAsync(genesisRec, cts.Token);
            await canceledAlert.Should().ThrowAsync<OperationCanceledException>();
            sink2.Alerts.Count.Should().Be(sink2CountBefore);
        }

        // Plain store fallback for GetLatestIntegrityHashAsync
        var plainStore = new PlainRecordingStore();
        await using var plainAlertDec = new SecurityAlertAuditStoreDecorator(plainStore);
        (await plainAlertDec.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().BeNull();
        plainStore.Appended.Add(CreateRecord(tenantId: "t1", integrityHash: "alert-plain-h1"));
        (await plainAlertDec.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().Be("alert-plain-h1");
    }

    // 12. SensitivityAuditStoreDecorator

    /// <summary>Kills null guards, empty-batch short-circuit, chain-head forwarding, and Dispose/DisposeAsync mutants.</summary>
    [Fact]
    public async Task SensitivityAuditStoreDecorator_KillsGuardsForwardingAndDisposeMutants()
    {
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration());
        var spyPipe = new CountingSensitivityPipeline();
        var headStore = new ChainHeadRecordingStore();
        headStore.Heads["t1"] = "sens-head";
        headStore.TxHeads["t1"] = "sens-tx-head";

        await using (var spyDec = new SensitivityAuditStoreDecorator(new PlainRecordingStore(), spyPipe))
        {
            Func<Task> appendNull = async () => await spyDec.AppendAsync(null!);
            await appendNull.Should().ThrowAsync<ArgumentNullException>().WithParameterName("record");
            spyPipe.CallCount.Should().Be(0);
        }

        var dec = new SensitivityAuditStoreDecorator(headStore, pipeline);
        Func<Task> batchNull = async () => await dec.AppendBatchAsync(null!);
        Func<Task> queryNull = async () => await dec.QueryAsync(null!);
        await batchNull.Should().ThrowAsync<ArgumentNullException>();
        await queryNull.Should().ThrowAsync<ArgumentNullException>();

        await dec.AppendBatchAsync(Array.Empty<AuditRecord>());
        headStore.Appended.Should().BeEmpty();
        headStore.AppendBatchCallCount.Should().Be(0);

        await dec.AppendBatchAsync(new[] { CreateRecord(changes: new[] { new AuditChange("Password", "a", "b") }) });
        headStore.Appended.Should().ContainSingle();
        headStore.Appended[0].Changes.Should().BeNull();

        (await dec.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().Be("sens-head");
        using (var conn = new StubDbConnection())
        {
            (await dec.GetLatestIntegrityHashAsync(new TenantId("t1"), conn, null)).Should().Be("sens-tx-head");
        }
        headStore.QueryCallCount.Should().Be(0);

        await dec.DisposeAsync();
        headStore.AsyncDisposeCount.Should().Be(1);
        dec.Dispose();
        headStore.SyncDisposeCount.Should().Be(1);

        // Plain store fallback for GetLatestIntegrityHashAsync & sync-only DisposeAsync fallback
        var plainStore = new PlainRecordingStore();
        await using (var plainDec = new SensitivityAuditStoreDecorator(plainStore, pipeline))
        {
            (await plainDec.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().BeNull();
            plainStore.Appended.Add(CreateRecord(tenantId: "t1", integrityHash: "sens-plain-h1"));
            (await plainDec.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().Be("sens-plain-h1");
        }

        var syncOnly = new SyncOnlyStore();
        var syncDec = new SensitivityAuditStoreDecorator(syncOnly, pipeline);
        await syncDec.DisposeAsync();
        syncOnly.SyncDisposeCount.Should().Be(1);
    }

    // 13. KeyedSemaphoreSlim

    /// <summary>Kills null guard, Dispose clearing active locks, and canceled-wait eviction mutants.</summary>
    [Fact]
    public async Task KeyedSemaphoreSlim_KillsGuardDisposeAndCanceledEvictionMutants()
    {
        using var keyed = new KeyedSemaphoreSlim();

        Func<Task> nullKey = async () => await keyed.LockAsync(null!);
        await nullKey.Should().ThrowAsync<ArgumentNullException>();

        // Pre-canceled wait on an uncontested key must evict & dispose the entry so ActiveLockCount == 0 and key remains reusable
        using var canceledCts = new CancellationTokenSource();
        canceledCts.Cancel();
        Func<Task> canceledWait = async () => await keyed.LockAsync("k1", canceledCts.Token);
        await canceledWait.Should().ThrowAsync<OperationCanceledException>();
        keyed.ActiveLockCount.Should().Be(0);

        // Key remains usable after failed wait
        var held = await keyed.LockAsync("k1");
        keyed.ActiveLockCount.Should().Be(1);

        // Disposing KeyedSemaphoreSlim while lock is held clears _semaphores and rejects new acquisitions
        keyed.Dispose();
        keyed.ActiveLockCount.Should().Be(0);
        held.Dispose();

        Func<Task> afterDispose = async () => await keyed.LockAsync("k1");
        await afterDispose.Should().ThrowAsync<ObjectDisposedException>();

        Func<Task> nullAfterDispose = async () => await keyed.LockAsync(null!);
        await nullAfterDispose.Should().ThrowAsync<ArgumentNullException>().WithParameterName("key");
    }
}
