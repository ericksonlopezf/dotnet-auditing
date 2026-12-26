// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Tests.Common;
using Xunit;

namespace EricksonLopez.Auditing.PostgreSql.Tests;

public sealed class PostgreSqlKmsAuditKeyProviderTests
{
    [Fact]
    public async Task LocalAesGcmEnvelopeKeyProtector_EnforcesMandatoryContextualAadAndDetectsMismatch()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        using var protector = new LocalAesGcmEnvelopeKeyProtector(kek);
        var dek = RandomNumberGenerator.GetBytes(32);
        var aad1 = Encoding.UTF8.GetBytes("subject:user-101");
        var aad2 = Encoding.UTF8.GetBytes("subject:user-202");

        var wrapped = await protector.WrapKeyAsync(dek, aad1);
        var unwrapped = await protector.UnwrapKeyAsync(wrapped, aad1);
        unwrapped.Should().Equal(dek);

        var wrongAad = async () => await protector.UnwrapKeyAsync(wrapped, aad2);
        await wrongAad.Should().ThrowAsync<CryptographicException>();

        var emptyAad = async () => await protector.WrapKeyAsync(dek, ReadOnlyMemory<byte>.Empty);
        await emptyAad.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task PostgreSqlKmsAuditKeyProvider_ProvisionsConsistentDekAndIrreversiblyShredsSubjectKey()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        var integrityKey = RandomNumberGenerator.GetBytes(32);
        using var protector = new LocalAesGcmEnvelopeKeyProtector(kek);
        using var provider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions { IntegrityMasterKey = integrityKey },
            protector);

        var concurrentKeys = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(_ => provider.GetEncryptionKeyAsync("customer-42").AsTask()));

        for (var i = 1; i < concurrentKeys.Length; i++)
        {
            concurrentKeys[i].Should().Equal(concurrentKeys[0]);
        }

        // Tenant HKDF integrity keys are distinct per tenant
        var hmacTenantA = provider.GetCurrentKey(new TenantId("tenant-a")).ToArray();
        var hmacTenantB = provider.GetCurrentKey(new TenantId("tenant-b")).ToArray();
        hmacTenantA.Should().NotEqual(hmacTenantB);

        // GDPR / Law 172-13 crypto-shredding permanently destroys the subject's DEK
        await provider.ShredSubjectKeyAsync("customer-42", Guid.NewGuid(), "GDPR Article 17 erasure");

        var afterShred = async () => await provider.GetEncryptionKeyAsync("customer-42");
        await afterShred.Should().ThrowAsync<AuditKeyShreddedException>();
    }

    [Fact]
    public async Task PostgreSqlKmsAuditKeyProvider_IsolatesDeksAndShreddingAcrossTenantsForCollidingSubjectId()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        var integrityKey = RandomNumberGenerator.GetBytes(32);
        using var protector = new LocalAesGcmEnvelopeKeyProtector(kek);
        using var provider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions { IntegrityMasterKey = integrityKey },
            protector);

        var encryptor = new AesGcmAuditFieldEncryptor(provider);
        var recordId = Guid.NewGuid();

        var dekTenantA = await provider.GetEncryptionKeyAsync(new TenantId("tenant-a"), "user-1");
        var dekTenantB = await provider.GetEncryptionKeyAsync(new TenantId("tenant-b"), "user-1");
        dekTenantA.Should().NotEqual(dekTenantB);

        var cipherA = await encryptor.EncryptAsync("secret-a", "tenant-a", "user-1", recordId, "Email");
        var cipherB = await encryptor.EncryptAsync("secret-b", "tenant-b", "user-1", recordId, "Email");

        // Shred only tenant-a / user-1 via AesGcmAuditFieldEncryptor scoped key ID
        await provider.ShredKeyAsync(new TenantId("tenant-a"), "user-1");

        var decryptedA = await encryptor.DecryptAsync(cipherA, "tenant-a", "user-1", recordId, "Email");
        var decryptedB = await encryptor.DecryptAsync(cipherB, "tenant-b", "user-1", recordId, "Email");

        decryptedA.Should().Be(AesGcmAuditFieldEncryptor.ShreddedPlaceholder);
        decryptedB.Should().Be("secret-b");
    }

    [Fact]
    public void GenerateEncryptionKeysDdl_EmitsIdempotentTableDefinitionWithTenantRlsAndRejectsSqlInjectionIdentifier()
    {
        var ddl = PostgreSqlKmsAuditKeyProvider.GenerateEncryptionKeysDdl("audit", "subject_encryption_keys");
        ddl.Should().Contain("CREATE TABLE IF NOT EXISTS audit.subject_encryption_keys");
        ddl.Should().Contain("PRIMARY KEY (tenant_id, subject_id)");
        ddl.Should().Contain("FORCE ROW LEVEL SECURITY");
        ddl.Should().Contain("current_setting('audit.tenant_id', true)");

        var invalid = () => PostgreSqlKmsAuditKeyProvider.GenerateEncryptionKeysDdl("audit; DROP TABLE users;--", "keys");
        invalid.Should().Throw<ArgumentException>();

        var invalidTable = () => PostgreSqlKmsAuditKeyProvider.GenerateEncryptionKeysDdl("audit", "keys; DROP TABLE users;--");
        invalidTable.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task LocalAesGcmEnvelopeKeyProtector_ValidatesInputsLengthsLifecycleAndMalformedEnvelopes()
    {
        Action badShort = () => _ = new LocalAesGcmEnvelopeKeyProtector(new byte[31]);
        badShort.Should().Throw<ArgumentException>().WithParameterName("keyEncryptionKey");

        Action badLong = () => _ = new LocalAesGcmEnvelopeKeyProtector(new byte[33]);
        badLong.Should().Throw<ArgumentException>().WithParameterName("keyEncryptionKey");

        var kek = RandomNumberGenerator.GetBytes(32);
        var protector = new LocalAesGcmEnvelopeKeyProtector(kek);
        var dek = RandomNumberGenerator.GetBytes(32);
        var aad = Encoding.UTF8.GetBytes("aad-ctx");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var wrapCancelled = async () => await protector.WrapKeyAsync(dek, aad, cts.Token);
        await wrapCancelled.Should().ThrowAsync<OperationCanceledException>();

        var unwrapEmptyAad = async () => await protector.UnwrapKeyAsync(new byte[40], ReadOnlyMemory<byte>.Empty);
        await unwrapEmptyAad.Should().ThrowAsync<ArgumentException>().WithParameterName("associatedData");

        var unwrapTooShort29 = async () => await protector.UnwrapKeyAsync(new byte[29], aad);
        await unwrapTooShort29.Should().ThrowAsync<CryptographicException>();

        var unwrapTooShort20 = async () => await protector.UnwrapKeyAsync(new byte[20], aad);
        await unwrapTooShort20.Should().ThrowAsync<CryptographicException>();

        var wrapped = await protector.WrapKeyAsync(dek, aad);
        wrapped.Length.Should().Be(1 + 12 + 16 + dek.Length);
        wrapped[0].Should().Be(0x01);

        var wrongVersion = wrapped.ToArray();
        wrongVersion[0] = 0x02;
        var unwrapBadVer = async () => await protector.UnwrapKeyAsync(wrongVersion, aad);
        await unwrapBadVer.Should().ThrowAsync<CryptographicException>();

        var corruptedTag = wrapped.ToArray();
        corruptedTag[^1] ^= 0xFF;
        var unwrapBadTag = async () => await protector.UnwrapKeyAsync(corruptedTag, aad);
        await unwrapBadTag.Should().ThrowAsync<CryptographicException>();

        var unwrapCancelled = async () => await protector.UnwrapKeyAsync(wrapped, aad, cts.Token);
        await unwrapCancelled.Should().ThrowAsync<OperationCanceledException>();

        protector.Dispose();
        protector.Dispose(); // idempotent

        var wrapDisposed = async () => await protector.WrapKeyAsync(dek, aad);
        await wrapDisposed.Should().ThrowAsync<ObjectDisposedException>();

        var unwrapDisposed = async () => await protector.UnwrapKeyAsync(wrapped, aad);
        await unwrapDisposed.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public void PostgreSqlKmsAuditKeyOptions_DefaultsAndValidation()
    {
        var defaults = new PostgreSqlKmsAuditKeyOptions();
        defaults.Schema.Should().Be("audit");
        defaults.Table.Should().Be("subject_encryption_keys");
        defaults.KmsKeyUri.Should().Be("kms://audit-subject-kek-v1");
        defaults.ApplyControlPlaneRlsGucs.Should().BeTrue();
        defaults.VerifyShredOnCacheHit.Should().BeTrue();
        defaults.DekCacheTtl.Should().Be(TimeSpan.FromSeconds(5));
        defaults.ConnectionString.Should().BeNull();
        defaults.IntegrityMasterKey.Should().BeEmpty();

        defaults.DekCacheTtl = TimeSpan.Zero;
        defaults.DekCacheTtl.Should().Be(TimeSpan.Zero);

        Action negTtl = () => defaults.DekCacheTtl = TimeSpan.FromTicks(-1);
        negTtl.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("value");

        Action nullSchema = () => defaults.Schema = null!;
        nullSchema.Should().Throw<ArgumentNullException>().WithParameterName("value");

        Action wsSchema = () => defaults.Schema = "  ";
        wsSchema.Should().Throw<ArgumentException>().WithParameterName("value");

        Action nullTable = () => defaults.Table = null!;
        nullTable.Should().Throw<ArgumentNullException>().WithParameterName("value");

        Action wsTable = () => defaults.Table = "  ";
        wsTable.Should().Throw<ArgumentException>().WithParameterName("value");
    }

    [Fact]
    public async Task PostgreSqlKmsAuditKeyProvider_ValidatesGuardsKeyVersioningScopedShredAndDisposal()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        using var protector = new LocalAesGcmEnvelopeKeyProtector(kek);

        Action nullOpts = () => _ = new PostgreSqlKmsAuditKeyProvider(null!, protector);
        nullOpts.Should().Throw<ArgumentNullException>().WithParameterName("options");

        Action nullProt = () => _ = new PostgreSqlKmsAuditKeyProvider(new PostgreSqlKmsAuditKeyOptions(), null!);
        nullProt.Should().Throw<ArgumentNullException>().WithParameterName("envelopeProtector");

        Action shortMaster = () => _ = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions { IntegrityMasterKey = new byte[31] }, protector);
        shortMaster.Should().Throw<ArgumentException>().WithParameterName("options");

        var master = RandomNumberGenerator.GetBytes(32);
        var provider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions { IntegrityMasterKey = master },
            protector);

        var defaultKey = provider.GetCurrentKey(default).ToArray();
        var sysKey = provider.GetCurrentKey(new TenantId("system")).ToArray();
        defaultKey.Should().Equal(sysKey);
        defaultKey.Length.Should().Be(32);

        provider.GetKey(new TenantId("t1"), null).ToArray().Should().Equal(provider.GetCurrentKey(new TenantId("t1")).ToArray());
        provider.GetKey(new TenantId("t1"), "v1").ToArray().Should().Equal(provider.GetCurrentKey(new TenantId("t1")).ToArray());
        var v2 = provider.GetKey(new TenantId("t1"), "v2").ToArray();
        v2.Length.Should().Be(32);
        v2.Should().NotEqual(provider.GetCurrentKey(new TenantId("t1")).ToArray());

        var emptySubKey = await provider.GetEncryptionKeyAsync(new TenantId("t1"), "");
        emptySubKey.Length.Should().Be(32);
        (await provider.GetEncryptionKeyAsync(new TenantId("t1"), "   ")).Should().Equal(emptySubKey);
        // Whitespace subjectId on ShredSubjectKeyAsync returns cleanly without shredding
        await provider.ShredSubjectKeyAsync("  ");
        await provider.ShredSubjectKeyAsync(new TenantId("t1"), "  ");
        (await provider.GetEncryptionKeyAsync(new TenantId("t1"), "")).Should().Equal(emptySubKey);

        // Unscoped blank subjectId on GetEncryptionKeyAsync normalizes consistently across empty and whitespace inputs
        var sysBlank = await provider.GetEncryptionKeyAsync("   ");
        sysBlank.Should().Equal(await provider.GetEncryptionKeyAsync(""));

        // Scoped subject edge cases in ParseScopedSubject
        var wsTenantScoped = await provider.GetEncryptionKeyAsync("t:2:  |s:1:y");
        wsTenantScoped.Should().Equal(await provider.GetEncryptionKeyAsync(default, "y"));

        var malformedScoped = await provider.GetEncryptionKeyAsync("t:5:ab|s:1:y");
        malformedScoped.Should().NotEqual(await provider.GetEncryptionKeyAsync(new TenantId("ab"), "y"));

        foreach (var edge in new[] { "missing-pipe", "t:2:ab|x:1:y", "t:bad:ab|s:1:y", "t:-1:ab|s:1:y", "t:2:ab|s:bad:y" })
        {
            (await provider.GetEncryptionKeyAsync(edge)).Length.Should().Be(32);
        }

        // Valid scoped key id via string overload shreds (t1, sub-99)
        await provider.GetEncryptionKeyAsync(new TenantId("t1"), "sub-99");
        await provider.ShredSubjectKeyAsync("t:2:t1|s:6:sub-99");
        await ((Func<Task>)(async () => await provider.GetEncryptionKeyAsync(new TenantId("t1"), "sub-99"))).Should().ThrowAsync<AuditKeyShreddedException>();

        // ShredKeyAsync shreds cleanly too
        await provider.GetEncryptionKeyAsync(new TenantId("t1"), "sub-key-api");
        await provider.ShredKeyAsync(new TenantId("t1"), "sub-key-api");
        await ((Func<Task>)(async () => await provider.GetEncryptionKeyAsync(new TenantId("t1"), "sub-key-api"))).Should().ThrowAsync<AuditKeyShreddedException>();

        // Whitespace reason falls back cleanly
        await provider.GetEncryptionKeyAsync(new TenantId("t1"), "sub-ws");
        await provider.ShredSubjectKeyAsync(new TenantId("t1"), "sub-ws", reason: "   ");
        await ((Func<Task>)(async () => await provider.GetEncryptionKeyAsync(new TenantId("t1"), "sub-ws"))).Should().ThrowAsync<AuditKeyShreddedException>();

        // Also verify default TenantId falls back to "system" cleanly on GetEncryptionKeyAsync
        var sysDek = await provider.GetEncryptionKeyAsync(default, "sub-sys");
        sysDek.Length.Should().Be(32);

        provider.Dispose();
        provider.Dispose(); // idempotent

        Action disposedCurrent = () => _ = provider.GetCurrentKey(new TenantId("t1"));
        disposedCurrent.Should().Throw<ObjectDisposedException>();
        Action disposedGet = () => _ = provider.GetKey(new TenantId("t1"), "v2");
        disposedGet.Should().Throw<ObjectDisposedException>();
        await ((Func<Task>)(async () => await provider.GetEncryptionKeyAsync(new TenantId("t1"), "sub-1"))).Should().ThrowAsync<ObjectDisposedException>();
        await ((Func<Task>)(async () => await provider.ShredSubjectKeyAsync(new TenantId("t1"), "sub-1"))).Should().ThrowAsync<ObjectDisposedException>();
        await ((Func<Task>)(async () => await provider.ShredKeyAsync(new TenantId("t1"), "sub-1"))).Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task PostgreSqlKmsAuditKeyProvider_DatabaseBacked_ProvisionCacheShredAndFailurePaths()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        using var innerProtector = new LocalAesGcmEnvelopeKeyProtector(kek);
        var protector = new CapturingEnvelopeProtector(innerProtector);

        var rowCols = new[]
        {
            "TenantId", "SubjectId", "WrappedDek", "KmsKeyUri", "KeyVersion", "IsShredded", "CreatedAt", "ShreddedAt"
        };
        var statusCols = new[]
        {
            "TenantId", "SubjectId", "WrappedDek", "IsShredded"
        };

        var conn = new FakeDbConnection();
        // 1. Provision miss -> initial SELECT empty, INSERT wraps fresh DEK, second SELECT returns the wrapped DEK
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(rowCols, []));
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(rowCols,
        [
            ["tenant-db", "sub-db", protector.LastWrappedDek, "kms://test", 1, false, DateTimeOffset.UtcNow, null]
        ]));

        var opts = new PostgreSqlKmsAuditKeyOptions
        {
            ConnectionString = "Host=localhost;Database=audit",
            IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
            DbConnectionFactory = () => conn,
            ApplyControlPlaneRlsGucs = true,
            VerifyShredOnCacheHit = true,
            DekCacheTtl = TimeSpan.FromMinutes(5)
        };

        using var provider = new PostgreSqlKmsAuditKeyProvider(opts, protector);
        var first = await provider.GetEncryptionKeyAsync(new TenantId("tenant-db"), "sub-db");
        first.Length.Should().Be(32);
        conn.ExecutedCommands.Should().Contain(c => c.CommandText.Contains("audit.execution_plane"));
        conn.ExecutedCommands.Should().Contain(c => c.CommandText.Contains("INSERT INTO audit.subject_encryption_keys"));

        // 2. Cache hit with VerifyShredOnCacheHit = true checks status table (active)
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(statusCols,
        [
            ["tenant-db", "sub-db", protector.LastWrappedDek, false]
        ]));
        var cachedActive = await provider.GetEncryptionKeyAsync(new TenantId("tenant-db"), "sub-db");
        cachedActive.Should().Equal(first);

        // 3. Cache hit detects multi-instance shred in DB (IsShredded = true) -> evicts cache & throws
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(statusCols,
        [
            ["tenant-db", "sub-db", Array.Empty<byte>(), true]
        ]));
        await ((Func<Task>)(async () => await provider.GetEncryptionKeyAsync(new TenantId("tenant-db"), "sub-db")))
            .Should().ThrowAsync<AuditKeyShreddedException>();

        // 4. Subsequent DB lookup on shredded row (existing row has WrappedDek = empty / IsShredded = true) -> throws
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(rowCols,
        [
            ["tenant-db", "sub-db", Array.Empty<byte>(), "kms://test", 2, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow]
        ]));
        await ((Func<Task>)(async () => await provider.GetEncryptionKeyAsync(new TenantId("tenant-db"), "sub-db")))
            .Should().ThrowAsync<AuditKeyShreddedException>();

        // 5. Shred via DB-backed path with whitespace reason -> falls back to default reason
        var actorId = Guid.NewGuid();
        await provider.ShredSubjectKeyAsync(new TenantId("tenant-db"), "sub-shred", actorId, "  ");
        var shredCmd = conn.ExecutedCommands.Last(c => c.CommandText.Contains("ON CONFLICT (tenant_id, subject_id) DO UPDATE"));
        shredCmd.Parameters["ShredReason"].Value.Should().Be("GDPR / Right to Erasure");
        shredCmd.Parameters["ShreddedByUserId"].Value.Should().Be(actorId);

        // 6. VerifyShredOnCacheHit = false and ApplyControlPlaneRlsGucs = false skips shred-status query
        var noVerifyConn = new FakeDbConnection();
        noVerifyConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(rowCols, []));
        noVerifyConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(rowCols,
        [
            ["tenant-db", "sub-2", protector.LastWrappedDek, "kms://test", 1, false, DateTimeOffset.UtcNow, null]
        ]));
        using var noVerifyProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DbConnectionFactory = () => noVerifyConn,
                ApplyControlPlaneRlsGucs = false,
                VerifyShredOnCacheHit = false,
                DekCacheTtl = TimeSpan.FromMinutes(5)
            },
            protector);

        var loaded2 = await noVerifyProvider.GetEncryptionKeyAsync(new TenantId("tenant-db"), "sub-2");
        loaded2.Length.Should().Be(32);
        noVerifyConn.ExecutedCommands.Should().NotContain(c => c.CommandText.Contains("audit.execution_plane"));

        var cached2 = await noVerifyProvider.GetEncryptionKeyAsync(new TenantId("tenant-db"), "sub-2");
        cached2.Should().Equal(loaded2);
        // Only the initial provisioning queries ran (no shred-status check on cache hit)
        noVerifyConn.ExecutedCommands.Count(c => c.CommandText.Contains("WHERE tenant_id = @TenantId")).Should().Be(2);

        // 7. TTL expiration reloads from DB via TimeProvider and status null-row treats key as active
        var fakeTime = new SteppingTimeProvider(DateTimeOffset.UtcNow);
        var ttlConn = new FakeDbConnection();
        ttlConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(rowCols, []));
        ttlConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(rowCols,
        [
            ["tenant-ttl", "sub-ttl", protector.LastWrappedDek, "kms://test", 1, false, fakeTime.GetUtcNow(), null]
        ]));
        using var ttlProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DbConnectionFactory = () => ttlConn,
                DekCacheTtl = TimeSpan.FromSeconds(10),
                VerifyShredOnCacheHit = true
            },
            protector,
            fakeTime);

        var ttlDek1 = await ttlProvider.GetEncryptionKeyAsync(new TenantId("tenant-ttl"), "sub-ttl");
        // Cache hit with active status row returns cached DEK without re-provisioning
        ttlConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(statusCols,
        [
            ["tenant-ttl", "sub-ttl", protector.LastWrappedDek, false]
        ]));
        (await ttlProvider.GetEncryptionKeyAsync(new TenantId("tenant-ttl"), "sub-ttl")).Should().Equal(ttlDek1);

        // Advance clock past TTL -> full reload from DB (SELECT returns active row)
        fakeTime.Advance(TimeSpan.FromSeconds(11));
        ttlConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(rowCols,
        [
            ["tenant-ttl", "sub-ttl", protector.LastWrappedDek, "kms://test", 1, false, fakeTime.GetUtcNow(), null]
        ]));
        (await ttlProvider.GetEncryptionKeyAsync(new TenantId("tenant-ttl"), "sub-ttl")).Should().Equal(ttlDek1);

        // Cache hit when status row is missing (deleted in DB) fails closed with AuditKeyShreddedException
        ttlConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(statusCols, []));
        await ((Func<Task>)(async () => await ttlProvider.GetEncryptionKeyAsync(new TenantId("tenant-ttl"), "sub-ttl")))
            .Should().ThrowAsync<AuditKeyShreddedException>();
    }

    [Fact]
    public async Task PostgreSqlKmsAuditKeyProvider_DatabaseBacked_NullRowAfterInsertThrowsAndWrapFailureZeroesKey()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        using var realProtector = new LocalAesGcmEnvelopeKeyProtector(kek);
        var failingProtector = new ThrowingEnvelopeProtector();

        var conn = new FakeDbConnection();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ["TenantId", "SubjectId", "WrappedDek", "KmsKeyUri", "KeyVersion", "IsShredded", "CreatedAt", "ShreddedAt"], []));

        using var failingProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DbConnectionFactory = () => conn
            },
            failingProtector);

        await ((Func<Task>)(async () => await failingProvider.GetEncryptionKeyAsync(new TenantId("t1"), "s1")))
            .Should().ThrowAsync<InvalidOperationException>();

        // If re-SELECT after INSERT still returns null, provider throws InvalidOperationException
        var emptyConn = new FakeDbConnection();
        emptyConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ["TenantId", "SubjectId", "WrappedDek", "KmsKeyUri", "KeyVersion", "IsShredded", "CreatedAt", "ShreddedAt"], []));
        emptyConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ["TenantId", "SubjectId", "WrappedDek", "KmsKeyUri", "KeyVersion", "IsShredded", "CreatedAt", "ShreddedAt"], []));

        using var missingRowProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DbConnectionFactory = () => emptyConn
            },
            realProtector);

        await ((Func<Task>)(async () => await missingRowProvider.GetEncryptionKeyAsync(new TenantId("t1"), "s2")))
            .Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task PostgreSqlKmsAuditKeyProvider_DisposeWhileGateHeld_DefersSemaphoreDisposalWithoutThrowingObjectDisposedException()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        using var innerProtector = new LocalAesGcmEnvelopeKeyProtector(kek);
        var blockingProtector = new BlockingEnvelopeProtector(innerProtector);

        var provider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions { IntegrityMasterKey = RandomNumberGenerator.GetBytes(32) },
            blockingProtector);

        var inFlightTask = provider.GetEncryptionKeyAsync(new TenantId("t-dispose"), "sub-1").AsTask();
        await blockingProtector.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        provider.ActiveGateCount.Should().Be(1);

        provider.Dispose();
        provider.ActiveGateCount.Should().Be(0);
        blockingProtector.Release();

        var dek = await inFlightTask;
        dek.Length.Should().Be(32);
        provider.ActiveGateCount.Should().Be(0);

        await ((Func<Task>)(async () => await provider.GetEncryptionKeyAsync(new TenantId("t-dispose"), "sub-2")))
            .Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task PostgreSqlKmsAuditKeyProvider_CancelledWaitAsync_DoesNotLeakGateOrRefCount()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        using var innerProtector = new LocalAesGcmEnvelopeKeyProtector(kek);
        var blockingProtector = new BlockingEnvelopeProtector(innerProtector);

        using var provider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions { IntegrityMasterKey = RandomNumberGenerator.GetBytes(32) },
            blockingProtector);

        // 1. Pre-cancelled uncontended WaitAsync on both GetEncryptionKeyAsync and ShredSubjectKeyAsync
        using (var preCanceled = new CancellationTokenSource())
        {
            preCanceled.Cancel();
            await ((Func<Task>)(async () => await provider.GetEncryptionKeyAsync(new TenantId("t-cancel"), "sub-uncontended", preCanceled.Token)))
                .Should().ThrowAsync<OperationCanceledException>();
            provider.ActiveGateCount.Should().Be(0);

            await ((Func<Task>)(async () => await provider.ShredSubjectKeyAsync(new TenantId("t-cancel"), "sub-uncontended", ct: preCanceled.Token)))
                .Should().ThrowAsync<OperationCanceledException>();
            provider.ActiveGateCount.Should().Be(0);
        }

        // 2. Contended WaitAsync cancellation while another task holds the gate
        var holderTask = provider.GetEncryptionKeyAsync(new TenantId("t-cancel"), "sub-contended").AsTask();
        await blockingProtector.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        provider.ActiveGateCount.Should().Be(1);

        using var waiterCts1 = new CancellationTokenSource();
        using var waiterCts2 = new CancellationTokenSource();
        var waiterGet = provider.GetEncryptionKeyAsync(new TenantId("t-cancel"), "sub-contended", waiterCts1.Token).AsTask();
        var waiterShred = provider.ShredSubjectKeyAsync(new TenantId("t-cancel"), "sub-contended", ct: waiterCts2.Token).AsTask();

        waiterCts1.Cancel();
        waiterCts2.Cancel();

        await ((Func<Task>)(async () => await waiterGet)).Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(async () => await waiterShred)).Should().ThrowAsync<OperationCanceledException>();

        // Holder still holds the gate until released
        provider.ActiveGateCount.Should().Be(1);

        blockingProtector.Release();
        var holderDek = await holderTask;
        holderDek.Length.Should().Be(32);

        // Once the holder exits, RefCount reaches 0 and the GateEntry is evicted (no leak)
        provider.ActiveGateCount.Should().Be(0);
    }

    private sealed class SteppingTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class CapturingEnvelopeProtector(IKmsEnvelopeKeyProtector inner) : IKmsEnvelopeKeyProtector
    {
        public byte[] LastWrappedDek { get; private set; } = [];

        public async ValueTask<byte[]> WrapKeyAsync(
            ReadOnlyMemory<byte> plaintextKey,
            ReadOnlyMemory<byte> associatedData,
            CancellationToken cancellationToken = default)
        {
            var wrapped = await inner.WrapKeyAsync(plaintextKey, associatedData, cancellationToken).ConfigureAwait(false);
            LastWrappedDek = wrapped;
            return wrapped;
        }

        public ValueTask<byte[]> UnwrapKeyAsync(
            ReadOnlyMemory<byte> wrappedKey,
            ReadOnlyMemory<byte> associatedData,
            CancellationToken cancellationToken = default) =>
            inner.UnwrapKeyAsync(wrappedKey, associatedData, cancellationToken);
    }

    private sealed class ThrowingEnvelopeProtector : IKmsEnvelopeKeyProtector
    {
        public ValueTask<byte[]> WrapKeyAsync(
            ReadOnlyMemory<byte> plaintextKey,
            ReadOnlyMemory<byte> associatedData,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<byte[]>(new InvalidOperationException("KMS wrap failed"));

        public ValueTask<byte[]> UnwrapKeyAsync(
            ReadOnlyMemory<byte> wrappedKey,
            ReadOnlyMemory<byte> associatedData,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromException<byte[]>(new InvalidOperationException("KMS unwrap failed"));
    }

    private sealed class BlockingEnvelopeProtector(IKmsEnvelopeKeyProtector inner) : IKmsEnvelopeKeyProtector
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Release() => _release.TrySetResult();

        public async ValueTask<byte[]> WrapKeyAsync(
            ReadOnlyMemory<byte> plaintextKey,
            ReadOnlyMemory<byte> associatedData,
            CancellationToken cancellationToken = default)
        {
            _entered.TrySetResult();
            await _release.Task.ConfigureAwait(false);
            return await inner.WrapKeyAsync(plaintextKey, associatedData, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<byte[]> UnwrapKeyAsync(
            ReadOnlyMemory<byte> wrappedKey,
            ReadOnlyMemory<byte> associatedData,
            CancellationToken cancellationToken = default) =>
            inner.UnwrapKeyAsync(wrappedKey, associatedData, cancellationToken);
    }
}
