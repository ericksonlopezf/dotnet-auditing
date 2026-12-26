// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Azure;
using Azure.Security.KeyVault.Secrets;
using EricksonLopez.Auditing.AzureKeyVault;
using EricksonLopez.Auditing.Outbox;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Threading;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class MutationKillersWave3Tests
{
    private static string ComputeSha256Hex(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;
        public FakeTimeProvider(DateTimeOffset initialUtc) => _utcNow = initialUtc;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class AsyncPageableFromArray<T> : AsyncPageable<T> where T : notnull
    {
        private readonly T[] _items;
        public AsyncPageableFromArray(params T[] items) => _items = items;

        public override async IAsyncEnumerable<Page<T>> AsPages(string? continuationToken = null, int? pageSizeHint = null)
        {
            await Task.CompletedTask;
            if (_items.Length > 0)
            {
                yield return Page<T>.FromValues(_items, continuationToken: null, Substitute.For<Response>());
            }
        }
    }

    // 1. AzureKeyVault Mutation Killers

    [Fact]
    public async Task AzureKeyVaultCryptoKeyProvider_MutationKillers_GuardsTtlTags404RacePurgeAndDispose()
    {
        // Null/negative constructor guards
        Action nullUri = () => _ = new AzureKeyVaultCryptoKeyProvider((Uri)null!);
        nullUri.Should().Throw<ArgumentNullException>();
        Action nullClient = () => _ = new AzureKeyVaultCryptoKeyProvider((SecretClient)null!);
        nullClient.Should().Throw<ArgumentNullException>();
        Action negCache = () => _ = new AzureKeyVaultCryptoKeyProvider(Substitute.For<SecretClient>(), TimeProvider.System, TimeSpan.FromSeconds(-1));
        negCache.Should().Throw<ArgumentOutOfRangeException>();

        // Valid URI ctor compiles & constructs
        using var uriProvider = new AzureKeyVaultCryptoKeyProvider(new Uri("https://example.vault.azure.net/"));

        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        using var provider = new AzureKeyVaultCryptoKeyProvider(secretClient, clock, TimeSpan.FromMinutes(2));

        // Scoped guards
        Func<Task> badTenantGet = () => provider.GetEncryptionKeyAsync(default, "subj").AsTask();
        await badTenantGet.Should().ThrowAsync<ArgumentException>().WithMessage("*TenantId cannot be default or whitespace.*");
        Func<Task> badSubjGet = () => provider.GetEncryptionKeyAsync(new TenantId("t1"), " ").AsTask();
        await badSubjGet.Should().ThrowAsync<ArgumentException>();
        Func<Task> badTenantShred = () => provider.ShredKeyAsync(default, "subj").AsTask();
        await badTenantShred.Should().ThrowAsync<ArgumentException>().WithMessage("*TenantId cannot be default or whitespace.*");
        Func<Task> badSubjShred = () => provider.ShredKeyAsync(new TenantId("t1"), " ").AsTask();
        await badSubjShred.Should().ThrowAsync<ArgumentException>();

        // Cache TTL hit before expiration & refresh after expiration
        var scopedTtl = AesGcmAuditFieldEncryptor.FormatScopedSubjectId("t-ttl", "s-ttl");
        var secretTtl = "audit-crypto-" + ComputeSha256Hex(scopedTtl);
        var keyV1 = RandomNumberGenerator.GetBytes(32);
        var keyV2 = RandomNumberGenerator.GetBytes(32);
        int callCount = 0;
        secretClient.GetSecretAsync(secretTtl, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var k = Interlocked.Increment(ref callCount) == 1 ? keyV1 : keyV2;
                return Task.FromResult(Response.FromValue(new KeyVaultSecret(secretTtl, Convert.ToBase64String(k)), response));
            });

        (await provider.GetEncryptionKeyAsync(new TenantId("t-ttl"), "s-ttl")).Should().Equal(keyV1);
        clock.Advance(TimeSpan.FromMinutes(1));
        (await provider.GetEncryptionKeyAsync(new TenantId("t-ttl"), "s-ttl")).Should().Equal(keyV1); // Cache hit
        clock.Advance(TimeSpan.FromMinutes(2));
        (await provider.GetEncryptionKeyAsync(new TenantId("t-ttl"), "s-ttl")).Should().Equal(keyV2); // Expired -> fetched v2

        // Secret tagged with audit-shredded = true triggers AuditKeyShreddedException
        var scopedTag = AesGcmAuditFieldEncryptor.FormatScopedSubjectId("t-tag", "s-tag");
        var secretTag = "audit-crypto-" + ComputeSha256Hex(scopedTag);
        var taggedProps = SecretModelFactory.SecretProperties(name: secretTag);
        taggedProps.Tags["audit-shredded"] = "TRUE";
        var taggedSecret = SecretModelFactory.KeyVaultSecret(taggedProps, Convert.ToBase64String(keyV1));
        secretClient.GetSecretAsync(secretTag, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(taggedSecret, response)));

        Func<Task> fetchTagged = () => provider.GetEncryptionKeyAsync(new TenantId("t-tag"), "s-tag").AsTask();
        await fetchTagged.Should().ThrowAsync<AuditKeyShreddedException>();

        // 404 creation race -> ResolveCanonicalCreatedKeyAsync picks earliest enabled version
        var scopedRace = AesGcmAuditFieldEncryptor.FormatScopedSubjectId("t-race", "s-race");
        var secretRace = "audit-crypto-" + ComputeSha256Hex(scopedRace);
        var canonicalKey = RandomNumberGenerator.GetBytes(32);
        secretClient.GetSecretAsync(secretRace, null, Arg.Any<CancellationToken>())
            .Returns<Task<Response<KeyVaultSecret>>>(_ => throw new RequestFailedException(404, "Not found"));
        secretClient.GetDeletedSecretAsync(secretRace, Arg.Any<CancellationToken>())
            .Returns<Task<Response<DeletedSecret>>>(_ => throw new RequestFailedException(404, "Not deleted"));
        secretClient.SetSecretAsync(secretRace, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(Response.FromValue(new KeyVaultSecret(secretRace, ci.ArgAt<string>(1)), response)));

        var pDisabled = SecretModelFactory.SecretProperties(name: secretRace, version: "v0", createdOn: clock.GetUtcNow().AddSeconds(-30));
        pDisabled.Enabled = false;
        var pEarliest = SecretModelFactory.SecretProperties(name: secretRace, version: "v1", createdOn: clock.GetUtcNow().AddSeconds(-10));
        pEarliest.Enabled = true;
        var pLater = SecretModelFactory.SecretProperties(name: secretRace, version: "v2", createdOn: clock.GetUtcNow());
        pLater.Enabled = true;
        secretClient.GetPropertiesOfSecretVersionsAsync(secretRace, Arg.Any<CancellationToken>())
            .Returns(new AsyncPageableFromArray<SecretProperties>(pDisabled, pLater, pEarliest));
        secretClient.GetSecretAsync(secretRace, "v1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(new KeyVaultSecret(secretRace, Convert.ToBase64String(canonicalKey)), response)));

        var resolvedRaceKey = await provider.GetEncryptionKeyAsync(new TenantId("t-race"), "s-race");
        resolvedRaceKey.Should().Equal(canonicalKey);

        // ShredKeyAsync purge Forbidden (403) + 404 on already-deleted secret
        var deleteOp = new StubDeleteSecretOperation(SecretModelFactory.DeletedSecret(new SecretProperties(secretTtl)), response);
        secretClient.StartDeleteSecretAsync(secretTtl, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeleteSecretOperation>(deleteOp));
        secretClient.PurgeDeletedSecretAsync(secretTtl, Arg.Any<CancellationToken>())
            .Returns<Task<Response>>(_ => throw new RequestFailedException(403, "Purge protection"));
        await provider.ShredKeyAsync(new TenantId("t-ttl"), "s-ttl");

        // Second shred hits 404 cleanly
        secretClient.StartDeleteSecretAsync(secretTag, Arg.Any<CancellationToken>())
            .Returns<Task<DeleteSecretOperation>>(_ => throw new RequestFailedException(404, "Already deleted"));
        await provider.ShredKeyAsync(new TenantId("t-tag"), "s-tag");

        // Dispose idempotent + rejects subsequent calls
        provider.Dispose();
        provider.Dispose();
        Func<Task> afterDispose = () => provider.GetEncryptionKeyAsync(new TenantId("t-race"), "s-race").AsTask();
        await afterDispose.Should().ThrowAsync<ObjectDisposedException>();
        Func<Task> afterDisposeShred = () => provider.ShredKeyAsync(new TenantId("t-race"), "s-race").AsTask();
        await afterDisposeShred.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task AzureKeyVaultCryptoKeyProvider_SubjectGates_EvictOnReleaseAndCancel_AndSurviveConcurrentDispose()
    {
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        using var provider = new AzureKeyVaultCryptoKeyProvider(secretClient, TimeProvider.System, TimeSpan.Zero);

        var gatesField = typeof(AzureKeyVaultCryptoKeyProvider).GetField(
            "_subjectGates",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var gatesDict = (System.Collections.IDictionary)gatesField.GetValue(provider)!;

        // 1. Sequential lookups across distinct subjects evict gate entries immediately on release
        foreach (var subj in new[] { "s-a", "s-b", "s-c" })
        {
            var scoped = AesGcmAuditFieldEncryptor.FormatScopedSubjectId("t-evict", subj);
            var secretName = "audit-crypto-" + ComputeSha256Hex(scoped);
            var key = RandomNumberGenerator.GetBytes(32);
            secretClient.GetSecretAsync(secretName, null, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Response.FromValue(new KeyVaultSecret(secretName, Convert.ToBase64String(key)), response)));
            (await provider.GetEncryptionKeyAsync(new TenantId("t-evict"), subj)).Should().Equal(key);
        }
        gatesDict.Count.Should().Be(0);

        // 2. Cancelled WaitAsync while another caller holds the same subject gate does not leak entries
        var cancelScoped = AesGcmAuditFieldEncryptor.FormatScopedSubjectId("t-cancel", "s-cancel");
        var cancelSecret = "audit-crypto-" + ComputeSha256Hex(cancelScoped);
        var holderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource<Response<KeyVaultSecret>>(TaskCreationOptions.RunContinuationsAsynchronously);
        secretClient.GetSecretAsync(cancelSecret, null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                holderEntered.TrySetResult();
                return releaseHolder.Task;
            });

        var holderTask = provider.GetEncryptionKeyAsync(new TenantId("t-cancel"), "s-cancel").AsTask();
        await holderEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        gatesDict.Count.Should().Be(1);

        using var cts = new CancellationTokenSource();
        var waiterTask = provider.GetEncryptionKeyAsync(new TenantId("t-cancel"), "s-cancel", cts.Token).AsTask();
        cts.Cancel();
        Func<Task> cancelledWait = () => waiterTask;
        await cancelledWait.Should().ThrowAsync<OperationCanceledException>();

        var cancelKey = RandomNumberGenerator.GetBytes(32);
        releaseHolder.SetResult(Response.FromValue(new KeyVaultSecret(cancelSecret, Convert.ToBase64String(cancelKey)), response));
        (await holderTask).Should().Equal(cancelKey);
        gatesDict.Count.Should().Be(0);

        // 3. Concurrent Dispose() while holder is inside the gate must not cause ObjectDisposedException on release
        var dispScoped = AesGcmAuditFieldEncryptor.FormatScopedSubjectId("t-disp", "s-disp");
        var dispSecret = "audit-crypto-" + ComputeSha256Hex(dispScoped);
        var dispEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispRelease = new TaskCompletionSource<Response<KeyVaultSecret>>(TaskCreationOptions.RunContinuationsAsynchronously);
        secretClient.GetSecretAsync(dispSecret, null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                dispEntered.TrySetResult();
                return dispRelease.Task;
            });

        var inFlightTask = provider.GetEncryptionKeyAsync(new TenantId("t-disp"), "s-disp").AsTask();
        await dispEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        provider.Dispose();
        gatesDict.Count.Should().Be(0);

        var dispKey = RandomNumberGenerator.GetBytes(32);
        dispRelease.SetResult(Response.FromValue(new KeyVaultSecret(dispSecret, Convert.ToBase64String(dispKey)), response));
        (await inFlightTask).Should().Equal(dispKey);
        gatesDict.Count.Should().Be(0);
    }

    [Fact]
    public async Task AzureKeyVaultIntegrityProvider_MutationKillers_CacheTtlPreloadInvalidateVersionAndDispose()
    {
        Action negCache = () => _ = new AzureKeyVaultIntegrityProvider(Substitute.For<SecretClient>(), TimeProvider.System, TimeSpan.FromSeconds(-1));
        negCache.Should().Throw<ArgumentOutOfRangeException>();

        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        using var provider = new AzureKeyVaultIntegrityProvider(secretClient, clock, TimeSpan.FromMinutes(2));

        var hexDefault = "audit-key-" + ComputeSha256Hex("default");
        var keyDef1 = RandomNumberGenerator.GetBytes(32);
        var keyDef2 = RandomNumberGenerator.GetBytes(32);
        var keyV1 = RandomNumberGenerator.GetBytes(32);

        int asyncCalls = 0;
        secretClient.GetSecretAsync(hexDefault, null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int n = Interlocked.Increment(ref asyncCalls);
                var k = n == 1 ? keyDef1 : keyDef2;
                var ver = n == 1 ? "ver-1" : "ver-2";
                var props = SecretModelFactory.SecretProperties(name: hexDefault, version: ver);
                return Task.FromResult(Response.FromValue(SecretModelFactory.KeyVaultSecret(props, Convert.ToBase64String(k)), response));
            });

        int syncCalls = 0;
        secretClient.GetSecret(hexDefault)
            .Returns(_ =>
            {
                int n = Interlocked.Increment(ref syncCalls);
                var k = n == 1 ? keyDef1 : keyDef2;
                var ver = n == 1 ? "ver-1" : "ver-2";
                var props = SecretModelFactory.SecretProperties(name: hexDefault, version: ver);
                return Response.FromValue(SecretModelFactory.KeyVaultSecret(props, Convert.ToBase64String(k)), response);
            });

        secretClient.GetSecret(hexDefault, "ver-old")
            .Returns(Response.FromValue(new KeyVaultSecret(hexDefault, Convert.ToBase64String(keyV1)), response));
        secretClient.GetSecretAsync(hexDefault, "ver-old-async", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(new KeyVaultSecret(hexDefault, Convert.ToBase64String(keyV1)), response)));

        // Preload async + cache hit within TTL
        await provider.PreloadKeyAsync(default);
        (await provider.GetCurrentKeyAsync(default)).ToArray().Should().Equal(keyDef1);
        provider.GetCurrentKey(default).ToArray().Should().Equal(keyDef1);
        provider.GetCurrentKeyId(default).Should().Be("ver-1");
        asyncCalls.Should().Be(1);
        syncCalls.Should().Be(0);

        // InvalidateCache forces refresh
        provider.InvalidateCache(default);
        (await provider.GetCurrentKeyAsync(default)).ToArray().Should().Equal(keyDef2);
        asyncCalls.Should().Be(2);

        // Sync GetCurrentKeyId cache miss path & TTL expiration
        clock.Advance(TimeSpan.FromMinutes(3));
        provider.GetCurrentKeyId(default).Should().Be("ver-1");
        syncCalls.Should().Be(1);

        // Null/whitespace keyId delegates to current key (hitting valid cache populated by sync GetCurrentKey)
        provider.GetKey(default, null).ToArray().Should().Equal(keyDef1);
        (await provider.GetKeyAsync(default, " ")).ToArray().Should().Equal(keyDef1);

        provider.GetKey(default, "ver-old").ToArray().Should().Equal(keyV1);
        provider.GetKey(default, "ver-old").ToArray().Should().Equal(keyV1);
        secretClient.Received(1).GetSecret(hexDefault, "ver-old");

        (await provider.GetKeyAsync(default, "ver-old-async")).ToArray().Should().Equal(keyV1);
        (await provider.GetKeyAsync(default, "ver-old-async")).ToArray().Should().Equal(keyV1);
        await secretClient.Received(1).GetSecretAsync(hexDefault, "ver-old-async", Arg.Any<CancellationToken>());

        // Dispose idempotent
        provider.Dispose();
        provider.Dispose();
    }

    // 2. Outbox Mutation Killers

    [Fact]
    public async Task Outbox_MutationKillers_StoreProcessorExtensionsAndBatchIdempotency()
    {
        // InMemoryOutboxMessageStore guards & ordering & MarkFailedAsync
        var msgStore = new InMemoryOutboxMessageStore();
        Func<Task> badEventType = () => msgStore.AppendMessageAsync(" ", "{}").AsTask();
        await badEventType.Should().ThrowAsync<ArgumentException>();
        Func<Task> badPayload = () => msgStore.AppendMessageAsync("Evt", " ").AsTask();
        await badPayload.Should().ThrowAsync<ArgumentException>();
        Func<Task> badBatchSize = () => msgStore.FetchPendingAsync(0).AsTask();
        await badBatchSize.Should().ThrowAsync<ArgumentOutOfRangeException>();

        await msgStore.AppendMessageAsync("E1", "{}");
        var pending = await msgStore.FetchPendingAsync(10);
        await msgStore.MarkFailedAsync(pending[0].Id, "err-1");
        await msgStore.MarkFailedAsync(pending[0].Id, "err-2");
        await msgStore.MarkFailedAsync(Guid.NewGuid(), "missing");
        var updatedPending = await msgStore.FetchPendingAsync(10);
        updatedPending[0].RetryCount.Should().Be(2);
        updatedPending[0].LastError.Should().Be("err-2");

        // OutboxAuditStore batch, reader fallback, InvalidateTenantChainHead, and no-reader NotSupported
        var noReaderOutbox = new OutboxAuditStore(msgStore);
        Func<Task> queryNoReader = () => noReaderOutbox.QueryAsync(new AuditQuery { TenantId = "t1" }).AsTask();
        await queryNoReader.Should().ThrowAsync<NotSupportedException>();
        Func<Task> batchNull = () => noReaderOutbox.AppendBatchAsync(null!).AsTask();
        await batchNull.Should().ThrowAsync<ArgumentNullException>();

        var backing = new InMemoryAuditStore();
        var r1 = AuditRecordBuilder.Create().WithTenant("t-ob").Build() with { IntegrityHash = "h1" };
        var r2 = AuditRecordBuilder.Create().WithTenant("t-ob").Build() with { IntegrityHash = "h2" };
        await backing.AppendAsync(r1);

        var outboxWithReader = new OutboxAuditStore(msgStore, backing);
        (await outboxWithReader.QueryAsync(new AuditQuery { TenantId = "t-ob" })).Records.Should().ContainSingle();
        (await outboxWithReader.GetLatestIntegrityHashAsync(new TenantId("t-ob"))).Should().Be("h1");
        await outboxWithReader.AppendBatchAsync(new[] { r2 });
        (await outboxWithReader.GetLatestIntegrityHashAsync(new TenantId("t-ob"))).Should().Be("h2");
        outboxWithReader.InvalidateTenantChainHead(new TenantId("t-ob"));
        (await outboxWithReader.GetLatestIntegrityHashAsync(new TenantId("t-ob"))).Should().Be("h1");

        // OutboxBackgroundProcessor batch events + ambiguous commit recovery + reader-cast + cancellation + double dispose
        Action badProcBatch = () => _ = new OutboxBackgroundProcessor(msgStore, backing, batchSize: 0);
        badProcBatch.Should().Throw<ArgumentOutOfRangeException>();

        var relayMsgStore = new InMemoryOutboxMessageStore();
        var ambiguousWriter = new AmbiguousWriterAndReaderStore(backing);
        var rBatch1 = AuditRecordBuilder.Create().WithTenant("t-ob-b").Build();
        var rBatch2 = AuditRecordBuilder.Create().WithTenant("t-ob-b").Build();
        await backing.AppendAsync(rBatch1); // Pre-existing in store

        var capture = new CapturingOutboxMsgService();
        var serializerOutbox = new OutboxAuditStore(capture);
        await serializerOutbox.AppendBatchAsync(new[] { rBatch1, rBatch2 });
        await serializerOutbox.AppendBatchAsync(Array.Empty<AuditRecord>());

        await relayMsgStore.AppendMessageAsync("AuditRecordBatchCreated", capture.Messages[0].Payload);
        await relayMsgStore.AppendMessageAsync("AuditRecordBatchCreated", "[]");

        // Processor infers _reader from targetWriter when reader parameter is omitted
        await using var processor = new OutboxBackgroundProcessor(relayMsgStore, ambiguousWriter, batchSize: 10);
        ambiguousWriter.ThrowAfterSingleAppend = true;
        ambiguousWriter.ThrowAfterBatchAppend = true;
        var batchProcessed = await processor.ProcessPendingBatchAsync();
        batchProcessed.Should().Be(2);
        backing.ForTenant("t-ob-b").Should().HaveCount(2);

        // Single record ambiguous commit succeeds via IsPersistedInStoreAsync fallback
        var rSingle = AuditRecordBuilder.Create().WithTenant("t-ob-b").Build();
        await serializerOutbox.AppendAsync(rSingle);
        await relayMsgStore.AppendMessageAsync("AuditRecordCreated", capture.Messages[^1].Payload);
        await processor.ProcessPendingBatchAsync();
        backing.ForTenant("t-ob-b").Should().HaveCount(3);

        // Start/Stop/Dispose idempotency
        processor.Start();
        await processor.StopAsync();
        await processor.DisposeAsync();
        await processor.DisposeAsync();
        processor.Dispose();

        // OutboxAuditExtensions fallback when mock IAuditBuilder.UseStore returns null
        var mockBuilder = new NullReturningAuditBuilder();
        mockBuilder.Services.AddSingleton<IOutboxMessageService>(relayMsgStore);
        mockBuilder.UseOutbox().Should().BeSameAs(mockBuilder);
        mockBuilder.Services.Should().Contain(d => d.ServiceType == typeof(IAuditStore) && d.ImplementationType == typeof(OutboxAuditStore));
        mockBuilder.Services.Should().Contain(d => d.ServiceType == typeof(IAuditRecordWriter));
    }

    // 3. Core Mutation Killers

    [Fact]
    public async Task Core_MutationKillers_ComparerLoggerScopeSemaphoreSensitivityDecoratorsAndBuilderHelper()
    {
        // AuditFieldComparer all 4 branches
        AuditFieldComparer.AreDifferent(null, null).Should().BeFalse();
        AuditFieldComparer.AreDifferent(null, "a").Should().BeTrue();
        AuditFieldComparer.AreDifferent("a", null).Should().BeTrue();
        AuditFieldComparer.AreDifferent("a", "a").Should().BeFalse();
        AuditFieldComparer.AreDifferent("a", "b").Should().BeTrue();

        // AuditLogger<T> all merge/enricher/time/scope branches
        var backing = new InMemoryAuditStore();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 14, 0, 0, TimeSpan.Zero));
        var enricher = new TagEnricher();
        var baseCtx = new AuditContext("t-ctx", "CtxSource", "c1", "k1", Metadata: new Dictionary<string, string> { ["CtxKey"] = "ctx-val" })
        {
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-ctx",
        };
        var logger = new AuditLogger<MutationKillersWave3Tests>(
            backing,
            new FixedActorProvider(),
            new FixedContextProvider(baseCtx),
            new[] { enricher },
            clock);

        using (var scope = AuditScope.Begin()
            .WithTenant("t-scope")
            .WithCorrelationId("c-scope")
            .WithCausationId("k-scope")
            .WithMetadata("ScopeKey", "scope-val")
            .WithMetadata("Source", "MetaSource")
            .WithOrganizationId("org-scope")
            .WithImpersonation(AuditImpersonation.ForSupportSession("sup-log", "TKT-2", "Check")))
        {
            await logger.LogAsync(AuditAction.Read, new AuditResource("Doc", "d1"), AuditOutcome.Success);
        }

        // Also logger without context provider + no scope ("Unknown" source)
        var minimalLogger = new AuditLogger<MutationKillersWave3Tests>(backing, new FixedActorProvider(), null);
        await minimalLogger.LogAsync(AuditAction.Create, new AuditResource("Doc", "d2"), AuditOutcome.Success);

        var logged = backing.ForTenant("t-scope").Single();
        logged.Context.Metadata.Should().ContainKeys("ScopeKey", "CtxKey");
        logged.Context.OrganizationId.Should().Be("org-scope");
        logged.SecurityClassification.Should().Be(AuditSecurityClassification.PrivilegedControl);
        backing.ForTenant(AuditContext.SystemTenantId).Single().Context.Source.Should().Be("Unknown");

        // AesGcmAuditFieldEncryptor & InMemoryCryptoKeyProvider edge cases
        var inMemKeys = new InMemoryCryptoKeyProvider();
        var aes = new AesGcmAuditFieldEncryptor(inMemKeys);
        var rid = Guid.NewGuid();
        var encEmptyFixed = await aes.EncryptAsync(string.Empty, "t-aes", "u-aes", rid, "Bio");
        (await aes.DecryptAsync(encEmptyFixed, "t-aes", "u-aes", rid, "Bio")).Should().BeEmpty();
        Func<Task> wrongIdEmptyDecrypt = () => aes.DecryptAsync(encEmptyFixed, "t-aes", "u-aes", Guid.Empty, "Bio").AsTask();
        await wrongIdEmptyDecrypt.Should().ThrowAsync<CryptographicException>();

        var badKeyAes = new AesGcmAuditFieldEncryptor(new BadLengthKeyProvider());
        Func<Task> badLenEncrypt = () => badKeyAes.EncryptAsync("hello", "s1").AsTask();
        await badLenEncrypt.Should().ThrowAsync<CryptographicException>().WithMessage("*must be exactly 32 bytes (256 bits).*");
        Func<Task> badLenDecrypt = () => badKeyAes.DecryptAsync(encEmptyFixed, "s1").AsTask();
        await badLenDecrypt.Should().ThrowAsync<CryptographicException>();

        Func<Task> shortCipher = () => aes.DecryptAsync("ENC:v1:" + Convert.ToBase64String(new byte[10]), "s1").AsTask();
        await shortCipher.Should().ThrowAsync<CryptographicException>().WithMessage("*Encrypted field envelope is truncated or invalid.*");

        // SensitivityAuditStoreDecorator all methods (sync/async/transactional/fallback/dispose)
        var sensConfig = new AuditConfiguration();
        sensConfig.EncryptedFields.Add("Email");
        var sensPipe = new AuditSensitivityPipeline(sensConfig, inMemKeys, aes);
        var sensDec = new SensitivityAuditStoreDecorator(backing, sensPipe);
        await sensDec.AppendBatchAsync(Array.Empty<AuditRecord>());
        await sensDec.AppendBatchAsync(new[] { AuditRecordBuilder.Create().WithTenant("t-sens-dec").WithChanges(new[] { new AuditChange("Email", "a@b.c", "d@e.f") }).Build() });
        (await sensDec.GetLatestIntegrityHashAsync(new TenantId("t-sens-dec"))).Should().BeNull();
        sensDec.Dispose();
        await sensDec.DisposeAsync();

        // BufferedAuditStoreOptions bad key + DecryptDeadLetterBatch corrupt inputs
        var badKeyOpts = new BufferedAuditStoreOptions();
        Action shortDlqKey = () => badKeyOpts.DeadLetterEncryptionKey = new byte[31];
        shortDlqKey.Should().Throw<ArgumentException>().WithMessage("*32 bytes*");
        Action shortDecrypt = () => BufferedAuditStoreDecorator.DecryptDeadLetterBatch(new byte[10], new byte[32]);
        shortDecrypt.Should().Throw<CryptographicException>();
        Action badVersionDecrypt = () => BufferedAuditStoreDecorator.DecryptDeadLetterBatch(new byte[64], new byte[32]);
        badVersionDecrypt.Should().Throw<CryptographicException>().WithMessage("*Unsupported Dead-Letter Queue payload version*");

        // SecurityAlertAuditStoreDecorator Denied+SecuritySensitive vs Denied+Standard, Bootstrap, and Dispose
        var alertSink = new ListAlertSink();
        var secDec = new SecurityAlertAuditStoreDecorator(backing, new[] { alertSink });
        var deniedStd = AuditRecordBuilder.Create().WithTenant("t-sec").WithOutcome(AuditOutcome.Denied).Build();
        var deniedSens = deniedStd with { SecurityClassification = AuditSecurityClassification.SecuritySensitive };
        var bootstrapRec = AuditRecordBuilder.Create().WithTenant("t-sec").WithExecutionPlane(AuditExecutionPlane.Bootstrap).Build();
        await secDec.AppendAsync(deniedStd);
        alertSink.Alerts.Should().BeEmpty();
        await secDec.AppendAsync(deniedSens);
        alertSink.Alerts.Should().ContainSingle(a => a.AlertCode == SecurityAlertAuditStoreDecorator.SecurityAccessDeniedAlertCode);
        await secDec.AppendAsync(bootstrapRec);
        alertSink.Alerts.Should().Contain(a => a.AlertCode == SecurityAlertAuditStoreDecorator.BootstrapPlaneAlertCode);
        secDec.Dispose();
        await secDec.DisposeAsync();

        // KeyedSemaphoreSlim contention eviction & cleanup
        using var keyedSem = new KeyedSemaphoreSlim();
        using (await keyedSem.LockAsync("k-evict")) { }
        using (await keyedSem.LockAsync("k-evict")) { }

        // AuditBuilderHelper manual pre-decorated types coverage
        var manualServices = new ServiceCollection();
        var manualBuilder = manualServices.AddAuditing(c => c.EnableIntegrityChain = true);
        manualServices.AddSingleton<IAuditIntegrityProvider>(new TestAuditIntegrityProvider());
        manualServices.AddSingleton<IAuditHashAlgorithm, HmacSha256AuditHashAlgorithm>();
        manualServices.AddSingleton<HmacAuditIntegrityService>();
        manualServices.AddSingleton<IAuditStore, IntegrityAuditStoreDecorator>();
        manualBuilder.ApplyDecorators();
        manualServices.Should().Contain(d => d.ServiceType == typeof(IAuditStore));
    }

    private sealed class CapturingOutboxMsgService : IOutboxMessageService
    {
        public List<(string EventType, string Payload)> Messages { get; } = new();
        public ValueTask AppendMessageAsync(string eventType, string payload, CancellationToken cancellationToken = default)
        {
            Messages.Add((eventType, payload));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AmbiguousWriterAndReaderStore : IAuditStore
    {
        private readonly InMemoryAuditStore _inner;
        public bool ThrowAfterSingleAppend { get; set; }
        public bool ThrowAfterBatchAppend { get; set; }

        public AmbiguousWriterAndReaderStore(InMemoryAuditStore inner) => _inner = inner;

        public async ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            await _inner.AppendAsync(record, cancellationToken).ConfigureAwait(false);
            if (ThrowAfterSingleAppend)
            {
                ThrowAfterSingleAppend = false;
                throw new IOException("Simulated network drop after commit");
            }
        }

        public async ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            await _inner.AppendBatchAsync(records, cancellationToken).ConfigureAwait(false);
            if (ThrowAfterBatchAppend)
            {
                ThrowAfterBatchAppend = false;
                throw new IOException("Simulated batch drop after commit");
            }
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
            => _inner.QueryAsync(query, cancellationToken);
    }

    private sealed class NullReturningAuditBuilder : IAuditBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();
        public IAuditBuilder UseActorProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
            where TProvider : class, IAuditActorProvider => this;
        public IAuditBuilder EnableIntegrityChain() => this;
        public IAuditBuilder UseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
            where TStore : class, IAuditStore => null!;
    }

    private sealed class FixedActorProvider : IAuditActorProvider
    {
        public AuditActor GetCurrentActor() => new(AuditActorType.User, "u-fixed", "Fixed");
    }

    private sealed class FixedContextProvider : IAuditContextProvider
    {
        private readonly AuditContext _ctx;
        public FixedContextProvider(AuditContext ctx) => _ctx = ctx;
        public AuditContext GetCurrentContext() => _ctx;
    }

    private sealed class TagEnricher : IAuditEnricher
    {
        public ValueTask<AuditRecord> EnrichAsync(AuditRecord record, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(record with { ErrorCode = "ENRICHED" });
    }

    private sealed class BadLengthKeyProvider : IAuditCryptoKeyProvider
    {
        public ValueTask<byte[]> GetEncryptionKeyAsync(string subjectId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new byte[16]);

        public ValueTask ShredKeyAsync(string subjectId, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;
    }

    private sealed class ListAlertSink : IAuditSecurityAlertSink
    {
        public List<AuditSecurityAlert> Alerts { get; } = new();
        public ValueTask EmitAlertAsync(AuditSecurityAlert alert, CancellationToken cancellationToken = default)
        {
            Alerts.Add(alert);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubDeleteSecretOperation : DeleteSecretOperation
    {
        private readonly DeletedSecret _value;
        private readonly Response _response;

        public StubDeleteSecretOperation(DeletedSecret value, Response response)
        {
            _value = value;
            _response = response;
        }

        public override string Id => "stub-op";
        public override DeletedSecret Value => _value;
        public override bool HasCompleted => true;
        public override bool HasValue => true;
        public override Response GetRawResponse() => _response;
        public override Response UpdateStatus(CancellationToken cancellationToken = default) => _response;
        public override ValueTask<Response> UpdateStatusAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(_response);
        public override ValueTask<Response<DeletedSecret>> WaitForCompletionAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Response.FromValue(_value, _response));
        public override ValueTask<Response<DeletedSecret>> WaitForCompletionAsync(TimeSpan pollingInterval, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(Response.FromValue(_value, _response));
    }
}
