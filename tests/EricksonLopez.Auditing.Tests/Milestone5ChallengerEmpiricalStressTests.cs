// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class Milestone5ChallengerEmpiricalStressTests
{
    private static HmacAuditIntegrityService CreateIntegrityService()
    {
        var keyProvider = new TestAuditIntegrityProvider(new byte[32]
        {
            10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160,
            170, 180, 190, 200, 210, 220, 230, 240, 250, 5, 15, 25, 35, 45, 55, 65
        });
        var algorithm = new HmacSha256AuditHashAlgorithm();
        return new HmacAuditIntegrityService(keyProvider, algorithm);
    }

    private sealed class FailingAuditStore : IAuditStore
    {
        public int AppendCallCount { get; private set; }
        public int AppendBatchCallCount { get; private set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            AppendCallCount++;
            throw new InvalidOperationException("Simulated catastrophic storage outage");
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            AppendBatchCallCount++;
            throw new InvalidOperationException("Simulated catastrophic batch storage outage");
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated catastrophic query storage outage");
    }

    // DEFECT 1 STRESS: Multi-Tenant Interleaved Hash Chaining

    [Fact]
    public async Task Defect01_Stress_MultiTenantInterleavedAppend_ChainsSequentiallyPerTenant()
    {
        var innerStore = new InMemoryAuditStore();
        var integrityService = CreateIntegrityService();
        var decorator = new IntegrityAuditStoreDecorator(innerStore, integrityService);

        const int recordsPerTenant = 10;
        var tenants = new[] { "tenant-alpha", "tenant-beta", "tenant-gamma" };
        var baseTime = DateTimeOffset.UtcNow;

        // Interleave appends across tenants
        for (int i = 0; i < recordsPerTenant; i++)
        {
            foreach (var tenant in tenants)
            {
                var record = AuditRecordBuilder.Create()
                    .WithOccurredAt(baseTime.AddMilliseconds(i * 10))
                    .WithTenant(tenant)
                    .WithAction($"ACTION_{tenant}_{i}")
                    .Build();

                await decorator.AppendAsync(record);
            }
        }

        var allStored = innerStore.Records;
        allStored.Should().HaveCount(recordsPerTenant * tenants.Length);

        // Verify that each tenant has a strict linear sequential chain
        foreach (var tenant in tenants)
        {
            var tenantRecords = allStored.Where(r => r.Context.TenantId == tenant).ToList();
            tenantRecords.Should().HaveCount(recordsPerTenant);

            // Record 0 is Genesis
            tenantRecords[0].PreviousHash.Should().BeNull();
            tenantRecords[0].IntegrityHash.Should().NotBeNullOrWhiteSpace();
            integrityService.Verify(tenantRecords[0]).Should().BeTrue();

            // Record 1..N must chain strictly to Record i-1
            for (int i = 1; i < recordsPerTenant; i++)
            {
                var current = tenantRecords[i];
                var predecessor = tenantRecords[i - 1];

                current.PreviousHash.Should().Be(predecessor.IntegrityHash,
                    $"Tenant {tenant} Record {i} must point to Record {i - 1}");
                current.IntegrityHash.Should().NotBeNullOrWhiteSpace();
                integrityService.Verify(current).Should().BeTrue();
            }
        }
    }

    [Fact]
    public async Task Defect01_Stress_AppendBatch_MixedTenants_ChainsCorrectly()
    {
        var innerStore = new InMemoryAuditStore();
        var integrityService = CreateIntegrityService();
        var decorator = new IntegrityAuditStoreDecorator(innerStore, integrityService);

        var baseTime = DateTimeOffset.UtcNow;
        var batch = new List<AuditRecord>
        {
            AuditRecordBuilder.Create().WithOccurredAt(baseTime.AddMilliseconds(1)).WithTenant("T1").WithAction("A1").Build(),
            AuditRecordBuilder.Create().WithOccurredAt(baseTime.AddMilliseconds(2)).WithTenant("T2").WithAction("B1").Build(),
            AuditRecordBuilder.Create().WithOccurredAt(baseTime.AddMilliseconds(3)).WithTenant("T1").WithAction("A2").Build(),
            AuditRecordBuilder.Create().WithOccurredAt(baseTime.AddMilliseconds(4)).WithTenant("T2").WithAction("B2").Build(),
            AuditRecordBuilder.Create().WithOccurredAt(baseTime.AddMilliseconds(5)).WithTenant("T1").WithAction("A3").Build(),
        };

        await decorator.AppendBatchAsync(batch);

        var t1Records = innerStore.Records.Where(r => r.Context.TenantId == "T1").ToList();
        var t2Records = innerStore.Records.Where(r => r.Context.TenantId == "T2").ToList();

        t1Records.Should().HaveCount(3);
        t2Records.Should().HaveCount(2);

        // T1 chain
        t1Records[0].PreviousHash.Should().BeNull();
        t1Records[1].PreviousHash.Should().Be(t1Records[0].IntegrityHash);
        t1Records[2].PreviousHash.Should().Be(t1Records[1].IntegrityHash);

        // T2 chain
        t2Records[0].PreviousHash.Should().BeNull();
        t2Records[1].PreviousHash.Should().Be(t2Records[0].IntegrityHash);

        foreach (var r in innerStore.Records)
        {
            integrityService.Verify(r).Should().BeTrue();
        }
    }

    // DEFECT 2 STRESS: SQL Server RLS Fail-Closed Policy

    [Fact]
    public void Defect02_Stress_SqlServerSchema_StrictFailClosedVerification()
    {
        var sqlPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/EricksonLopez.Auditing.SqlServer/Migrations/001_initial_schema.sql"));
        File.Exists(sqlPath).Should().BeTrue();

        var sql = File.ReadAllText(sqlPath);

        // 1. Must never have fail-open null condition
        sql.Should().NotContain("SESSION_CONTEXT(N'TenantId') IS NULL");

        // 2. Must contain SCHEMABINDING and strict equality check
        sql.Should().Contain("CREATE FUNCTION [audit].[fn_AuditTenantSecurityPredicate]");
        sql.Should().Contain("WITH SCHEMABINDING");
        sql.Should().Contain("@TenantId = CAST(SESSION_CONTEXT(N'TenantId') AS NVARCHAR(128))");

        // 3. Must apply both FILTER and BLOCK AFTER INSERT predicates
        sql.Should().Contain("ADD FILTER PREDICATE [audit].[fn_AuditTenantSecurityPredicate]([tenant_id]) ON [audit].[records]");
        sql.Should().Contain("ADD BLOCK PREDICATE [audit].[fn_AuditTenantSecurityPredicate]([tenant_id]) ON [audit].[records] AFTER INSERT");
    }

    // DEFECT 3 STRESS: PostgreSQL Partition Chain Enforcement

    [Fact]
    public void Defect03_Stress_PostgreSqlSchema_PartitionKeyIntegrityVerification()
    {
        var sqlPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/EricksonLopez.Auditing.PostgreSql/Migrations/001_initial_schema.sql"));
        File.Exists(sqlPath).Should().BeTrue();

        var sql = File.ReadAllText(sqlPath);

        // 1. Verify table is partitioned by occurred_at and PK includes occurred_at
        sql.Should().Contain("PARTITION BY RANGE (occurred_at)");
        sql.Should().Contain("CONSTRAINT pk_audit_records PRIMARY KEY (id, occurred_at)");

        // 2. Verify cross-partition chain link table and both partial unique indexes exist
        sql.Should().Contain("CREATE TABLE IF NOT EXISTS audit.chain_links");

        var prevMatch = Regex.Match(sql, @"CREATE\s+UNIQUE\s+INDEX\s+IF\s+NOT\s+EXISTS\s+ix_audit_chain_links_prev\s+ON\s+audit\.chain_links\s*\((?<cols>[^)]+)\)\s*WHERE\s+previous_hash\s+IS\s+NOT\s+NULL", RegexOptions.IgnoreCase);
        prevMatch.Success.Should().BeTrue("ix_audit_chain_links_prev unique index must be declared on audit.chain_links");

        var cols = prevMatch.Groups["cols"].Value;
        cols.Should().Contain("tenant_id");
        cols.Should().Contain("previous_hash");

        var genesisMatch = Regex.Match(sql, @"CREATE\s+UNIQUE\s+INDEX\s+IF\s+NOT\s+EXISTS\s+ix_audit_chain_links_genesis\s+ON\s+audit\.chain_links\s*\((?<cols>[^)]+)\)\s*WHERE\s+previous_hash\s+IS\s+NULL", RegexOptions.IgnoreCase);
        genesisMatch.Success.Should().BeTrue("ix_audit_chain_links_genesis unique index must be declared on audit.chain_links");
        genesisMatch.Groups["cols"].Value.Should().Contain("tenant_id");

        // 3. Verify BEFORE INSERT trigger enforces audit.chain_links insertion
        sql.Should().Contain("CREATE OR REPLACE FUNCTION audit.fn_enforce_chain_link()");
        sql.Should().Contain("INSERT INTO audit.chain_links (tenant_id, previous_hash, record_id)");
        sql.Should().Contain("CREATE TRIGGER tr_audit_records_enforce_chain_link");
        sql.Should().Contain("BEFORE INSERT ON audit.records");
        sql.Should().Contain("EXECUTE FUNCTION audit.fn_enforce_chain_link()");
    }

    // DEFECT 4 STRESS: Oracle Genesis Conditional Indexing

    [Fact]
    public void Defect04_Stress_OracleSchema_FunctionBasedIndexVerification()
    {
        var sqlPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/EricksonLopez.Auditing.Oracle/Migrations/001_initial_schema.sql"));
        File.Exists(sqlPath).Should().BeTrue();

        var sql = File.ReadAllText(sqlPath);

        // Standard constraint must NOT exist
        sql.Should().NotContain("uk_audit_chain");

        // Function-based index must exist and handle NULL previous_hash
        sql.Should().Contain("CREATE UNIQUE INDEX \"IX_AUD_CHAIN_NONNULL\"");
        sql.Should().Contain("CASE WHEN \"PREVIOUS_HASH\" IS NOT NULL THEN \"TENANT_ID\" ELSE NULL END");
    }

    // DEFECT 5 STRESS: Dapper Keyset Pagination Order Clause

    [Fact]
    public void Defect05_Stress_DapperSortOrder_AscendingAndDescendingQueries()
    {
        var dapperPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/EricksonLopez.Auditing.Dapper/DapperAuditStore.cs"));
        File.Exists(dapperPath).Should().BeTrue();

        var code = File.ReadAllText(dapperPath);

        // Verification of query sort branches
        code.Should().Contain("var orderClause = query.SortDirection == AuditSortDirection.Descending");
        code.Should().Contain("\"ORDER BY occurred_at DESC, id DESC\"");
        code.Should().Contain("\"ORDER BY occurred_at ASC, id ASC\"");
        code.Should().NotContain("ORDER BY id ASC");
    }

    // DEFECT 6 STRESS: Resilient Decorator DI & Critical Actions

    [Fact]
    public async Task Defect06_Stress_ResilientDecorator_CriticalActionsPropagate_NonCriticalSwallowed()
    {
        var services = new ServiceCollection();
        services.AddAuditing(cfg =>
        {
            cfg.DefaultFailureBehavior = AuditFailureBehavior.FailOpen;
            cfg.CriticalActionCodes.Add("SECURITY_CRITICAL_PAYMENT");
        }).UseStore<FailingAuditStore>();

        var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();

        // Assert decorator wrapper
        store.Should().BeOfType<ResilientAuditStoreDecorator>();

        // 1. Non-critical action: swallowed (FailOpen)
        var nonCriticalRecord = AuditRecordBuilder.Create()
            .WithAction("USER_LOGIN_READ")
            .WithTenant("tenant-resilience")
            .Build();

        Func<Task> nonCritAct = async () => await store.AppendAsync(nonCriticalRecord);
        await nonCritAct.Should().NotThrowAsync("Non-critical actions must be swallowed when DefaultFailureBehavior is FailOpen");

        // 2. Critical action: must propagate exception even under FailOpen policy
        var criticalRecord = AuditRecordBuilder.Create()
            .WithAction("SECURITY_CRITICAL_PAYMENT")
            .WithTenant("tenant-resilience")
            .Build();

        Func<Task> critAct = async () => await store.AppendAsync(criticalRecord);
        await critAct.Should().ThrowAsync<InvalidOperationException>("Critical actions must fail-closed (propagate exception)");
    }

    [Fact]
    public void Defect06_Stress_AuditConfiguration_FailClosed_DoesNotWrapResilientDecorator()
    {
        var services = new ServiceCollection();
        services.AddAuditing(cfg =>
        {
            cfg.DefaultFailureBehavior = AuditFailureBehavior.FailClosed;
        }).UseStore<InMemoryAuditStore>();

        var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();

        // When FailClosed is requested, store should not be wrapped with ResilientAuditStoreDecorator
        store.Should().BeOfType<InMemoryAuditStore>();
    }

    [Fact]
    public void Defect06_Stress_AuditConfiguration_Deferred_WrapsResilientDecorator()
    {
        var services = new ServiceCollection();
        services.AddAuditing(cfg =>
        {
            cfg.DefaultFailureBehavior = AuditFailureBehavior.Deferred;
        }).UseStore<InMemoryAuditStore>();

        var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();

        store.Should().BeOfType<ResilientAuditStoreDecorator>();
    }

    // DEFECT 7 STRESS: default(TenantId) In HmacIntegrityService

    [Fact]
    public void Defect07_Stress_HmacIntegrityService_HandlesDefaultTenantIdInComputeAndVerify()
    {
        Action invalidCtx = () => _ = new AuditContext(TenantId: default, Source: "UnitTest");
        invalidCtx.Should().Throw<ArgumentException>();

        var service = CreateIntegrityService();
        var uninitializedCtx = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        typeof(AuditContext).GetField("_source", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(uninitializedCtx, "UnitTest");

        var recordWithDefaultTenant = new AuditRecord
        {
            Id = Guid.NewGuid(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = AuditActor.System,
            Action = AuditAction.Create,
            Resource = new AuditResource("Resource", "res-1"),
            Outcome = AuditOutcome.Success,
            Context = uninitializedCtx
        };

        // 1. ComputeHash must not throw ArgumentNullException
        string hash = null!;
        Action computeAct = () => hash = service.ComputeHash(recordWithDefaultTenant, previousHash: null);
        computeAct.Should().NotThrow("ComputeHash must safely accept default(TenantId)");
        hash.Should().NotBeNullOrWhiteSpace();

        // 2. Verify must return true when record is stamped with computed hash
        var stampedRecord = recordWithDefaultTenant with { IntegrityHash = hash };
        bool isValid = false;
        Action verifyAct = () => isValid = service.Verify(stampedRecord);
        verifyAct.Should().NotThrow("Verify must safely accept default(TenantId)");
        isValid.Should().BeTrue("Recomputed hash for default(TenantId) must match");

        // 3. Modifying record invalidates hash
        var tamperedRecord = stampedRecord with { Action = AuditAction.Delete };
        service.Verify(tamperedRecord).Should().BeFalse("Tampered record must fail verification");
    }

    // DEFECT 8 STRESS: Immutability of AuditRecord.Changes

    [Fact]
    public void Defect08_Stress_AuditRecordChanges_AllDowncastMutationsFail()
    {
        var builder = AuditRecordBuilder.Create()
            .WithTenant("tenant-audit")
            .WithAction("UPDATE")
            .AddChange("Email", "old@corp.com", "new@corp.com");

        var record = builder.Build();

        record.Changes.Should().NotBeNull();
        record.Changes.Should().HaveCount(1);

        // Attempt Downcast 1: IList<AuditChange>
        if (record.Changes is IList<AuditChange> list)
        {
            Action addAct = () => list.Add(new AuditChange("Role", "User", "Admin"));
            addAct.Should().Throw<NotSupportedException>();

            Action clearAct = () => list.Clear();
            clearAct.Should().Throw<NotSupportedException>();

            Action removeAct = () => list.RemoveAt(0);
            removeAct.Should().Throw<NotSupportedException>();

            Action setAct = () => list[0] = new AuditChange("Hacked", "A", "B");
            setAct.Should().Throw<NotSupportedException>();
        }

        // Attempt Downcast 2: ICollection<AuditChange>
        if (record.Changes is ICollection<AuditChange> col)
        {
            Action addColAct = () => col.Add(new AuditChange("Injected", "1", "2"));
            addColAct.Should().Throw<NotSupportedException>();
        }

        // Integrity preserved
        record.Changes.Should().HaveCount(1);
        record.Changes[0].Field.Should().Be("Email");
    }

    [Fact]
    public void Defect08_Stress_ExternalListPassedToWithChanges_DoesNotMutateRecordWhenModified()
    {
        var externalChanges = new List<AuditChange>
        {
            new AuditChange("PropA", "ValA1", "ValA2")
        };

        var builder = AuditRecordBuilder.Create()
            .WithTenant("tenant-ext")
            .WithChanges(externalChanges);

        var record = builder.Build();
        record.Changes.Should().HaveCount(1);

        // Mutate external list after Build()
        externalChanges.Add(new AuditChange("PropB", "ValB1", "ValB2"));
        externalChanges.Clear();

        // Record must not be affected
        record.Changes.Should().HaveCount(1);
        record.Changes[0].Field.Should().Be("PropA");
    }
}
