// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Dapper;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Oracle;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using Oracle.ManagedDataAccess.Client;
using Xunit;

namespace EricksonLopez.Auditing.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class OracleAuditStoreIntegrationTests : IClassFixture<OracleFixture>
{
    private readonly OracleFixture _fixture;
    private readonly OracleAuditStore _store;
    private readonly OracleAuditIntegrityVerifier _verifier;
    private readonly HmacAuditIntegrityService _hmac;

    public OracleAuditStoreIntegrationTests(OracleFixture fixture)
    {
        _fixture = fixture;
        var services = new ServiceCollection();
        services.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        services.AddSingleton<IAuditHashAlgorithm, HmacSha256AuditHashAlgorithm>();
        services.AddSingleton<HmacAuditIntegrityService>();

        var options = new OracleAuditStoreOptions
        {
            ConnectionFactory = () => new OracleConnection(fixture.Container.GetConnectionString()),
            Schema = string.Empty,
            Table = "AUDIT_RECORDS"
        };

        var provider = services.BuildServiceProvider();
        _hmac = provider.GetRequiredService<HmacAuditIntegrityService>();
        _store = new OracleAuditStore(options);
        _verifier = new OracleAuditIntegrityVerifier(options, _hmac);
    }

    [Fact(Timeout = 300000)]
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

    [Fact(Timeout = 300000)]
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

    [Fact(Timeout = 300000)]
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

    [Fact(Timeout = 300000)]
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

        await using (var conn = new OracleConnection(_fixture.Container.GetConnectionString()))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("BEGIN DBMS_SESSION.SET_IDENTIFIER(:T); END;", new { T = tenant });
            try
            {
                // Append-only trigger rejects direct UPDATE/DELETE
                Func<Task> directUpdate = async () => await conn.ExecuteAsync(
                    "UPDATE AUDIT_RECORDS SET INTEGRITY_HASH = 'tampered' WHERE ID = :Id", new { Id = r1.Id.ToString("D") });
                await directUpdate.Should().ThrowAsync<OracleException>();

                await conn.ExecuteAsync("ALTER TRIGGER TR_AUDIT_RECORDS_APPEND_ONLY DISABLE");
                try
                {
                    await conn.ExecuteAsync("UPDATE AUDIT_RECORDS SET INTEGRITY_HASH = 'tampered' WHERE ID = :Id", new { Id = r1.Id.ToString("D") });
                }
                finally
                {
                    await conn.ExecuteAsync("ALTER TRIGGER TR_AUDIT_RECORDS_APPEND_ONLY ENABLE");
                }
            }
            finally
            {
                await conn.ExecuteAsync("BEGIN DBMS_SESSION.CLEAR_IDENTIFIER(); END;");
            }
        }

        var result = await _verifier.VerifyChainAsync(tenant, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        result.IsValid.Should().BeFalse();
        result.FirstFailedRecordId.Should().Be(r1.Id);
    }

    [Fact(Timeout = 300000)]
    public async Task EmptyStringVsNull_VpdFailClosed_UtcCursor_And_ExtendedSecurity_Work()
    {
        var tenant = "t-oracle-ext";
        var t0 = new DateTimeOffset(2026, 9, 4, 9, 10, 11, 222, TimeSpan.Zero).AddTicks(3330);

        var built1 = AuditRecordBuilder.Create()
            .WithOccurredAt(t0)
            .WithTenant(tenant)
            .WithActor(AuditActorType.User, "usr-1", "")
            .WithAction("Create")
            .WithResource("Contract", "c-1")
            .WithCorrelationId("")
            .WithErrorCode(null)
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-ora-1")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(new AuditImpersonation("admin-1", "Support", "TKT-88", "sess-2", AuditActorType.User, ""))
            .WithMetadata("region", "ap-south-1")
            .Build();

        var r1Unsigned = built1 with { OccurredAt = t0, KeyId = "v1", Context = built1.Context with { IdempotencyKey = "idem-ora-1" } };
        var h1 = _hmac.ComputeHash(r1Unsigned, null);
        var r1 = r1Unsigned with { IntegrityHash = h1, PreviousHash = null };

        var r2Unsigned = Builders.Build(tenantId: tenant) with { OccurredAt = t0.AddTicks(100), KeyId = "v1" };
        var h2 = _hmac.ComputeHash(r2Unsigned, h1);
        var r2 = r2Unsigned with { IntegrityHash = h2, PreviousHash = h1 };

        await _store.AppendBatchAsync(new[] { r1, r2 });

        // Empty strings preserved vs NULL, sub-ms UTC cursor & lowercase 'D' ID
        var streamed = new List<AuditRecord>();
        await foreach (var item in ((IAuditRecordReader)_store).StreamAsync(new AuditQuery { TenantId = tenant, PageSize = 1 }))
        {
            streamed.Add(item);
        }

        streamed.Should().HaveCount(2);
        streamed[0].Actor.DisplayName.Should().Be(string.Empty);
        streamed[0].Context.CorrelationId.Should().Be(string.Empty);
        streamed[0].ErrorCode.Should().BeNull();
        streamed[0].Impersonation!.ImpersonatorDisplayName.Should().Be(string.Empty);
        streamed[0].KeyId.Should().Be("v1");
        streamed[0].Context.OrganizationId.Should().Be("org-ora-1");
        streamed[1].Id.Should().Be(r2.Id);

        // HMAC verifies bit-for-bit even with "" vs NULL fields
        var ver = await _verifier.VerifyChainAsync(tenant, t0.AddMinutes(-1), t0.AddMinutes(1));
        ver.IsValid.Should().BeTrue();
        ver.VerifiedCount.Should().Be(2);

        // Fail-closed VPD returns 0 rows without CLIENT_IDENTIFIER
        await using var rawConn = new OracleConnection(_fixture.Container.GetConnectionString());
        await rawConn.OpenAsync();
        var vpdFilteredCount = await rawConn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM AUDIT_RECORDS WHERE TENANT_ID = :T", new { T = tenant });
        vpdFilteredCount.Should().Be(0);
    }
}
