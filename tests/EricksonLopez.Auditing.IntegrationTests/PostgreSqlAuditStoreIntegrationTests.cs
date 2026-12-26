// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using AwesomeAssertions;
using Dapper;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.PostgreSql;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace EricksonLopez.Auditing.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class PostgreSqlAuditStoreIntegrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container;
    private PostgreSqlAuditStore _store = null!;
    private PostgreSqlAuditIntegrityVerifier _verifier = null!;
    private HmacAuditIntegrityService _hmac = null!;
    private string _rlsAppConnectionString = null!;

    public PostgreSqlAuditStoreIntegrationTests()
    {
        _container = new PostgreSqlBuilder("postgres:15-alpine")
            .Build();
    }

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        await using (var conn = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await conn.OpenAsync();

            var sql001 = MigrationScriptLoader.Load("EricksonLopez.Auditing.PostgreSql", "001_initial_schema.sql");
            await using (var cmd1 = new NpgsqlCommand(sql001, conn))
            {
                await cmd1.ExecuteNonQueryAsync();
            }

            // Re-run 002 idempotently to verify upgrade migration safety
            var sql002 = MigrationScriptLoader.Load("EricksonLopez.Auditing.PostgreSql", "002_security_plane_and_impersonation.sql");
            await using (var cmd2 = new NpgsqlCommand(sql002, conn))
            {
                await cmd2.ExecuteNonQueryAsync();
            }

            // Provision non-superuser role inheriting audit_app_role so FORCE RLS policies are enforced cleanly
            await conn.ExecuteAsync("""
                DO $$ BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'audit_test_app') THEN
                        CREATE USER audit_test_app WITH PASSWORD 'audit_test_pw' IN ROLE audit_app_role;
                    END IF;
                END $$;
                """);
        }

        var builder = new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Username = "audit_test_app",
            Password = "audit_test_pw"
        };
        _rlsAppConnectionString = builder.ConnectionString;

        var services = new ServiceCollection();
        services.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        services.AddSingleton<IAuditHashAlgorithm, HmacSha256AuditHashAlgorithm>();
        services.AddSingleton<HmacAuditIntegrityService>();

        var options = new PostgreSqlAuditStoreOptions
        {
            ConnectionFactory = () => new NpgsqlConnection(_rlsAppConnectionString),
            Schema = "audit",
            Table = "records"
        };

        var provider = services.BuildServiceProvider();
        _hmac = provider.GetRequiredService<HmacAuditIntegrityService>();
        _store = new PostgreSqlAuditStore(options);
        _verifier = new PostgreSqlAuditIntegrityVerifier(options, _hmac);
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
    }

    [Fact(Timeout = 30000)]
    public async Task AppendAndQuery_WithChanges_Succeeds()
    {
        var record = Builders.Build(tenantId: "tenant-changes") with
        {
            Changes = new List<AuditChange>
            {
                new AuditChange("Status", "Pending", "Active"),
                AuditChange.Redacted("SecretKey")
            }
        };

        await _store.AppendAsync(record);

        var page = await _store.QueryAsync(new AuditQuery { TenantId = "tenant-changes" });
        page.Records.Should().HaveCount(1);

        var fetched = page.Records[0];
        fetched.Changes.Should().HaveCount(2);
        fetched.Changes![0].Field.Should().Be("Status");
        fetched.Changes[0].OldValue.Should().Be("Pending");
        fetched.Changes[0].NewValue.Should().Be("Active");
        fetched.Changes[1].IsRedacted.Should().BeTrue();
    }

    [Fact(Timeout = 30000)]
    public async Task AppendBatchAsync_ValidRecords_Succeeds()
    {
        var tenant = "t-batch";
        var r1 = Builders.Build(tenantId: tenant);
        var r2 = Builders.Build(tenantId: tenant);
        var r3 = Builders.Build(tenantId: tenant);

        await _store.AppendBatchAsync(new[] { r1, r2, r3 });

        var page = await _store.QueryAsync(new AuditQuery { TenantId = tenant });
        page.Records.Should().HaveCount(3);
    }

    [Fact(Timeout = 30000)]
    public async Task AppendBatchAsync_UnnestTypedArrays_BaseAndExtended_WithRlsIsolation_Succeeds()
    {
        var tenantExt = "t-unnest-ext";
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);
        var recordsExt = new List<AuditRecord>(25);
        for (int i = 0; i < 25; i++)
        {
            var builder = AuditRecordBuilder.Create()
                .WithOccurredAt(t0.AddMilliseconds(i * 10))
                .WithTenant(tenantExt)
                .WithSource("BatchWorker")
                .WithActor(i % 2 == 0 ? AuditActorType.User : AuditActorType.Service, $"actor-{i}", i % 2 == 0 ? $"User {i}" : null)
                .WithAction(AuditAction.Update)
                .WithResource("Invoice", $"inv-{i}")
                .WithExecutionPlane(AuditExecutionPlane.Tenant)
                .WithOrganizationId(i % 3 == 0 ? "org-1" : null)
                .WithSecurityClassification(i % 5 == 0 ? AuditSecurityClassification.SecuritySensitive : AuditSecurityClassification.Standard);

            if (i % 4 == 0)
            {
                builder.WithImpersonation(new AuditImpersonation("sup-1", "Batch check", $"TKT-{i}", $"sess-{i}", AuditActorType.User, "Support"))
                       .WithMetadata("batchIndex", i.ToString(System.Globalization.CultureInfo.InvariantCulture))
                       .AddChange("Status", "Open", "Closed");
            }

            recordsExt.Add(builder.Build());
        }

        await _store.AppendBatchAsync(recordsExt);

        var queriedExt = await _store.QueryAsync(new AuditQuery { TenantId = tenantExt, PageSize = 100 });
        queriedExt.Records.Should().HaveCount(25);
        queriedExt.Records[0].Impersonation.Should().NotBeNull();
        queriedExt.Records[0].Context.Metadata.Should().ContainKey("batchIndex");
        queriedExt.Records[0].Changes.Should().ContainSingle();
        queriedExt.Records[1].Impersonation.Should().BeNull();
        queriedExt.Records[1].Context.Metadata.Should().BeNull();
        queriedExt.Records[1].Changes.Should().BeNull();

        // Cross-tenant RLS isolation: querying from another tenant returns 0 rows
        var crossTenant = await _store.QueryAsync(new AuditQuery { TenantId = "t-unnest-other", PageSize = 100 });
        crossTenant.Records.Should().BeEmpty();

        // Base-schema UNNEST path (IncludeExtendedSecurityColumns = false)
        var baseStore = new PostgreSqlAuditStore(new PostgreSqlAuditStoreOptions
        {
            ConnectionFactory = () => new NpgsqlConnection(_rlsAppConnectionString),
            IncludeExtendedSecurityColumns = false
        });
        var tenantBase = "t-unnest-base";
        var baseRecords = new[]
        {
            AuditRecordBuilder.Create().WithTenant(tenantBase).WithAction(AuditAction.Create).WithResource("Order", "o-1").AddChange("Amt", "1", "2").Build(),
            AuditRecordBuilder.Create().WithTenant(tenantBase).WithAction(AuditAction.Read).WithResource("Order", "o-2").Build()
        };
        await baseStore.AppendBatchAsync(baseRecords);

        var queriedBase = await baseStore.QueryAsync(new AuditQuery { TenantId = tenantBase, PageSize = 10 });
        queriedBase.Records.Should().HaveCount(2);
    }

    [Fact(Timeout = 30000)]
    public async Task VerifyChain_ValidChain_ReturnsTrue()
    {
        var tenant = "t-chain";
        var r1 = Builders.Build(tenantId: tenant);
        var hash1 = _hmac.ComputeHash(r1, null);
        r1 = r1 with { IntegrityHash = hash1, PreviousHash = null };

        var r2 = Builders.Build(tenantId: tenant) with { OccurredAt = r1.OccurredAt.AddSeconds(1), PreviousHash = hash1 };
        var hash2 = _hmac.ComputeHash(r2, hash1);
        r2 = r2 with { IntegrityHash = hash2 };

        var r3 = Builders.Build(tenantId: tenant) with { OccurredAt = r1.OccurredAt.AddSeconds(2), PreviousHash = hash2 };
        var hash3 = _hmac.ComputeHash(r3, hash2);
        r3 = r3 with { IntegrityHash = hash3 };

        await _store.AppendBatchAsync(new[] { r1, r2, r3 });

        var result = await _verifier.VerifyChainAsync(tenant, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        result.IsValid.Should().BeTrue();
        result.VerifiedCount.Should().Be(3);
    }

    [Fact(Timeout = 30000)]
    public async Task AppendOnlyTrigger_BlocksUpdate_And_VerifyChain_BrokenChain_ReturnsFalse()
    {
        var tenant = "t-broken";
        var r1 = Builders.Build(tenantId: tenant);
        var hash1 = _hmac.ComputeHash(r1, null);
        r1 = r1 with { IntegrityHash = hash1, PreviousHash = null };

        var r2 = Builders.Build(tenantId: tenant) with { OccurredAt = r1.OccurredAt.AddSeconds(1), PreviousHash = hash1 };
        var hash2 = _hmac.ComputeHash(r2, hash1);
        r2 = r2 with { IntegrityHash = hash2 };

        await _store.AppendBatchAsync(new[] { r1, r2 });

        await using (var conn = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await conn.OpenAsync();

            // Append-only trigger rejects direct UPDATE/DELETE
            Func<Task> directUpdate = async () => await conn.ExecuteAsync(
                "UPDATE audit.records SET integrity_hash = 'tampered' WHERE id = @Id", new { Id = r1.Id });
            await directUpdate.Should().ThrowAsync<PostgresException>();

            // Simulate rogue DBA disabling trigger to tamper, then re-enabling
            await conn.ExecuteAsync("ALTER TABLE audit.records DISABLE TRIGGER tr_audit_records_append_only;");
            try
            {
                await conn.ExecuteAsync("UPDATE audit.records SET integrity_hash = 'tampered' WHERE id = @Id", new { Id = r1.Id });
            }
            finally
            {
                await conn.ExecuteAsync("ALTER TABLE audit.records ENABLE TRIGGER tr_audit_records_append_only;");
            }
        }

        var result = await _verifier.VerifyChainAsync(tenant, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        result.IsValid.Should().BeFalse();
        result.FirstFailedRecordId.Should().Be(r1.Id);
    }

    [Fact(Timeout = 30000)]
    public async Task IpAddress_NullBytes_ExtendedSecurityColumns_And_KeyRotation_RoundTripAndVerify()
    {
        var keyProvider = new RotationTestIntegrityProvider();
        var rotatedHmac = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var rotatedVerifier = new PostgreSqlAuditIntegrityVerifier(
            new PostgreSqlAuditStoreOptions { ConnectionFactory = () => new NpgsqlConnection(_rlsAppConnectionString) },
            rotatedHmac);

        var tenant = "t-pg-parity";
        var t0 = new DateTimeOffset(2026, 8, 15, 10, 0, 0, 500, TimeSpan.Zero).AddTicks(1230);
        var built1 = AuditRecordBuilder.Create()
            .WithOccurredAt(t0)
            .WithTenant(tenant)
            .WithActor(AuditActorType.User, "usr-1", "Alice\0Smith")
            .WithAction("Update")
            .WithResource("Doc", "d-1")
            .WithIpAddress("192.168.1.10")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-pg-1")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(new AuditImpersonation("admin-1", "Incident", "INC-77", "sess-1", AuditActorType.User, "Admin"))
            .WithMetadata("region", "eu-central-1")
            .Build();
        var r1Unsigned = built1 with
        {
            OccurredAt = t0,
            KeyId = "v1",
            Actor = built1.Actor with { DisplayName = "AliceSmith" }, // strip \0 before HMAC or test store \0 safety
            Context = built1.Context with { IdempotencyKey = "idem-pg-1" }
        };
        var h1 = rotatedHmac.ComputeHash(r1Unsigned, null);
        var r1 = r1Unsigned with { IntegrityHash = h1, PreviousHash = null };

        var r2Unsigned = AuditRecordBuilder.BuildDefault(tenant) with
        {
            OccurredAt = t0.AddTicks(100),
            KeyId = "v2"
        };
        var h2 = rotatedHmac.ComputeHash(r2Unsigned, h1);
        var r2 = r2Unsigned with { IntegrityHash = h2, PreviousHash = h1 };

        await _store.AppendBatchAsync(new[] { r1, r2 });

        // IpAddress must NOT contain '/32'
        var page = await _store.QueryAsync(new AuditQuery { TenantId = tenant, PageSize = 10 });
        page.Records.Should().HaveCount(2);
        page.Records[0].Context.IpAddress.Should().Be("192.168.1.10");
        page.Records[0].KeyId.Should().Be("v1");
        page.Records[0].Context.OrganizationId.Should().Be("org-pg-1");
        page.Records[0].Impersonation!.TicketReference.Should().Be("INC-77");

        // \0 null byte payload does not crash with PostgresException 22021
        var nulRecord = AuditRecordBuilder.BuildDefault(tenant) with
        {
            Actor = new AuditActor(AuditActorType.User, "usr-nul", "Bad\0Name"),
            ErrorCode = "ERR\0CODE"
        };
        await _store.AppendAsync(nulRecord);

        // Key rotation verification (TV-16) and partial window verification (TV-05)
        var verifyAll = await rotatedVerifier.VerifyChainAsync(tenant, t0.AddMinutes(-1), t0.AddMinutes(1));
        verifyAll.IsValid.Should().BeTrue();
        verifyAll.VerifiedCount.Should().Be(2);

        var verifyPartial = await rotatedVerifier.VerifyChainAsync(tenant, t0.AddTicks(50), t0.AddMinutes(1));
        verifyPartial.IsValid.Should().BeTrue();
        verifyPartial.VerifiedCount.Should().Be(1);

        // StreamAsync across multiple pages with sub-ms ticks
        var streamed = new List<AuditRecord>();
        await foreach (var item in ((IAuditRecordReader)_store).StreamAsync(new AuditQuery { TenantId = tenant, PageSize = 1 }))
        {
            streamed.Add(item);
        }
        streamed.Should().HaveCount(3);
    }

    [Fact(Timeout = 30000)]
    public async Task ChainForkProtection_RejectsDuplicatePreviousHash_And_DuplicateGenesis_TV13()
    {
        var tenant = "t-pg-tv13";
        var r1 = Builders.Build(tenantId: tenant);
        var h1 = _hmac.ComputeHash(r1, null);
        await _store.AppendAsync(r1 with { IntegrityHash = h1, PreviousHash = null });

        // Duplicate signed genesis (even in a different partition/month!) must fail via audit.chain_links
        var rGenesisDup = Builders.Build(tenantId: tenant) with { OccurredAt = r1.OccurredAt.AddMonths(2) };
        var hDup = _hmac.ComputeHash(rGenesisDup, null);
        Func<Task> dupGenesis = async () => await _store.AppendAsync(rGenesisDup with { IntegrityHash = hDup, PreviousHash = null });
        await dupGenesis.Should().ThrowAsync<PostgresException>();

        var r2 = Builders.Build(tenantId: tenant) with { OccurredAt = r1.OccurredAt.AddSeconds(1), PreviousHash = h1 };
        var h2 = _hmac.ComputeHash(r2, h1);
        await _store.AppendAsync(r2 with { IntegrityHash = h2 });

        var rFork = Builders.Build(tenantId: tenant) with { OccurredAt = r1.OccurredAt.AddMonths(1), PreviousHash = h1 };
        var hFork = _hmac.ComputeHash(rFork, h1);
        Func<Task> forkAct = async () => await _store.AppendAsync(rFork with { IntegrityHash = hFork });
        await forkAct.Should().ThrowAsync<PostgresException>();
    }

    [Fact(Timeout = 30000)]
    public async Task Rls_WithoutSessionGuc_ReturnsZeroRows_And_TransactionalEnlistmentWorks()
    {
        var tenant = "t-pg-rls";
        var rec = Builders.Build(tenantId: tenant);
        await _store.AppendAsync(rec);

        // Direct query on audit.records as audit_test_app without SET audit.tenant_id returns 0 rows
        await using (var conn = new NpgsqlConnection(_rlsAppConnectionString))
        {
            await conn.OpenAsync();
            var rows = await conn.QueryAsync<Guid>("SELECT id FROM audit.records WHERE tenant_id = @T", new { T = tenant });
            rows.Should().BeEmpty();

            // ITransactionalAuditStore enlisted transaction
            await using var tx = await conn.BeginTransactionAsync();
            var enlisted = Builders.Build(tenantId: tenant);
            await ((ITransactionalAuditStore)_store).AppendAsync(enlisted, conn, tx);
            await tx.CommitAsync();
        }

        var queried = await _store.QueryAsync(new AuditQuery { TenantId = tenant });
        queried.Records.Should().HaveCount(2);
    }

    [Fact(Timeout = 30000)]
    public async Task KmsKeyProvider_MultiTenantIsolation_And_CrossInstanceShred_Works()
    {
        var kek = RandomNumberGenerator.GetBytes(32);
        var master = RandomNumberGenerator.GetBytes(32);
        using var protector = new LocalAesGcmEnvelopeKeyProtector(kek);

        var kmsOptions1 = new PostgreSqlKmsAuditKeyOptions
        {
            ConnectionString = _rlsAppConnectionString,
            IntegrityMasterKey = master,
            DekCacheTtl = TimeSpan.FromMinutes(5),
            VerifyShredOnCacheHit = true
        };
        var kmsOptions2 = new PostgreSqlKmsAuditKeyOptions
        {
            ConnectionString = _rlsAppConnectionString,
            IntegrityMasterKey = master,
            DekCacheTtl = TimeSpan.FromMinutes(5),
            VerifyShredOnCacheHit = true
        };

        using var instance1 = new PostgreSqlKmsAuditKeyProvider(kmsOptions1, protector);
        using var instance2 = new PostgreSqlKmsAuditKeyProvider(kmsOptions2, protector);

        var keyA = await instance1.GetEncryptionKeyAsync("tenant-alpha", "subject-shared");
        var keyB = await instance1.GetEncryptionKeyAsync("tenant-beta", "subject-shared");
        keyA.ToArray().Should().NotEqual(keyB.ToArray());

        // Populate instance2 cache for tenant-alpha / subject-shared
        var cachedA = await instance2.GetEncryptionKeyAsync("tenant-alpha", "subject-shared");
        cachedA.ToArray().Should().Equal(keyA.ToArray());

        // Shred tenant-alpha/subject-shared on instance1
        var userId = Guid.NewGuid();
        await instance1.ShredSubjectKeyAsync((TenantId)"tenant-alpha", "subject-shared", userId, "GDPR Art. 17 request");

        // Physical erasure verification in DB
        await using (var conn = new NpgsqlConnection(_container.GetConnectionString()))
        {
            await conn.OpenAsync();
            var wrappedLen = await conn.ExecuteScalarAsync<int>(
                "SELECT OCTET_LENGTH(wrapped_dek) FROM audit.subject_encryption_keys WHERE tenant_id = 'tenant-alpha' AND subject_id = 'subject-shared'");
            wrappedLen.Should().Be(0);
        }

        // Cross-instance shred invalidation: instance2 immediately throws AuditKeyShreddedException
        Func<Task> accessShredded = async () => await instance2.GetEncryptionKeyAsync("tenant-alpha", "subject-shared");
        await accessShredded.Should().ThrowAsync<AuditKeyShreddedException>();

        // tenant-beta / subject-shared remains completely unaffected
        var stillActiveB = await instance2.GetEncryptionKeyAsync("tenant-beta", "subject-shared");
        stillActiveB.ToArray().Should().Equal(keyB.ToArray());
    }

    private sealed class RotationTestIntegrityProvider : IAuditIntegrityProvider
    {
        public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId) => new byte[] { 20, 21, 22, 23 };

        public string? GetCurrentKeyId(TenantId tenantId) => "v2";

        public ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId) =>
            keyId == "v1" ? new byte[] { 10, 11, 12, 13 } : new byte[] { 20, 21, 22, 23 };
    }
}
