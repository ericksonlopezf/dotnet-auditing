// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeAssertions;
using Dapper;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Dapper;
using EricksonLopez.Auditing.EntityFrameworkCore;
using EricksonLopez.Auditing.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace EricksonLopez.Auditing.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class DapperAndEfCoreIntegrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _pgContainer = new PostgreSqlBuilder("postgres:15-alpine")
        .Build();

    public async Task InitializeAsync()
    {
        await _pgContainer.StartAsync();

        await using var conn = new NpgsqlConnection(_pgContainer.GetConnectionString());
        await conn.OpenAsync();
        await conn.ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS dapper_audit_records (
                id                          UUID        PRIMARY KEY,
                occurred_at                 TIMESTAMPTZ NOT NULL,
                tenant_id                   TEXT        NOT NULL,
                source                      TEXT        NOT NULL,
                actor_type                  SMALLINT    NOT NULL,
                actor_id                    TEXT        NOT NULL,
                actor_name                  TEXT        NULL,
                action_code                 TEXT        NOT NULL,
                resource_type               TEXT        NOT NULL,
                resource_id                 TEXT        NOT NULL,
                aggregate_type              TEXT        NULL,
                aggregate_id                TEXT        NULL,
                outcome                     SMALLINT    NOT NULL,
                error_code                  TEXT        NULL,
                correlation_id              TEXT        NULL,
                causation_id                TEXT        NULL,
                request_id                  TEXT        NULL,
                ip_address                  VARCHAR(45) NULL,
                user_agent                  TEXT        NULL,
                idempotency_key             TEXT        NULL,
                execution_plane             SMALLINT    NOT NULL DEFAULT 0,
                organization_id             TEXT        NULL,
                security_classification     SMALLINT    NOT NULL DEFAULT 0,
                impersonator_type           SMALLINT    NULL,
                impersonator_id             TEXT        NULL,
                impersonator_name           TEXT        NULL,
                impersonation_justification TEXT        NULL,
                impersonation_ticket        TEXT        NULL,
                impersonation_session_id    TEXT        NULL,
                metadata_json               TEXT        NULL,
                changes_json                TEXT        NULL,
                integrity_hash              TEXT        NULL,
                previous_hash               TEXT        NULL,
                key_id                      TEXT        NULL
            );
            """);
    }

    public async Task DisposeAsync()
    {
        await _pgContainer.DisposeAsync();
    }

    [Fact(Timeout = 30000)]
    public async Task Dapper_PostgreSqlEndToEnd_BothDialects_Transactional_And_Verifier_Work()
    {
        var stdOptions = new DapperAuditStoreOptions
        {
            ConnectionFactory = () => new NpgsqlConnection(_pgContainer.GetConnectionString()),
            Table = "dapper_audit_records",
            Dialect = DapperSqlDialect.StandardLimit
        };

        var ansiOptions = new DapperAuditStoreOptions
        {
            ConnectionFactory = () => new NpgsqlConnection(_pgContainer.GetConnectionString()),
            Table = "dapper_audit_records",
            Dialect = DapperSqlDialect.AnsiFetchFirst
        };

        var store = new DapperAuditStore(stdOptions);
        var ansiStore = new DapperAuditStore(ansiOptions);
        var hmac = new HmacAuditIntegrityService(new RotationTestIntegrityProvider(), new HmacSha256AuditHashAlgorithm());
        var verifier = new DapperAuditIntegrityVerifier(ansiOptions, hmac);

        var t0 = new DateTimeOffset(2026, 9, 6, 10, 0, 0, TimeSpan.Zero);
        var built = AuditRecordBuilder.Create()
            .WithOccurredAt(t0)
            .WithTenant("tenant-dapper-int")
            .WithActor(AuditActorType.User, "usr-1", "Alice")
            .WithAction("Create")
            .WithResource("Policy", "pol-1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-dapper-1")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(new AuditImpersonation("admin-1", "Support", "SUP-1", "sess-1", AuditActorType.User, "Admin"))
            .WithMetadata("env", "prod")
            .Build();
        var r1Unsigned = built with { OccurredAt = t0, KeyId = "v1", Context = built.Context with { IdempotencyKey = "idem-dap-1" } };
        var h1 = hmac.ComputeHash(r1Unsigned, null);
        var r1 = r1Unsigned with { IntegrityHash = h1, PreviousHash = null };

        await using (var conn = new NpgsqlConnection(_pgContainer.GetConnectionString()))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await store.AppendAsync(r1, conn, tx);
            await tx.CommitAsync();
        }

        var r2Unsigned = AuditRecordBuilder.BuildDefault("tenant-dapper-int") with { OccurredAt = t0.AddSeconds(1), KeyId = "v2" };
        var h2 = hmac.ComputeHash(r2Unsigned, h1);
        var r2 = r2Unsigned with { IntegrityHash = h2, PreviousHash = h1 };

        var r3Unsigned = AuditRecordBuilder.BuildDefault("tenant-dapper-int") with { OccurredAt = t0.AddSeconds(2), KeyId = "v2" };
        var h3 = hmac.ComputeHash(r3Unsigned, h2);
        var r3 = r3Unsigned with { IntegrityHash = h3, PreviousHash = h2 };

        await store.AppendBatchAsync(new[] { r2, r3 });

        var fetched = await ansiStore.GetByIdAsync(r1.Id, "tenant-dapper-int");
        fetched.Should().NotBeNull();
        fetched!.KeyId.Should().Be("v1");
        fetched.Context.OrganizationId.Should().Be("org-dapper-1");
        fetched.Impersonation!.TicketReference.Should().Be("SUP-1");

        var ansiPage = await ansiStore.QueryAsync(new AuditQuery { TenantId = "tenant-dapper-int", PageSize = 1 });
        ansiPage.Records.Should().ContainSingle();
        ansiPage.HasMore.Should().BeTrue();

        var verify = await verifier.VerifyChainAsync("tenant-dapper-int", t0.AddMinutes(-1), t0.AddMinutes(1));
        verify.IsValid.Should().BeTrue();
        verify.VerifiedCount.Should().Be(3);

        var partial = await verifier.VerifyChainAsync("tenant-dapper-int", t0.AddMilliseconds(500), t0.AddMinutes(1));
        partial.IsValid.Should().BeTrue();
        partial.VerifiedCount.Should().Be(2);
    }

    [Fact(Timeout = 30000)]
    public async Task EfCore_DiAndVerifier_EndToEnd_Works()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IAuditIntegrityProvider, RotationTestIntegrityProvider>();
        services.AddSingleton<IAuditHashAlgorithm, HmacSha256AuditHashAlgorithm>();
        services.AddSingleton<HmacAuditIntegrityService>();
        services.AddAuditing()
            .EnableSecurityAlerts()
            .UseEntityFrameworkCore(opt => opt.UseInMemoryDatabase($"ef-int-{Guid.NewGuid():N}"));

        using var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();
        var hmac = sp.GetRequiredService<HmacAuditIntegrityService>();
        var verifier = sp.GetRequiredService<IAuditIntegrityVerifier>();

        var t0 = new DateTimeOffset(2026, 9, 6, 12, 0, 0, TimeSpan.Zero);
        var r1Unsigned = AuditRecordBuilder.BuildDefault("tenant-ef-int") with { OccurredAt = t0, KeyId = "v1" };
        var h1 = hmac.ComputeHash(r1Unsigned, null);
        var r1 = r1Unsigned with { IntegrityHash = h1, PreviousHash = null };

        await store.AppendAsync(r1);
        var res = await verifier.VerifyChainAsync("tenant-ef-int", t0.AddMinutes(-1), t0.AddMinutes(1));
        res.IsValid.Should().BeTrue();
        res.VerifiedCount.Should().Be(1);
    }

    private sealed class RotationTestIntegrityProvider : IAuditIntegrityProvider
    {
        public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId) => new byte[] { 20, 21, 22, 23 };

        public string? GetCurrentKeyId(TenantId tenantId) => "v2";

        public ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId) =>
            keyId == "v1" ? new byte[] { 10, 11, 12, 13 } : new byte[] { 20, 21, 22, 23 };
    }
}
