// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

/// <summary>
/// Regression tests verifying remediations for core auditing defects.
/// </summary>
public sealed class Milestone5CoreDefectsRegressionTests
{
    private static HmacAuditIntegrityService CreateIntegrityService()
    {
        var keyProvider = new TestAuditIntegrityProvider(new byte[32]);
        var algorithm = new HmacSha256AuditHashAlgorithm();
        return new HmacAuditIntegrityService(keyProvider, algorithm);
    }

    private sealed class FailingAuditStore : IAuditStore
    {
        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database failure");

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database failure");

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated database failure");
    }



    // Defect 1: Inverted Hash Chaining in IntegrityAuditStoreDecorator

    [Fact]
    public async Task Defect01_InvertedHashChaining_ThirdRecordChainsToPredecessorNotGenesis()
    {
        var innerStore = new InMemoryAuditStore();
        var integrityService = CreateIntegrityService();
        var decorator = new IntegrityAuditStoreDecorator(innerStore, integrityService);

        var baseTime = DateTimeOffset.UtcNow;
        var r1 = AuditRecordBuilder.Create().WithOccurredAt(baseTime).WithTenant("tenant-chain").WithAction("ACT_1").Build();
        var r2 = AuditRecordBuilder.Create().WithOccurredAt(baseTime.AddMilliseconds(10)).WithTenant("tenant-chain").WithAction("ACT_2").Build();
        var r3 = AuditRecordBuilder.Create().WithOccurredAt(baseTime.AddMilliseconds(20)).WithTenant("tenant-chain").WithAction("ACT_3").Build();

        await decorator.AppendAsync(r1);
        await decorator.AppendAsync(r2);
        await decorator.AppendAsync(r3);

        var stored = innerStore.Records;
        stored.Should().HaveCount(3);

        var storedR1 = stored[0];
        var storedR2 = stored[1];
        var storedR3 = stored[2];

        // R1 is genesis
        storedR1.PreviousHash.Should().BeNull();
        storedR1.IntegrityHash.Should().NotBeNullOrWhiteSpace();

        // R2 must chain to R1
        storedR2.PreviousHash.Should().Be(storedR1.IntegrityHash);
        storedR2.IntegrityHash.Should().NotBeNullOrWhiteSpace();

        // R3 must chain to R2 (NOT R1!)
        // In the flawed implementation, query returned R1 (oldest), so R3.PreviousHash was R1.IntegrityHash
        storedR3.PreviousHash.Should().Be(storedR2.IntegrityHash, "Record 3 must chain to Record 2 (predecessor), not Record 1 (genesis)");
        storedR3.IntegrityHash.Should().NotBeNullOrWhiteSpace();

        // Verify cryptographic validity
        integrityService.Verify(storedR1).Should().BeTrue();
        integrityService.Verify(storedR2).Should().BeTrue();
        integrityService.Verify(storedR3).Should().BeTrue();
    }

    // Defect 2: SQL Server RLS Fail-Open Predicate

    [Fact]
    public void Defect02_SqlServerRls_MustNotFailOpenOnNullSessionContext()
    {
        var sqlPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/EricksonLopez.Auditing.SqlServer/Migrations/001_initial_schema.sql"));
        File.Exists(sqlPath).Should().BeTrue($"Migration file should exist at {sqlPath}");

        var sqlContent = File.ReadAllText(sqlPath);

        // Before fix: contained 'OR SESSION_CONTEXT(N''TenantId'') IS NULL'
        sqlContent.Should().NotContain("OR SESSION_CONTEXT(N'TenantId') IS NULL",
            "SQL Server security predicate must not fail open when SESSION_CONTEXT is NULL");
    }

    // Defect 3: PostgreSQL Partitioned Chain Enforcement (Cross-Partition TV-13)

    [Fact]
    public void Defect03_PostgreSqlPartitionedIndex_MustIncludePartitionKey()
    {
        var sqlPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/EricksonLopez.Auditing.PostgreSql/Migrations/001_initial_schema.sql"));
        File.Exists(sqlPath).Should().BeTrue($"Migration file should exist at {sqlPath}");

        var sqlContent = File.ReadAllText(sqlPath);

        // Must enforce partitioned PK with occurred_at and must NOT define broken direct unique index ix_audit_chain on partitioned audit.records
        sqlContent.Should().Contain("PRIMARY KEY (id, occurred_at)");
        sqlContent.Should().NotMatchRegex(@"CREATE\s+UNIQUE\s+INDEX.*\bix_audit_chain\b\s+ON\s+audit\.records\b");

        // Must enforce global cross-partition chain uniqueness via audit.chain_links + tr_audit_records_enforce_chain_link trigger
        sqlContent.Should().Contain("CREATE TABLE IF NOT EXISTS audit.chain_links");
        sqlContent.Should().MatchRegex(@"CREATE\s+UNIQUE\s+INDEX\s+IF\s+NOT\s+EXISTS\s+ix_audit_chain_links_prev\s+ON\s+audit\.chain_links\s*\(\s*tenant_id\s*,\s*previous_hash\s*\)",
            "PostgreSQL chain_links must enforce global cross-partition uniqueness on (tenant_id, previous_hash)");
        sqlContent.Should().MatchRegex(@"CREATE\s+UNIQUE\s+INDEX\s+IF\s+NOT\s+EXISTS\s+ix_audit_chain_links_genesis\s+ON\s+audit\.chain_links\s*\(\s*tenant_id\s*\)\s+WHERE\s+previous_hash\s+IS\s+NULL",
            "PostgreSQL chain_links must enforce a single genesis record per tenant across partitions");
        sqlContent.Should().Contain("CREATE TRIGGER tr_audit_records_enforce_chain_link");
    }

    // Defect 4: Oracle Genesis Collision on Multiple Nulls

    [Fact]
    public void Defect04_OracleSchema_MustPermitMultipleNullPreviousHashes()
    {
        var sqlPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/EricksonLopez.Auditing.Oracle/Migrations/001_initial_schema.sql"));
        File.Exists(sqlPath).Should().BeTrue($"Migration file should exist at {sqlPath}");

        var sqlContent = File.ReadAllText(sqlPath);

        // Before fix: 'ALTER TABLE "AUDIT_RECORDS" ADD CONSTRAINT uk_audit_chain UNIQUE ("TENANT_ID", "PREVIOUS_HASH");'
        sqlContent.Should().NotContain("ADD CONSTRAINT uk_audit_chain UNIQUE (\"TENANT_ID\", \"PREVIOUS_HASH\");",
            "Oracle unique constraint must not reject multiple null PREVIOUS_HASH values");
    }

    // Defect 5: Dapper Keyset Pagination Sort Order

    [Fact]
    public void Defect05_DapperAuditStore_KeysetSortOrder_MustOrderByOccurredAtAndId()
    {
        var dapperStorePath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/EricksonLopez.Auditing.Dapper/DapperAuditStore.cs"));
        File.Exists(dapperStorePath).Should().BeTrue();

        var sourceCode = File.ReadAllText(dapperStorePath);

        // Before fix: Line 202 was 'ORDER BY id ASC'
        sourceCode.Should().NotContain("ORDER BY id ASC",
            "Keyset query must order by occurred_at ASC, id ASC to match keyset continuation token");
        sourceCode.Should().Contain("ORDER BY occurred_at ASC, id ASC");
    }

    // Defect 6: Wire ResilientAuditStoreDecorator in DI

    [Fact]
    public async Task Defect06_ResilientDecorator_MustBeWiredInDiWhenPolicyConfigured()
    {
        var services = new ServiceCollection();
        services.AddAuditing(cfg =>
        {
            cfg.DefaultFailureBehavior = AuditFailureBehavior.FailOpen;
        }).UseStore<FailingAuditStore>();

        var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();

        // Before fix: store was FailingAuditStore directly, so AppendAsync threw InvalidOperationException.
        // After fix: store is wrapped in ResilientAuditStoreDecorator, so FailOpen suppresses the error for non-critical actions.
        var record = AuditRecordBuilder.Create()
            .WithAction("NON_CRITICAL_READ")
            .WithTenant("tenant-resilience")
            .Build();

        Func<Task> act = async () => await store.AppendAsync(record);
        await act.Should().NotThrowAsync("FailOpen policy must suppress underlying store exceptions for non-critical actions");
    }

    // Defect 7: default(TenantId) null crash in HmacAuditIntegrityService

    [Fact]
    public void Defect07_HmacIntegrityService_DefaultTenantId_ThrowsOnAuditContextConstruction_AndHandlesUninitializedContextSafely()
    {
        Action createDefaultCtx = () => _ = new AuditContext(TenantId: default, Source: "App");
        createDefaultCtx.Should().Throw<ArgumentException>();

        var service = CreateIntegrityService();
        var uninitializedCtx = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        typeof(AuditContext).GetField("_source", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(uninitializedCtx, "App");

        var record = new AuditRecord
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = new AuditActor(AuditActorType.SystemProcess, "system", "System"),
            Action = AuditAction.Create,
            Resource = new AuditResource("General", "res-1"),
            Outcome = AuditOutcome.Success,
            Context = uninitializedCtx
        };

        Action act = () => service.ComputeHash(record, null);
        act.Should().NotThrow<ArgumentNullException>("default(TenantId) must not cause an unhandled null exception");
    }

    // Defect 8: Protect AuditRecord.Changes from mutable aliasing

    [Fact]
    public void Defect08_AuditRecordChanges_MustBeProtectedAgainstMutableAliasing()
    {
        var builder = AuditRecordBuilder.Create()
            .WithTenant("tenant-alias")
            .WithAction("UPDATE")
            .AddChange("Field1", "OldValue", "NewValue");

        var record = builder.Build();

        // 1. Post-build mutation via builder must not alter previously built record
        builder.AddChange("Field2", "A", "B");
        record.Changes.Should().HaveCount(1, "Post-build modifications to the builder must not leak into previously returned records");

        // 2. Downcasting to mutable IList must fail or throw
        Action act = () =>
        {
            if (record.Changes is IList<AuditChange> list)
            {
                list.Clear();
            }
        };

        if (record.Changes is IList<AuditChange> list && !list.IsReadOnly)
        {
            act.Should().Throw<NotSupportedException>("AuditRecord.Changes must be strictly read-only and immutable");
        }
        record.Changes.Should().HaveCount(1, "AuditRecord.Changes must remain immutable against downcasting clear");
    }
}
