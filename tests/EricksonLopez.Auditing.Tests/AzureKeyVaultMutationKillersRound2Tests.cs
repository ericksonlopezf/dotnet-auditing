// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Azure;
using Azure.Security.KeyVault.Secrets;
using EricksonLopez.Auditing.AzureKeyVault;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class AzureKeyVaultMutationKillersRound2Tests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset initialUtc)
        {
            _utcNow = initialUtc;
        }

        public void Advance(TimeSpan delta)
        {
            _utcNow = _utcNow.Add(delta);
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class SequenceTimeProvider : TimeProvider
    {
        private readonly Queue<DateTimeOffset> _timestamps;
        private DateTimeOffset _last;

        public SequenceTimeProvider(params DateTimeOffset[] timestamps)
        {
            _timestamps = new Queue<DateTimeOffset>(timestamps);
            _last = timestamps[^1];
        }

        public override DateTimeOffset GetUtcNow()
            => _timestamps.Count > 0 ? (_last = _timestamps.Dequeue()) : _last;
    }

    private sealed class AsyncPageableFromArray<T> : AsyncPageable<T> where T : notnull
    {
        private readonly T[] _items;

        public AsyncPageableFromArray(params T[] items)
        {
            _items = items;
        }

        public override async IAsyncEnumerable<Page<T>> AsPages(string? continuationToken = null, int? pageSizeHint = null)
        {
            await Task.CompletedTask;
            if (_items.Length > 0)
            {
                yield return Page<T>.FromValues(_items, continuationToken: null, Substitute.For<Response>());
            }
        }
    }

    private sealed class ThrowingAsyncPageable<T> : AsyncPageable<T> where T : notnull
    {
        private readonly Exception _exception;

        public ThrowingAsyncPageable(Exception exception)
        {
            _exception = exception;
        }

        public override async IAsyncEnumerable<Page<T>> AsPages(string? continuationToken = null, int? pageSizeHint = null)
        {
            await Task.CompletedTask;
            if (_exception is not null)
            {
                throw _exception;
            }

            yield break;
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

        public override string Id => "stub-delete-op";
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

    private static string ComputeSha256Hex(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string BuildCryptoSecretName(TenantId tenantId, string subjectId)
    {
        var scoped = AesGcmAuditFieldEncryptor.FormatScopedSubjectId(tenantId.Value, subjectId);
        return "audit-crypto-" + ComputeSha256Hex(scoped);
    }

    private static string BuildIntegritySecretName(TenantId tenantId)
    {
        var key = string.IsNullOrWhiteSpace(tenantId.Value) ? "default" : tenantId.Value;
        return "audit-key-" + ComputeSha256Hex(key);
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "Test inspects private CachedKeyEntry.KeyBytes field via reflection to verify CryptographicOperations.ZeroMemory.")]
    private static byte[] GetCachedKeyBytes(object cachedEntry)
    {
        var field = cachedEntry.GetType().GetField("KeyBytes", BindingFlags.Public | BindingFlags.Instance)!;
        return (byte[])field.GetValue(cachedEntry)!;
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "Test inspects private GateEntry fields via reflection to verify semaphore release and disposal.")]
    private static SemaphoreSlim GetGateEntrySemaphore(object gateEntry)
    {
        var field = gateEntry.GetType().GetField("Semaphore", BindingFlags.Public | BindingFlags.Instance)!;
        return (SemaphoreSlim)field.GetValue(gateEntry)!;
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075",
        Justification = "Test inspects private GateEntry.RefCount field via reflection to coordinate concurrent gate contention.")]
    private static int GetGateEntryRefCount(object gateEntry)
    {
        var field = gateEntry.GetType().GetField("RefCount", BindingFlags.Public | BindingFlags.Instance)!;
        return (int)field.GetValue(gateEntry)!;
    }

    /// <summary>
    /// Verifies constructor null/negative-duration error messages and direct string subject guards on
    /// <see cref="AzureKeyVaultCryptoKeyProvider"/>.
    /// </summary>
    [Fact]
    public async Task CryptoKeyProvider_ConstructorAndDirectStringGuards_EnforceMessagesAndValidation()
    {
        Action nullUri = () => _ = new AzureKeyVaultCryptoKeyProvider((Uri)null!);
        nullUri.Should().Throw<ArgumentNullException>().WithParameterName("keyVaultUri");

        Action nullClient = () => _ = new AzureKeyVaultCryptoKeyProvider((SecretClient)null!);
        nullClient.Should().Throw<ArgumentNullException>().WithParameterName("secretClient");

        Action negCache = () => _ = new AzureKeyVaultCryptoKeyProvider(
            Substitute.For<SecretClient>(),
            TimeProvider.System,
            TimeSpan.FromMilliseconds(-1));
        negCache.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("cacheDuration")
            .WithMessage("*Cache duration cannot be negative.*");

        var secretClient = Substitute.For<SecretClient>();
        using var defaultCtorProvider = new AzureKeyVaultCryptoKeyProvider(secretClient);
        using var nullOptsProvider = new AzureKeyVaultCryptoKeyProvider(secretClient, timeProvider: null, cacheDuration: null);

        Func<Task> nullSubjGet = () => defaultCtorProvider.GetEncryptionKeyAsync((string)null!).AsTask();
        await nullSubjGet.Should().ThrowAsync<ArgumentException>();

        Func<Task> emptySubjGet = () => defaultCtorProvider.GetEncryptionKeyAsync(string.Empty).AsTask();
        await emptySubjGet.Should().ThrowAsync<ArgumentException>();

        Func<Task> wsSubjGet = () => defaultCtorProvider.GetEncryptionKeyAsync("   ").AsTask();
        await wsSubjGet.Should().ThrowAsync<ArgumentException>();

        Func<Task> nullSubjShred = () => defaultCtorProvider.ShredKeyAsync((string)null!).AsTask();
        await nullSubjShred.Should().ThrowAsync<ArgumentException>();

        Func<Task> emptySubjShred = () => defaultCtorProvider.ShredKeyAsync(string.Empty).AsTask();
        await emptySubjShred.Should().ThrowAsync<ArgumentException>();

        Func<Task> wsSubjShred = () => defaultCtorProvider.ShredKeyAsync("   ").AsTask();
        await wsSubjShred.Should().ThrowAsync<ArgumentException>();

        Func<Task> defaultTenantGet = () => nullOptsProvider.GetEncryptionKeyAsync(default, "subj").AsTask();
        await defaultTenantGet.Should().ThrowAsync<ArgumentException>().WithMessage("*TenantId cannot be default or whitespace.*");

        Func<Task> defaultTenantShred = () => nullOptsProvider.ShredKeyAsync(default, "subj").AsTask();
        await defaultTenantShred.Should().ThrowAsync<ArgumentException>().WithMessage("*TenantId cannot be default or whitespace.*");
    }

    [Fact]
    public async Task CryptoKeyProvider_ZeroCacheDoesNotStore_And_ExactExpiryRefreshesAndZerosOldEntry()
    {
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        var keyCacheField = typeof(AzureKeyVaultCryptoKeyProvider).GetField(
            "_keyCache",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        // 1. TimeSpan.Zero disables caching completely
        using (var zeroProvider = new AzureKeyVaultCryptoKeyProvider(secretClient, clock, TimeSpan.Zero))
        {
            var zeroSecret = "audit-crypto-" + ComputeSha256Hex("subj-zero");
            var k0 = RandomNumberGenerator.GetBytes(32);
            secretClient.GetSecretAsync(zeroSecret, null, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Response.FromValue(new KeyVaultSecret(zeroSecret, Convert.ToBase64String(k0)), response)));

            (await zeroProvider.GetEncryptionKeyAsync("subj-zero")).Should().Equal(k0);
            (await zeroProvider.GetEncryptionKeyAsync("subj-zero")).Should().Equal(k0);

            await secretClient.Received(2).GetSecretAsync(zeroSecret, null, Arg.Any<CancellationToken>());
            var zeroCache = (IDictionary)keyCacheField.GetValue(zeroProvider)!;
            zeroCache.Count.Should().Be(0);
        }

        // 2. Positive cache duration hits before expiry, misses at exact expiry, and zeros old key bytes
        using var ttlProvider = new AzureKeyVaultCryptoKeyProvider(secretClient, clock, TimeSpan.FromMinutes(2));
        var ttlSecret = "audit-crypto-" + ComputeSha256Hex("subj-ttl-exact");
        var keyV1 = RandomNumberGenerator.GetBytes(32);
        var keyV2 = RandomNumberGenerator.GetBytes(32);
        int fetchCount = 0;
        secretClient.GetSecretAsync(ttlSecret, null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var k = Interlocked.Increment(ref fetchCount) == 1 ? keyV1 : keyV2;
                return Task.FromResult(Response.FromValue(new KeyVaultSecret(ttlSecret, Convert.ToBase64String(k)), response));
            });

        (await ttlProvider.GetEncryptionKeyAsync("subj-ttl-exact")).Should().Equal(keyV1);
        var ttlCache = (IDictionary)keyCacheField.GetValue(ttlProvider)!;
        var cachedEntry = ttlCache["subj-ttl-exact"]!;
        var v1CachedArray = GetCachedKeyBytes(cachedEntry);

        clock.Advance(TimeSpan.FromMinutes(1));
        (await ttlProvider.GetEncryptionKeyAsync("subj-ttl-exact")).Should().Equal(keyV1);
        fetchCount.Should().Be(1);

        // Advance to exact expiration boundary (now == ExpiresAtUtc)
        clock.Advance(TimeSpan.FromMinutes(1));
        (await ttlProvider.GetEncryptionKeyAsync("subj-ttl-exact")).Should().Equal(keyV2);
        fetchCount.Should().Be(2);
        v1CachedArray.Should().OnlyContain(b => b == 0);
    }

    /// <summary>
    /// Verifies <see cref="AzureKeyVaultCryptoKeyProvider.ShredKeyAsync(string, CancellationToken)"/> handling
    /// of null delete operations, purge statuses (success/404/409/500), and zeroing of cached key memory.
    /// </summary>
    [Fact]
    public async Task CryptoKeyProvider_ShredKey_HandlesNullDeleteOpPurgeStatusesAndZerosCachedKey()
    {
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        using var provider = new AzureKeyVaultCryptoKeyProvider(secretClient, clock, TimeSpan.FromMinutes(5));

        var keyCacheField = typeof(AzureKeyVaultCryptoKeyProvider).GetField(
            "_keyCache",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        // 1. Null DeleteSecretOperation + cached key zeroing
        var sNull = "subj-null-del";
        var secretNull = "audit-crypto-" + ComputeSha256Hex(sNull);
        var keyNull = RandomNumberGenerator.GetBytes(32);
        secretClient.GetSecretAsync(secretNull, null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(new KeyVaultSecret(secretNull, Convert.ToBase64String(keyNull)), response)));
        secretClient.StartDeleteSecretAsync(secretNull, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeleteSecretOperation>(null!));

        (await provider.GetEncryptionKeyAsync(sNull)).Should().Equal(keyNull);
        var cacheDict = (IDictionary)keyCacheField.GetValue(provider)!;
        var entry = cacheDict[sNull]!;
        var cachedBytes = GetCachedKeyBytes(entry);

        await provider.ShredKeyAsync(sNull);
        cachedBytes.Should().OnlyContain(b => b == 0);
        await secretClient.DidNotReceive().PurgeDeletedSecretAsync(secretNull, Arg.Any<CancellationToken>());

        Func<Task> afterShred = () => provider.GetEncryptionKeyAsync(sNull).AsTask();
        await afterShred.Should().ThrowAsync<AuditKeyShreddedException>();

        // 2. Non-null DeleteSecretOperation with 409 purge conflict (ignored) and 500 purge error (propagated)
        var sPurge409 = "subj-purge-409";
        var secret409 = "audit-crypto-" + ComputeSha256Hex(sPurge409);
        secretClient.StartDeleteSecretAsync(secret409, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeleteSecretOperation>(
                new StubDeleteSecretOperation(SecretModelFactory.DeletedSecret(new SecretProperties(secret409)), response)));
        secretClient.PurgeDeletedSecretAsync(secret409, Arg.Any<CancellationToken>())
            .Returns<Task<Response>>(_ => throw new RequestFailedException(409, "Conflict"));

        await provider.ShredKeyAsync(sPurge409);

        var sPurge500 = "subj-purge-500";
        var secret500 = "audit-crypto-" + ComputeSha256Hex(sPurge500);
        secretClient.StartDeleteSecretAsync(secret500, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeleteSecretOperation>(
                new StubDeleteSecretOperation(SecretModelFactory.DeletedSecret(new SecretProperties(secret500)), response)));
        secretClient.PurgeDeletedSecretAsync(secret500, Arg.Any<CancellationToken>())
            .Returns<Task<Response>>(_ => throw new RequestFailedException(500, "Server error"));

        Func<Task> purge500Act = () => provider.ShredKeyAsync(sPurge500).AsTask();
        await purge500Act.Should().ThrowAsync<RequestFailedException>().Where(ex => ex.Status == 500);
    }

    /// <summary>
    /// Verifies canonical key resolution during 404 creation races: null pageable, equal or null
    /// <c>CreatedOn</c> timestamps, and 404 vs non-404 enumeration exceptions.
    /// </summary>
    [Fact]
    public async Task CryptoKeyProvider_CreationRace_HandlesNullVersionsEqualOrNullCreatedOnAnd404Vs500()
    {
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        using var provider = new AzureKeyVaultCryptoKeyProvider(secretClient, clock, TimeSpan.FromMinutes(2));

        // 1. GetPropertiesOfSecretVersionsAsync returns null -> fallbackNewKey returned
        var secretNullVers = BuildCryptoSecretName(new TenantId("t-race"), "s-null-vers");
        secretClient.GetSecretAsync(secretNullVers, null, Arg.Any<CancellationToken>())
            .Returns<Task<Response<KeyVaultSecret>>>(_ => throw new RequestFailedException(404, "Not found"));
        secretClient.GetDeletedSecretAsync(secretNullVers, Arg.Any<CancellationToken>())
            .Returns<Task<Response<DeletedSecret>>>(_ => throw new RequestFailedException(404, "Not deleted"));
        byte[]? setKeyNullVers = null;
        secretClient.SetSecretAsync(secretNullVers, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                setKeyNullVers = Convert.FromBase64String(ci.ArgAt<string>(1));
                return Task.FromResult(Response.FromValue(new KeyVaultSecret(secretNullVers, ci.ArgAt<string>(1)), response));
            });
        secretClient.GetPropertiesOfSecretVersionsAsync(secretNullVers, Arg.Any<CancellationToken>())
            .Returns((AsyncPageable<SecretProperties>)null!);

        var resNullVers = await provider.GetEncryptionKeyAsync(new TenantId("t-race"), "s-null-vers");
        resNullVers.Should().Equal(setKeyNullVers!);

        // 2. Equal CreatedOn timestamps (< vs <=) and null CreatedOn (HasValue check)
        var secretTie = BuildCryptoSecretName(new TenantId("t-race"), "s-tie");
        var keyFirst = RandomNumberGenerator.GetBytes(32);
        var keySecond = RandomNumberGenerator.GetBytes(32);
        secretClient.GetSecretAsync(secretTie, null, Arg.Any<CancellationToken>())
            .Returns<Task<Response<KeyVaultSecret>>>(_ => throw new RequestFailedException(404, "Not found"));
        secretClient.GetDeletedSecretAsync(secretTie, Arg.Any<CancellationToken>())
            .Returns<Task<Response<DeletedSecret>>>(_ => throw new RequestFailedException(404, "Not deleted"));
        secretClient.SetSecretAsync(secretTie, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(Response.FromValue(new KeyVaultSecret(secretTie, ci.ArgAt<string>(1)), response)));

        var tSame = clock.GetUtcNow();
        var v1 = SecretModelFactory.SecretProperties(name: secretTie, version: "v1", createdOn: tSame);
        v1.Enabled = true;
        var vNoDate = SecretModelFactory.SecretProperties(name: secretTie, version: "v-null", createdOn: null);
        vNoDate.Enabled = true;
        var v2 = SecretModelFactory.SecretProperties(name: secretTie, version: "v2", createdOn: tSame);
        v2.Enabled = true;

        secretClient.GetPropertiesOfSecretVersionsAsync(secretTie, Arg.Any<CancellationToken>())
            .Returns(new AsyncPageableFromArray<SecretProperties>(v1, vNoDate, v2));
        secretClient.GetSecretAsync(secretTie, "v1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(new KeyVaultSecret(secretTie, Convert.ToBase64String(keyFirst)), response)));
        secretClient.GetSecretAsync(secretTie, "v2", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(new KeyVaultSecret(secretTie, Convert.ToBase64String(keySecond)), response)));

        var resolvedTie = await provider.GetEncryptionKeyAsync(new TenantId("t-race"), "s-tie");
        resolvedTie.Should().Equal(keyFirst);

        // 3. Version enumeration throws 404 -> caught and returns fallbackNewKey
        var secret404 = BuildCryptoSecretName(new TenantId("t-race"), "s-enum-404");
        secretClient.GetSecretAsync(secret404, null, Arg.Any<CancellationToken>())
            .Returns<Task<Response<KeyVaultSecret>>>(_ => throw new RequestFailedException(404, "Not found"));
        secretClient.GetDeletedSecretAsync(secret404, Arg.Any<CancellationToken>())
            .Returns<Task<Response<DeletedSecret>>>(_ => throw new RequestFailedException(404, "Not deleted"));
        byte[]? setKey404 = null;
        secretClient.SetSecretAsync(secret404, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                setKey404 = Convert.FromBase64String(ci.ArgAt<string>(1));
                return Task.FromResult(Response.FromValue(new KeyVaultSecret(secret404, ci.ArgAt<string>(1)), response));
            });
        secretClient.GetPropertiesOfSecretVersionsAsync(secret404, Arg.Any<CancellationToken>())
            .Returns(new ThrowingAsyncPageable<SecretProperties>(new RequestFailedException(404, "Not found")));

        var res404 = await provider.GetEncryptionKeyAsync(new TenantId("t-race"), "s-enum-404");
        res404.Should().Equal(setKey404!);

        // 4. Version enumeration throws 500 -> propagated (not swallowed by 404 handler)
        var secret500 = BuildCryptoSecretName(new TenantId("t-race"), "s-enum-500");
        secretClient.GetSecretAsync(secret500, null, Arg.Any<CancellationToken>())
            .Returns<Task<Response<KeyVaultSecret>>>(_ => throw new RequestFailedException(404, "Not found"));
        secretClient.GetDeletedSecretAsync(secret500, Arg.Any<CancellationToken>())
            .Returns<Task<Response<DeletedSecret>>>(_ => throw new RequestFailedException(404, "Not deleted"));
        secretClient.SetSecretAsync(secret500, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(Response.FromValue(new KeyVaultSecret(secret500, ci.ArgAt<string>(1)), response)));
        secretClient.GetPropertiesOfSecretVersionsAsync(secret500, Arg.Any<CancellationToken>())
            .Returns(new ThrowingAsyncPageable<SecretProperties>(new RequestFailedException(500, "Internal error")));

        Func<Task> enum500Act = () => provider.GetEncryptionKeyAsync(new TenantId("t-race"), "s-enum-500").AsTask();
        await enum500Act.Should().ThrowAsync<RequestFailedException>().Where(ex => ex.Status == 500);
    }

    [Fact]
    public async Task CryptoKeyProvider_Dispose_ZerosAndClearsCaches_And_RejectsShreddedSubjectLookup()
    {
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        var provider = new AzureKeyVaultCryptoKeyProvider(secretClient, clock, TimeSpan.FromMinutes(5));

        var keyCacheField = typeof(AzureKeyVaultCryptoKeyProvider).GetField(
            "_keyCache",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        var sCached = "subj-disp-cached";
        var secretCached = "audit-crypto-" + ComputeSha256Hex(sCached);
        var keyCached = RandomNumberGenerator.GetBytes(32);
        secretClient.GetSecretAsync(secretCached, null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(new KeyVaultSecret(secretCached, Convert.ToBase64String(keyCached)), response)));
        await provider.GetEncryptionKeyAsync(sCached);

        var cacheDict = (IDictionary)keyCacheField.GetValue(provider)!;
        var entry = cacheDict[sCached]!;
        var cachedBytes = GetCachedKeyBytes(entry);

        // Shred a second subject so _shreddedSubjects is populated before Dispose()
        var sShredded = "subj-disp-shredded";
        var secretShredded = "audit-crypto-" + ComputeSha256Hex(sShredded);
        secretClient.StartDeleteSecretAsync(secretShredded, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<DeleteSecretOperation>(null!));
        await provider.ShredKeyAsync(sShredded);

        provider.Dispose();

        cachedBytes.Should().OnlyContain(b => b == 0);
        cacheDict.Count.Should().Be(0);

        Func<Task> getShreddedAfterDispose = () => provider.GetEncryptionKeyAsync(sShredded).AsTask();
        await getShreddedAfterDispose.Should().ThrowAsync<ObjectDisposedException>();

        Func<Task> shredAfterDispose = () => provider.ShredKeyAsync(sCached).AsTask();
        await shredAfterDispose.Should().ThrowAsync<ObjectDisposedException>();

        provider.Dispose();
    }

    [Fact]
    public async Task CryptoKeyProvider_SubjectGate_ConcurrentWaiterUnblocks_And_SemaphoreDisposesOnZeroRefCount()
    {
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        using var provider = new AzureKeyVaultCryptoKeyProvider(secretClient, TimeProvider.System, TimeSpan.FromMinutes(5));

        var gatesField = typeof(AzureKeyVaultCryptoKeyProvider).GetField(
            "_subjectGates",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var gatesDict = (IDictionary)gatesField.GetValue(provider)!;

        const string subjectId = "subj-gate-conc";
        var secretName = "audit-crypto-" + ComputeSha256Hex(subjectId);
        var keyBytes = RandomNumberGenerator.GetBytes(32);

        var holderEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHolder = new TaskCompletionSource<Response<KeyVaultSecret>>(TaskCreationOptions.RunContinuationsAsynchronously);
        secretClient.GetSecretAsync(secretName, null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                holderEntered.TrySetResult();
                return releaseHolder.Task;
            });

        var holderTask = provider.GetEncryptionKeyAsync(subjectId).AsTask();
        await holderEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var gateEntry = gatesDict[subjectId]!;
        var semaphore = GetGateEntrySemaphore(gateEntry);

        var waiterTask = provider.GetEncryptionKeyAsync(subjectId).AsTask();
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (GetGateEntryRefCount(gateEntry) < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(5);
        }

        GetGateEntryRefCount(gateEntry).Should().Be(2);

        releaseHolder.SetResult(Response.FromValue(new KeyVaultSecret(secretName, Convert.ToBase64String(keyBytes)), response));

        (await holderTask.WaitAsync(TimeSpan.FromSeconds(2))).Should().Equal(keyBytes);
        (await waiterTask.WaitAsync(TimeSpan.FromSeconds(2))).Should().Equal(keyBytes);

        gatesDict.Count.Should().Be(0);
        Action waitDisposedSemaphore = () => semaphore.Wait(0);
        waitDisposedSemaphore.Should().Throw<ObjectDisposedException>();
    }

    /// <summary>
    /// Verifies <see cref="AzureKeyVaultIntegrityProvider"/> constructor guards, zero cache duration behavior,
    /// and exact <c>now == ExpiresAtUtc</c> expiration across async, sync, and key-ID lookups.
    /// </summary>
    [Fact]
    public async Task IntegrityProvider_ZeroCacheAndExactExpiryBoundaries_WorkDeterministically()
    {
        Action negCache = () => _ = new AzureKeyVaultIntegrityProvider(
            Substitute.For<SecretClient>(),
            TimeProvider.System,
            TimeSpan.FromMilliseconds(-1));
        negCache.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("cacheDuration")
            .WithMessage("*Cache duration cannot be negative.*");

        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        var currentCacheField = typeof(AzureKeyVaultIntegrityProvider).GetField(
            "_currentKeyCache",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        // 1. TimeSpan.Zero is valid and disables _currentKeyCache
        using (var zeroProvider = new AzureKeyVaultIntegrityProvider(secretClient, clock, TimeSpan.Zero))
        {
            var tenantZero = new TenantId("t-int-zero");
            var secretZero = BuildIntegritySecretName(tenantZero);
            var k0 = RandomNumberGenerator.GetBytes(32);
            var props0 = SecretModelFactory.SecretProperties(name: secretZero, version: "v-zero");
            var kv0 = SecretModelFactory.KeyVaultSecret(props0, Convert.ToBase64String(k0));

            secretClient.GetSecretAsync(secretZero, null, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Response.FromValue(kv0, response)));
            secretClient.GetSecret(secretZero)
                .Returns(Response.FromValue(kv0, response));

            (await zeroProvider.GetCurrentKeyAsync(tenantZero)).ToArray().Should().Equal(k0);
            (await zeroProvider.GetCurrentKeyAsync(tenantZero)).ToArray().Should().Equal(k0);
            await secretClient.Received(2).GetSecretAsync(secretZero, null, Arg.Any<CancellationToken>());

            zeroProvider.GetCurrentKeyId(tenantZero).Should().BeNull();
            zeroProvider.GetCurrentKey(tenantZero).ToArray().Should().Equal(k0);
            secretClient.Received(2).GetSecret(secretZero);

            var currentCache = (IDictionary)currentCacheField.GetValue(zeroProvider)!;
            currentCache.Count.Should().Be(0);
        }

        // 2. Exact boundary now == ExpiresAtUtc refreshes for GetCurrentKeyAsync, GetCurrentKey, and GetCurrentKeyId
        var ttl = TimeSpan.FromMinutes(2);
        using var ttlProvider = new AzureKeyVaultIntegrityProvider(secretClient, clock, ttl);

        // Async exact boundary
        var tAsync = new TenantId("t-exact-async");
        var sAsync = BuildIntegritySecretName(tAsync);
        var a1 = RandomNumberGenerator.GetBytes(32);
        var a2 = RandomNumberGenerator.GetBytes(32);
        int asyncCalls = 0;
        secretClient.GetSecretAsync(sAsync, null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int n = Interlocked.Increment(ref asyncCalls);
                var k = n == 1 ? a1 : a2;
                var props = SecretModelFactory.SecretProperties(name: sAsync, version: $"va-{n}");
                return Task.FromResult(Response.FromValue(SecretModelFactory.KeyVaultSecret(props, Convert.ToBase64String(k)), response));
            });

        (await ttlProvider.GetCurrentKeyAsync(tAsync)).ToArray().Should().Equal(a1);
        clock.Advance(TimeSpan.FromMinutes(1));
        (await ttlProvider.GetCurrentKeyAsync(tAsync)).ToArray().Should().Equal(a1);
        asyncCalls.Should().Be(1);

        clock.Advance(TimeSpan.FromMinutes(1)); // Exact expiry
        (await ttlProvider.GetCurrentKeyAsync(tAsync)).ToArray().Should().Equal(a2);
        asyncCalls.Should().Be(2);

        // Sync GetCurrentKey exact boundary
        var tSync = new TenantId("t-exact-sync");
        var sSync = BuildIntegritySecretName(tSync);
        var b1 = RandomNumberGenerator.GetBytes(32);
        var b2 = RandomNumberGenerator.GetBytes(32);
        int syncCalls = 0;
        secretClient.GetSecret(sSync)
            .Returns(_ =>
            {
                int n = Interlocked.Increment(ref syncCalls);
                var k = n == 1 ? b1 : b2;
                var props = SecretModelFactory.SecretProperties(name: sSync, version: $"vs-{n}");
                return Response.FromValue(SecretModelFactory.KeyVaultSecret(props, Convert.ToBase64String(k)), response);
            });

        ttlProvider.GetCurrentKey(tSync).ToArray().Should().Equal(b1);
        clock.Advance(ttl); // Exact expiry
        ttlProvider.GetCurrentKey(tSync).ToArray().Should().Equal(b2);
        syncCalls.Should().Be(2);

        // Sync GetCurrentKeyId exact boundary
        var tId = new TenantId("t-exact-id");
        var sId = BuildIntegritySecretName(tId);
        int idCalls = 0;
        secretClient.GetSecret(sId)
            .Returns(_ =>
            {
                int n = Interlocked.Increment(ref idCalls);
                var props = SecretModelFactory.SecretProperties(name: sId, version: $"vid-{n}");
                return Response.FromValue(
                    SecretModelFactory.KeyVaultSecret(props, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
                    response);
            });

        ttlProvider.GetCurrentKeyId(tId).Should().Be("vid-1");
        ttlProvider.GetCurrentKeyId(tId).Should().Be("vid-1");
        idCalls.Should().Be(1);

        clock.Advance(ttl); // Exact expiry
        ttlProvider.GetCurrentKeyId(tId).Should().Be("vid-2");
        idCalls.Should().Be(2);
    }

    [Fact]
    public async Task IntegrityProvider_GetCurrentKeyId_CacheHitReturnsCachedVersionWithoutSyncFetch()
    {
        var t0 = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var ttl = TimeSpan.FromMinutes(2);
        var clock = new SequenceTimeProvider(t0, t0.AddMinutes(1), t0.AddMinutes(2));
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        using var provider = new AzureKeyVaultIntegrityProvider(secretClient, clock, ttl);

        var tenant = new TenantId("t-id-direct-hit");
        var secretName = BuildIntegritySecretName(tenant);
        var asyncProps = SecretModelFactory.SecretProperties(name: secretName, version: "ver-cached");
        secretClient.GetSecretAsync(secretName, null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(
                SecretModelFactory.KeyVaultSecret(asyncProps, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
                response)));

        var syncProps = SecretModelFactory.SecretProperties(name: secretName, version: "ver-sync-fallback");
        secretClient.GetSecret(secretName)
            .Returns(Response.FromValue(
                SecretModelFactory.KeyVaultSecret(syncProps, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
                response));

        await provider.PreloadKeyAsync(tenant);
        provider.GetCurrentKeyId(tenant).Should().Be("ver-cached");
        secretClient.DidNotReceive().GetSecret(secretName);
    }

    [Fact]
    public async Task IntegrityProvider_CacheCurrentKey_PopulatesVersionedCacheOnlyForNonWhitespaceVersions()
    {
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        using var provider = new AzureKeyVaultIntegrityProvider(secretClient, clock, TimeSpan.FromMinutes(5));

        var versionedCacheField = typeof(AzureKeyVaultIntegrityProvider).GetField(
            "_versionedKeyCache",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var versionedCache = (IDictionary)versionedCacheField.GetValue(provider)!;

        // Null, empty, and whitespace versions must NOT be added to _versionedKeyCache
        foreach (var (tenantName, version) in new[]
        {
            ("t-ver-null", (string?)null),
            ("t-ver-empty", string.Empty),
            ("t-ver-ws", "   ")
        })
        {
            var tenant = new TenantId(tenantName);
            var secretName = BuildIntegritySecretName(tenant);
            var key = RandomNumberGenerator.GetBytes(32);
            var props = SecretModelFactory.SecretProperties(name: secretName, version: version);
            secretClient.GetSecret(secretName)
                .Returns(Response.FromValue(SecretModelFactory.KeyVaultSecret(props, Convert.ToBase64String(key)), response));

            provider.GetCurrentKey(tenant).ToArray().Should().Equal(key);
        }

        versionedCache.Count.Should().Be(0);

        // Non-whitespace version IS pre-populated into _versionedKeyCache by GetCurrentKeyAsync
        var populatedTenant = new TenantId("t-ver-populated");
        var populatedSecret = BuildIntegritySecretName(populatedTenant);
        var populatedKey = RandomNumberGenerator.GetBytes(32);
        var populatedProps = SecretModelFactory.SecretProperties(name: populatedSecret, version: "ver-pop-1");
        secretClient.GetSecretAsync(populatedSecret, null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(
                SecretModelFactory.KeyVaultSecret(populatedProps, Convert.ToBase64String(populatedKey)),
                response)));

        (await provider.GetCurrentKeyAsync(populatedTenant)).ToArray().Should().Equal(populatedKey);
        versionedCache.Count.Should().Be(1);

        // Lookup by version hits _versionedKeyCache without calling SecretClient
        provider.GetKey(populatedTenant, "ver-pop-1").ToArray().Should().Equal(populatedKey);
        secretClient.DidNotReceive().GetSecret(populatedSecret, "ver-pop-1");
    }

    [Fact]
    public void IntegrityProvider_Dispose_ZerosAndClearsCurrentAndVersionedCaches_And_IsIdempotent()
    {
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        var provider = new AzureKeyVaultIntegrityProvider(secretClient, clock, TimeSpan.FromMinutes(5));

        var tenantCur = new TenantId("t-disp-cur");
        var secretCur = BuildIntegritySecretName(tenantCur);
        secretClient.GetSecret(secretCur)
            .Returns(_ =>
            {
                var props = SecretModelFactory.SecretProperties(name: secretCur, version: null);
                return Response.FromValue(
                    SecretModelFactory.KeyVaultSecret(props, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
                    response);
            });

        var tenantVer = new TenantId("t-disp-ver");
        var secretVer = BuildIntegritySecretName(tenantVer);
        secretClient.GetSecret(secretVer, "v-hist")
            .Returns(_ => Response.FromValue(
                new KeyVaultSecret(secretVer, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
                response));

        var curMemory = provider.GetCurrentKey(tenantCur);
        var verMemory = provider.GetKey(tenantVer, "v-hist");

        provider.Dispose();

        // Both cached buffers must be zeroed
        curMemory.ToArray().Should().OnlyContain(b => b == 0);
        verMemory.ToArray().Should().OnlyContain(b => b == 0);

        // Both caches must be cleared so subsequent calls hit SecretClient again
        var reFetchedCur = provider.GetCurrentKey(tenantCur);
        _ = provider.GetKey(tenantVer, "v-hist");
        secretClient.Received(2).GetSecret(secretCur);
        secretClient.Received(2).GetSecret(secretVer, "v-hist");

        // Second Dispose must return early without zeroing re-fetched entry
        provider.Dispose();
        reFetchedCur.ToArray().Should().Contain(b => b != 0);
    }

    [Fact]
    public async Task CryptoKeyProvider_Shred404ConcurrentGateRefCountAndDisposeClear_EnforceInvariants()
    {
        var secretClient = Substitute.For<SecretClient>();
        var response = Substitute.For<Response>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));

        static string CryptoSecret(string subject) =>
            "audit-crypto-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(subject)));

        // 1. ShredKeyAsync marks subject shredded locally even when Vault returns 404 on StartDeleteSecretAsync
        using (var shredProvider = new AzureKeyVaultCryptoKeyProvider(secretClient, clock, TimeSpan.FromMinutes(5)))
        {
            var shredSecret = CryptoSecret("subj-shred-404");
            secretClient.StartDeleteSecretAsync(shredSecret, Arg.Any<CancellationToken>())
                .Returns<Task<DeleteSecretOperation>>(_ => throw new RequestFailedException(404, "Not found"));

            await shredProvider.ShredKeyAsync("subj-shred-404");

            Func<Task> readAfterShred = () => shredProvider.GetEncryptionKeyAsync("subj-shred-404").AsTask();
            await readAfterShred.Should().ThrowAsync<AuditKeyShreddedException>();
        }

        // 2. Concurrent gate acquisition increments RefCount so cancelled waiter does not prematurely dispose or remove active gate
        using (var gateProvider = new AzureKeyVaultCryptoKeyProvider(secretClient, clock, TimeSpan.Zero))
        {
            var concSubject = "subj-concurrent-gate";
            var concSecret = CryptoSecret(concSubject);
            var tcs = new TaskCompletionSource<Response<KeyVaultSecret>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            secretClient.GetSecretAsync(concSecret, null, Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    entered.TrySetResult();
                    return tcs.Task;
                });

            var firstTask = gateProvider.GetEncryptionKeyAsync(concSubject).AsTask();
            await entered.Task;

            using var cts = new CancellationTokenSource();
            var secondTask = gateProvider.GetEncryptionKeyAsync(concSubject, cts.Token).AsTask();
            await Task.Delay(30);
            await cts.CancelAsync();

            Func<Task> awaitCancelled = () => secondTask;
            await awaitCancelled.Should().ThrowAsync<OperationCanceledException>();

            var expectedKey = RandomNumberGenerator.GetBytes(32);
            tcs.SetResult(Response.FromValue(new KeyVaultSecret(concSecret, Convert.ToBase64String(expectedKey)), response));
            var actualKey = await firstTask;
            actualKey.Should().Equal(expectedKey);

            var gatesField = typeof(AzureKeyVaultCryptoKeyProvider)
                .GetField("_subjectGates", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var gatesDict = (System.Collections.IDictionary)gatesField.GetValue(gateProvider)!;
            gatesDict.Count.Should().Be(0);
        }

        // 3. Dispose clears _keyCache dictionary entries in addition to zeroing key buffers
        var clearProvider = new AzureKeyVaultCryptoKeyProvider(secretClient, clock, TimeSpan.FromMinutes(5));
        var clearSubject = "subj-dispose-clear";
        var clearSecret = CryptoSecret(clearSubject);
        secretClient.GetSecretAsync(clearSecret, null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Response.FromValue(
                new KeyVaultSecret(clearSecret, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
                response)));

        _ = await clearProvider.GetEncryptionKeyAsync(clearSubject);
        clearProvider.Dispose();

        var cacheField = typeof(AzureKeyVaultCryptoKeyProvider)
            .GetField("_keyCache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var cacheDict = (System.Collections.IDictionary)cacheField.GetValue(clearProvider)!;
        cacheDict.Count.Should().Be(0);
    }
}
