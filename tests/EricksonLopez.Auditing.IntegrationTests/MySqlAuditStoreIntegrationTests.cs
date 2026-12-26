// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Dapper;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.MySql;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;
using Testcontainers.MySql;
using Xunit;

namespace EricksonLopez.Auditing.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class MySqlAuditStoreIntegrationTests : IAsyncLifetime
{
    private readonly MySqlContainer _container;
    private MySqlAuditStore _store = null!;
    private MySqlAuditIntegrityVerifier _verifier = null!;
    private HmacAuditIntegrityService _hmac = null!;
    private string _connectionString = null!;

    public MySqlAuditStoreIntegrationTests()
    {
        _container = new MySqlBuilder("mysql:8.0")
            .WithCommand("--log-bin-trust-function-creators=1")
            .Build();
    }

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _connectionString = _container.GetConnectionString() + ";Allow User Variables=true";

        await using (var conn = new MySqlConnection(_connectionString))
        {
            await conn.OpenAsync();

            var sql001 = MigrationScriptLoader.Load("EricksonLopez.Auditing.MySql", "001_initial_schema.sql");
            await using var cmd1 = new MySqlCommand(sql001, conn);
            await cmd1.ExecuteNonQueryAsync();
        }

        var services = new ServiceCollection();
        services.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        services.AddSingleton<IAuditHashAlgorithm, HmacSha256AuditHashAlgorithm>();
        services.AddSingleton<HmacAuditIntegrityService>();

        var options = new MySqlAuditStoreOptions
        {
            ConnectionFactory = () => new MySqlConnection(_connectionString),
            Table = "audit_records"
        };

        var provider = services.BuildServiceProvider();
        _hmac = provider.GetRequiredService<HmacAuditIntegrityService>();
        _store = new MySqlAuditStore(options);
        _verifier = new MySqlAuditIntegrityVerifier(options, _hmac);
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

        await using (var conn = new MySqlConnection(_connectionString))
        {
            await conn.OpenAsync();

            // Append-only trigger blocks UPDATE/DELETE
            Func<Task> directUpdate = async () => await conn.ExecuteAsync(
                "UPDATE audit_records SET integrity_hash = 'tampered' WHERE id = @Id", new { Id = r1.Id.ToString("D") });
            await directUpdate.Should().ThrowAsync<MySqlException>();

            await conn.ExecuteAsync("DROP TRIGGER IF EXISTS `tr_audit_records_no_update`;");
            try
            {
                await conn.ExecuteAsync("UPDATE audit_records SET integrity_hash = 'tampered' WHERE id = @Id", new { Id = r1.Id.ToString("D") });
            }
            finally
            {
                await conn.ExecuteAsync("""
                    CREATE TRIGGER `tr_audit_records_no_update`
                    BEFORE UPDATE ON `audit_records`
                    FOR EACH ROW
                    SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Audit records are immutable and append-only.';
                    """);
            }
        }

        var result = await _verifier.VerifyChainAsync(tenant, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        result.IsValid.Should().BeFalse();
        result.FirstFailedRecordId.Should().Be(r1.Id);
    }

    [Fact(Timeout = 30000)]
    public async Task CaseSensitiveTenantCollation_IsolatesTenantA_From_Tenanta_AUD0001()
    {
        var recUpper = Builders.Build(tenantId: "TenantA", resourceId: "upper-1");
        var recLower = Builders.Build(tenantId: "tenanta", resourceId: "lower-1");

        var hUpper = _hmac.ComputeHash(recUpper, null);
        var hLower = _hmac.ComputeHash(recLower, null);

        // Both tenants must be allowed independent genesis records without colliding on ix_audit_genesis!
        await _store.AppendAsync(recUpper with { IntegrityHash = hUpper, PreviousHash = null });
        await _store.AppendAsync(recLower with { IntegrityHash = hLower, PreviousHash = null });

        var resUpper = await _store.QueryAsync(new AuditQuery { TenantId = "TenantA" });
        var resLower = await _store.QueryAsync(new AuditQuery { TenantId = "tenanta" });

        resUpper.Records.Should().ContainSingle();
        resUpper.Records[0].Resource.Id.Should().Be("upper-1");

        resLower.Records.Should().ContainSingle();
        resLower.Records[0].Resource.Id.Should().Be("lower-1");

        var verUpper = await _verifier.VerifyChainAsync("TenantA", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var verLower = await _verifier.VerifyChainAsync("tenanta", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        verUpper.IsValid.Should().BeTrue();
        verUpper.VerifiedCount.Should().Be(1);
        verLower.IsValid.Should().BeTrue();
        verLower.VerifiedCount.Should().Be(1);
    }

    [Fact(Timeout = 30000)]
    public async Task ExtendedSecurityColumns_KeyRotation_TV05_And_TransactionalEnlistment_Work()
    {
        var keyProvider = new RotationTestIntegrityProvider();
        var rotatedHmac = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var rotatedVerifier = new MySqlAuditIntegrityVerifier(
            new MySqlAuditStoreOptions { ConnectionFactory = () => new MySqlConnection(_connectionString) },
            rotatedHmac);

        var tenant = "t-mysql-ext";
        var t0 = new DateTimeOffset(2026, 9, 3, 14, 15, 0, 123, TimeSpan.Zero);
        var built = AuditRecordBuilder.Create()
            .WithOccurredAt(t0)
            .WithTenant(tenant)
            .WithActor(AuditActorType.User, "usr-1", "User 1")
            .WithAction("Create")
            .WithResource("Doc", "m-1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-mysql-1")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(new AuditImpersonation("admin-1", "Ticket", "SUP-9", "sess-3", AuditActorType.User, "Admin"))
            .WithMetadata("dc", "eu1")
            .Build();
        var r1Unsigned = built with { OccurredAt = t0, KeyId = "v1", Context = built.Context with { IdempotencyKey = "idem-mysql-1" } };
        var h1 = rotatedHmac.ComputeHash(r1Unsigned, null);
        var r1 = r1Unsigned with { IntegrityHash = h1, PreviousHash = null };

        await using (var conn = new MySqlConnection(_connectionString))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await ((ITransactionalAuditStore)_store).AppendAsync(r1, conn, tx);
            await tx.CommitAsync();
        }

        var r2Unsigned = AuditRecordBuilder.BuildDefault(tenant) with { OccurredAt = t0.AddMilliseconds(10), KeyId = "v2" };
        var h2 = rotatedHmac.ComputeHash(r2Unsigned, h1);
        await _store.AppendAsync(r2Unsigned with { IntegrityHash = h2, PreviousHash = h1 });

        var verify = await rotatedVerifier.VerifyChainAsync(tenant, t0.AddMinutes(-1), t0.AddMinutes(1));
        verify.IsValid.Should().BeTrue();
        verify.VerifiedCount.Should().Be(2);

        var partial = await rotatedVerifier.VerifyChainAsync(tenant, t0.AddMilliseconds(5), t0.AddMinutes(1));
        partial.IsValid.Should().BeTrue();
        partial.VerifiedCount.Should().Be(1);
    }

    private sealed class RotationTestIntegrityProvider : IAuditIntegrityProvider
    {
        public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId) => new byte[] { 20, 21, 22, 23 };

        public string? GetCurrentKeyId(TenantId tenantId) => "v2";

        public ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId) =>
            keyId == "v1" ? new byte[] { 10, 11, 12, 13 } : new byte[] { 20, 21, 22, 23 };
    }
}
