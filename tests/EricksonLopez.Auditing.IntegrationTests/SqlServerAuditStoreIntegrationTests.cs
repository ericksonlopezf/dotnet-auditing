// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Dapper;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.SqlServer;
using EricksonLopez.Auditing.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MsSql;
using Xunit;

namespace EricksonLopez.Auditing.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class SqlServerAuditStoreIntegrationTests : IAsyncLifetime
{
    private readonly MsSqlContainer _container;
    private SqlServerAuditStore _store = null!;
    private SqlServerAuditIntegrityVerifier _verifier = null!;
    private HmacAuditIntegrityService _hmac = null!;

    public SqlServerAuditStoreIntegrationTests()
    {
        _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
            .Build();
    }

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        await using (var conn = new SqlConnection(_container.GetConnectionString()))
        {
            await conn.OpenAsync();
            foreach (var batch in MigrationScriptLoader.SplitGoBatches(
                         MigrationScriptLoader.Load("EricksonLopez.Auditing.SqlServer", "001_initial_schema.sql")))
            {
                await conn.ExecuteAsync(batch);
            }

            foreach (var batch in MigrationScriptLoader.SplitGoBatches(
                         MigrationScriptLoader.Load("EricksonLopez.Auditing.SqlServer", "002_security_plane_and_impersonation.sql")))
            {
                await conn.ExecuteAsync(batch);
            }
        }

        var services = new ServiceCollection();
        services.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        services.AddSingleton<IAuditHashAlgorithm, HmacSha256AuditHashAlgorithm>();
        services.AddSingleton<HmacAuditIntegrityService>();

        var options = new SqlServerAuditStoreOptions
        {
            ConnectionFactory = () => new SqlConnection(_container.GetConnectionString()),
            Schema = "audit",
            Table = "records"
        };

        var provider = services.BuildServiceProvider();
        _hmac = provider.GetRequiredService<HmacAuditIntegrityService>();
        _store = new SqlServerAuditStore(options);
        _verifier = new SqlServerAuditIntegrityVerifier(options, _hmac);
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

        await using (var conn = new SqlConnection(_container.GetConnectionString()))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("EXEC sys.sp_set_session_context @key = N'TenantId', @value = @T;", new { T = tenant });
            try
            {
                // Append-only trigger rejects direct UPDATE/DELETE
                Func<Task> directUpdate = async () => await conn.ExecuteAsync(
                    "UPDATE audit.records SET integrity_hash = 'tampered' WHERE id = @Id", new { Id = r1.Id });
                await directUpdate.Should().ThrowAsync<SqlException>();

                await conn.ExecuteAsync("DISABLE TRIGGER [audit].[TR_audit_records_append_only] ON [audit].[records];");
                try
                {
                    await conn.ExecuteAsync("UPDATE audit.records SET integrity_hash = 'tampered' WHERE id = @Id", new { Id = r1.Id });
                }
                finally
                {
                    await conn.ExecuteAsync("ENABLE TRIGGER [audit].[TR_audit_records_append_only] ON [audit].[records];");
                }
            }
            finally
            {
                await conn.ExecuteAsync("EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;");
            }
        }

        var result = await _verifier.VerifyChainAsync(tenant, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        result.IsValid.Should().BeFalse();
        result.FirstFailedRecordId.Should().Be(r1.Id);
    }

    [Fact(Timeout = 30000)]
    public async Task SameTimestamp_UuidOrder_KeysetPagination_And_SessionReset_Work_AUD0018_AUD0003()
    {
        var tenantA = "t-sql-order-a";
        var tenantB = "t-sql-order-b";
        var sameTs = new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);

        // Construct UUIDs whose lexical string order differs from SQL Server UNIQUEIDENTIFIER byte-group sorting
        var ids = new[]
        {
            Guid.Parse("11111111-1111-1111-1111-ffffffffffff"),
            Guid.Parse("22222222-2222-2222-2222-000000000001"),
            Guid.Parse("33333333-3333-3333-3333-aaaaaaaaaaaa")
        };

        var records = ids.Select((id, i) => Builders.Build(tenantId: tenantA, resourceId: $"r-{i}") with
        {
            Id = id,
            OccurredAt = sameTs
        }).ToList();

        // Insert out of order
        await _store.AppendBatchAsync(new[] { records[2], records[0], records[1] });
        await _store.AppendAsync(Builders.Build(tenantId: tenantB));

        // PageSize = 1 across 3 pages must follow deterministic CONVERT(CHAR(36), id) order without skipping or looping
        var seen = new List<Guid>();
        await foreach (var r in ((IAuditRecordReader)_store).StreamAsync(new AuditQuery { TenantId = tenantA, PageSize = 1 }))
        {
            seen.Add(r.Id);
        }

        seen.Should().Equal(ids);

        // Verify TenantB query and verifier reset SESSION_CONTEXT cleanly
        var pageB = await _store.QueryAsync(new AuditQuery { TenantId = tenantB });
        pageB.Records.Should().ContainSingle();

        // Pooled connection re-check: SESSION_CONTEXT must be NULL after verifier/query
        await using var verifyConn = new SqlConnection(_container.GetConnectionString());
        await verifyConn.OpenAsync();
        var leaked = await verifyConn.ExecuteScalarAsync<string?>("SELECT CAST(SESSION_CONTEXT(N'TenantId') AS NVARCHAR(128));");
        leaked.Should().BeNull();
    }

    [Fact(Timeout = 30000)]
    public async Task ExtendedSecurityColumns_KeyRotation_TV05_And_TransactionalEnlistment_Work()
    {
        var keyProvider = new RotationTestIntegrityProvider();
        var rotatedHmac = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var rotatedVerifier = new SqlServerAuditIntegrityVerifier(
            new SqlServerAuditStoreOptions { ConnectionFactory = () => new SqlConnection(_container.GetConnectionString()) },
            rotatedHmac);

        var tenant = "t-sql-ext";
        var t0 = new DateTimeOffset(2026, 9, 2, 8, 30, 0, 100, TimeSpan.Zero).AddTicks(2500);
        var built = AuditRecordBuilder.Create()
            .WithOccurredAt(t0)
            .WithTenant(tenant)
            .WithActor(AuditActorType.User, "usr-1", "User 1")
            .WithAction("Create")
            .WithResource("Secret", "s-1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-ms-1")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(new AuditImpersonation("admin-1", "Emergency fix", "CHG-11", "sess-9", AuditActorType.User, "Admin"))
            .WithMetadata("cluster", "eastus2")
            .Build();
        var r1Unsigned = built with { OccurredAt = t0, KeyId = "v1", Context = built.Context with { IdempotencyKey = "idem-ms-1" } };
        var h1 = rotatedHmac.ComputeHash(r1Unsigned, null);
        var r1 = r1Unsigned with { IntegrityHash = h1, PreviousHash = null };

        await using (var conn = new SqlConnection(_container.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await ((ITransactionalAuditStore)_store).AppendAsync(r1, conn, tx);
            await tx.CommitAsync();
        }

        var r2Unsigned = AuditRecordBuilder.BuildDefault(tenant) with { OccurredAt = t0.AddTicks(10), KeyId = "v2" };
        var h2 = rotatedHmac.ComputeHash(r2Unsigned, h1);
        await _store.AppendAsync(r2Unsigned with { IntegrityHash = h2, PreviousHash = h1 });

        var res = await rotatedVerifier.VerifyChainAsync(tenant, t0.AddMinutes(-1), t0.AddMinutes(1));
        res.IsValid.Should().BeTrue();
        res.VerifiedCount.Should().Be(2);

        // Partial window verifies against predecessor r1 (TV-05)
        var partial = await rotatedVerifier.VerifyChainAsync(tenant, t0.AddTicks(5), t0.AddMinutes(1));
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
