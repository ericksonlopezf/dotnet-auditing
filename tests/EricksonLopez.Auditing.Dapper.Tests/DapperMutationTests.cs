// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Dapper;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.Dapper.Tests;

/// <summary>
/// Targeted unit tests covering Dapper extensions, dialects, legacy projections,
/// transactional overloads, streaming verification, and boundary guards.
/// </summary>
public sealed class DapperMutationTests
{
    private readonly HmacAuditIntegrityService _hmac = new(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());

    [Fact]
    public void Extensions_And_Options_ValidateGuardsDefaultsAndRegistrations()
    {
        var services = new ServiceCollection();
        var builder = services.AddAuditing();

        Assert.Throws<ArgumentNullException>(() => DapperAuditExtensions.UseDapper(null!, _ => { }));
        Assert.Throws<ArgumentNullException>(() => builder.UseDapper(null!));

        Action missingFactory = () => builder.UseDapper(_ => { });
        missingFactory.Should().Throw<InvalidOperationException>();

        var returned = builder.UseDapper(o => o.ConnectionFactory = () => new FakeDbConnection());
        returned.Should().BeSameAs(builder);

        services.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        services.AddSingleton(_hmac);
        using var sp = services.BuildServiceProvider();
        var opts = sp.GetRequiredService<DapperAuditStoreOptions>();
        opts.IncludeExtendedSecurityColumns.Should().BeTrue();
        opts.Dialect.Should().Be(DapperSqlDialect.StandardLimit);
        opts.Table.Should().Be("audit_records");

        opts.Table = "  ";
        opts.Table.Should().Be("audit_records");
        Action badTable = () => opts.Table = "bad-table!";
        badTable.Should().Throw<ArgumentException>().WithParameterName("value");

        sp.GetRequiredService<IAuditStore>().Should().BeOfType<DapperAuditStore>();
        sp.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(sp.GetRequiredService<IAuditStore>());
        sp.GetRequiredService<ITransactionalAuditStore>().Should().BeSameAs(sp.GetRequiredService<IAuditStore>());
        sp.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<DapperAuditIntegrityVerifier>();

        // Stub builder where UseStore does not register IAuditRecordWriter exercises Replace()
        var stubServices = new ServiceCollection();
        var stubBuilder = new StubAuditBuilder(stubServices);
        stubBuilder.UseDapper(o => o.ConnectionFactory = () => new FakeDbConnection());
        stubServices.AddSingleton<IAuditStore, DapperAuditStore>();
        stubServices.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        stubServices.AddSingleton(_hmac);
        using var spStub = stubServices.BuildServiceProvider();
        spStub.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(spStub.GetRequiredService<IAuditStore>());
    }

    [Fact]
    public async Task Store_ValidationGuards_SensitivityPipeline_And_TransactionalOverloads()
    {
        var conn = new FakeDbConnection();
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration(), null);
        var store = new DapperAuditStore(new DapperAuditStoreOptions { ConnectionFactory = () => conn }, pipeline);

        await ((Func<Task>)(async () => await store.AppendAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendAsync(null!, conn))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendAsync(AuditRecordBuilder.BuildDefault(), null!))).Should().ThrowAsync<ArgumentNullException>();

        var invalidCtx = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        var defaultTenant = AuditRecordBuilder.BuildDefault() with { Context = invalidCtx };
        (await ((Func<Task>)(async () => await store.AppendAsync(defaultTenant))).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("TenantId");
        (await ((Func<Task>)(async () => await store.AppendAsync(defaultTenant, conn))).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("TenantId");

        await ((Func<Task>)(async () => await store.AppendBatchAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync(null!, conn))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([], null!))).Should().ThrowAsync<ArgumentNullException>();

        await store.AppendBatchAsync([]);
        await store.AppendBatchAsync([], conn);
        conn.ExecutedCommands.Should().BeEmpty();

        var rec = AuditRecordBuilder.Create()
            .WithTenant("t-dap")
            .WithAction(AuditAction.Update)
            .WithResource("Doc", "1")
            .AddChange("Email", "a\0@b.com", "c\0@d.com")
            .Build();

        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, null!]))).Should().ThrowAsync<ArgumentNullException>();
        await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, defaultTenant]))).Should().ThrowAsync<ArgumentException>();
        (await ((Func<Task>)(async () => await store.AppendBatchAsync([rec, AuditRecordBuilder.BuildDefault("other")]))).Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("same tenant").And.Contain("Split cross-tenant");

        await store.AppendAsync(rec);
        await store.AppendAsync(rec, conn, transaction: null);
        using var tx = conn.BeginTransaction();
        await store.AppendAsync(rec, conn, tx);
        await store.AppendBatchAsync([rec]);
        var committedBefore = conn.CreatedTransactions.Count(t => t.Committed);
        await store.AppendBatchAsync([rec], conn, transaction: null);
        conn.CreatedTransactions.Count(t => t.Committed).Should().Be(committedBefore + 1);
        await store.AppendBatchAsync([rec], conn, tx);
        conn.BeginTransactionAsyncCalls.Should().BeGreaterThan(0);

        conn.ExecutedCommands.Count(c => c.CommandText.Contains("INSERT INTO audit_records")).Should().Be(6);
        foreach (var insert in conn.ExecutedCommands)
        {
            insert.Parameters["Changes"].Value!.ToString().Should().NotContain("\0");
        }
    }

    [Fact]
    public async Task Store_QueryAndGetById_FiltersDialectsPaginationLegacyAndMapEdgeCases()
    {
        var conn = new FakeDbConnection();
        var options = new DapperAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            Dialect = DapperSqlDialect.AnsiFetchFirst,
            IncludeExtendedSecurityColumns = true
        };
        var store = new DapperAuditStore(options);

        await ((Func<Task>)(async () => await store.QueryAsync(null!))).Should().ThrowAsync<ArgumentNullException>();
        (await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = default }))).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("TenantId");
        (await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 0 }))).Should().ThrowAsync<ArgumentOutOfRangeException>())
            .Which.Message.Should().Contain("PageSize must be between 1 and 1000.");
        (await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 1001 }))).Should().ThrowAsync<ArgumentOutOfRangeException>())
            .Which.Message.Should().Contain("PageSize must be between 1 and 1000.");
        (await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", From = DateTimeOffset.UtcNow, To = DateTimeOffset.UtcNow.AddMinutes(-1) }))).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("From timestamp");
        (await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = "t1", ContinuationToken = "bad-token" }))).Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("ContinuationToken");

        // PageSize 1 & 1000, From == To, From-only, To-only, and no ContinuationToken
        var ts = DateTimeOffset.UtcNow;
        await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 1, From = ts, To = ts });
        await store.QueryAsync(new AuditQuery { TenantId = "t1", PageSize = 1000, From = ts, To = null });
        await store.QueryAsync(new AuditQuery { TenantId = "t1", From = null, To = ts });
        conn.ExecutedCommands.Should().NotContain(c => c.CommandText.Contains("@CursorDate"));

        // Whitespace filters are omitted
        conn.ExecutedCommands.Clear();
        await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-ws",
            ActorId = "  ",
            ActionCode = "  ",
            ResourceType = "  ",
            ResourceId = "  ",
            CorrelationId = "  ",
            OrganizationId = "  ",
            ImpersonatorId = "  "
        });
        var wsCmd = conn.ExecutedCommands.Single();
        wsCmd.CommandText.Should().NotContain("actor_id =");
        wsCmd.CommandText.Should().NotContain("organization_id =");
        wsCmd.CommandText.Should().NotContain("impersonator_id =");

        // All filters, Descending cursor, TotalCount = true, AnsiFetchFirst, and pagination NextPageToken
        conn.ExecutedCommands.Clear();
        var r1 = AuditRecordBuilder.BuildDefault("t-full");
        var r2 = AuditRecordBuilder.BuildDefault("t-full");
        conn.ScalarResults.Enqueue(17L);
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(r1, r2));

        var cursorTs = DateTimeOffset.UtcNow.AddMinutes(-5);
        var cursorId = Guid.NewGuid();
        var qRes = await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-full",
            ActorId = "a1",
            ActionCode = "UPDATE",
            ResourceType = "Doc",
            ResourceId = "doc-1",
            Outcome = AuditOutcome.Failure,
            From = ts.AddHours(-1),
            To = ts,
            CorrelationId = "corr-1",
            ExecutionPlane = AuditExecutionPlane.Control,
            OrganizationId = "org-1",
            ImpersonatorId = "imp-1",
            SecurityClassification = AuditSecurityClassification.BreakGlass,
            SortDirection = AuditSortDirection.Descending,
            ContinuationToken = AuditCursorToken.Create(cursorTs, cursorId),
            IncludeTotalCount = true,
            PageSize = 1
        });

        qRes.TotalCount.Should().Be(17L);
        qRes.HasMore.Should().BeTrue();
        qRes.Records.Should().HaveCount(1);
        qRes.NextPageToken.Should().Be(AuditCursorToken.Create(r1.OccurredAt, r1.Id));

        var countCmd = conn.ExecutedCommands[0];
        countCmd.CommandText.Should().Contain("SELECT COUNT(*) FROM audit_records");
        countCmd.CommandText.Should().Contain(" AND ");
        countCmd.CommandText.Should().Contain("execution_plane = @ExecutionPlane");
        countCmd.CommandText.Should().Contain("organization_id = @OrganizationId");
        countCmd.CommandText.Should().Contain("impersonator_id = @ImpersonatorId");
        countCmd.CommandText.Should().Contain("security_classification = @SecurityClassification");
        countCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        countCmd.Parameters["OrganizationId"].Value.Should().Be("org-1");
        countCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-1");
        countCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.BreakGlass);

        var selectCmd = conn.ExecutedCommands[1];
        selectCmd.CommandText.Should().Contain("(occurred_at < @CursorDate OR (occurred_at = @CursorDate AND id < @CursorId))");
        selectCmd.CommandText.Should().Contain("ORDER BY occurred_at DESC, id DESC");
        selectCmd.CommandText.Should().Contain("FETCH FIRST @Limit ROWS ONLY;");
        selectCmd.Parameters["Limit"].Value.Should().Be(2);
        selectCmd.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        selectCmd.Parameters["OrganizationId"].Value.Should().Be("org-1");
        selectCmd.Parameters["ImpersonatorId"].Value.Should().Be("imp-1");
        selectCmd.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.BreakGlass);

        // GetByIdAsync: invalid tenant throws, AnsiFetchFirst returns null when absent and Record when present
        await ((Func<Task>)(async () => await store.GetByIdAsync(Guid.NewGuid(), "  "))).Should().ThrowAsync<ArgumentException>();
        conn.ExecutedCommands.Clear();
        (await store.GetByIdAsync(Guid.NewGuid(), "t-full")).Should().BeNull();
        conn.ExecutedCommands.Single().CommandText.Should().Contain("FETCH FIRST 1 ROWS ONLY;");

        // MapRow extended edge cases: "{}" metadata, partial impersonations, ImpersonatorType null vs Service
        var extRow1 = new object?[]
        {
            r1.Id, r1.OccurredAt.UtcDateTime, "t-edge", "src", (byte)AuditActorType.User, "a1", null,
            "READ", "Doc", "1", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            null, "imp-only", null, "  ", null, null, "{}", "[]", null, null
        };
        var extRow2 = new object?[]
        {
            Guid.NewGuid(), r1.OccurredAt.UtcDateTime, "t-edge", "src", (byte)AuditActorType.User, "a1", null,
            "READ", "Doc", "2", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            null, "   ", null, "just-only", null, null, "null", "null", null, null
        };
        var extRow3 = new object?[]
        {
            Guid.NewGuid(), r1.OccurredAt.UtcDateTime, "t-edge", "src", (byte)AuditActorType.User, "a1", null,
            "READ", "Doc", "3", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            null, "imp-3", null, "Support", null, null, "   ", null, null, null
        };
        var extRow4 = new object?[]
        {
            Guid.NewGuid(), r1.OccurredAt.UtcDateTime, "t-edge", "src", (byte)AuditActorType.User, "a1", null,
            "READ", "Doc", "4", null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            null, null, (byte)AuditExecutionPlane.Tenant, null, (byte)AuditSecurityClassification.Standard,
            (byte)AuditActorType.Service, "imp-4", null, "Service support", null, null, "{\"k\":\"v\"}", null, null, null
        };
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedStandardColumns,
            [extRow1, extRow2, extRow3, extRow4]));
        var edgePage = await store.QueryAsync(new AuditQuery { TenantId = "t-edge" });
        edgePage.Records[0].Context.Metadata.Should().BeNull();
        edgePage.Records[0].Impersonation.Should().BeNull();
        edgePage.Records[1].Context.Metadata.Should().BeNull();
        edgePage.Records[1].Impersonation.Should().BeNull();
        edgePage.Records[2].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.User);
        edgePage.Records[3].Impersonation!.ImpersonatorType.Should().Be(AuditActorType.Service);
        edgePage.Records[3].Context.Metadata!["k"].Should().Be("v");

        // MapRow edge cases & legacy IncludeExtendedSecurityColumns = false
        options.IncludeExtendedSecurityColumns = false;
        options.Dialect = DapperSqlDialect.StandardLimit;
        conn.ExecutedCommands.Clear();
        var legacyRow = new object?[]
        {
            r1.Id, r1.OccurredAt.UtcDateTime, "t-leg", r1.Context.Source, (byte)r1.Actor.Type, r1.Actor.Id, r1.Actor.DisplayName,
            r1.Action.Code, r1.Resource.Type, r1.Resource.Id, null, null, (byte)AuditOutcome.Success, null, null, null, null, null, null,
            "[]", null, null
        };
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.StandardColumns, [legacyRow]));
        var byId = await store.GetByIdAsync(r1.Id, "t-leg");
        byId.Should().NotBeNull();
        byId!.Changes.Should().BeNull();
        byId.Context.Metadata.Should().BeNull();
        conn.ExecutedCommands.Single().CommandText.Should().Contain("LIMIT 1;");
        conn.ExecutedCommands.Single().CommandText.Should().NotContain("execution_plane AS ExecutionPlane");

        conn.ExecutedCommands.Clear();
        await store.AppendAsync(r1);
        var legInsert = conn.ExecutedCommands.Single();
        legInsert.CommandText.Should().Contain("INSERT INTO audit_records");
        legInsert.CommandText.Should().NotContain("execution_plane");
        legInsert.Parameters.Contains("KeyId").Should().BeFalse();
    }

    [Fact]
    public async Task Verifier_Dialects_MinValue_Legacy_FullRecord_Errors_And_NonDbConnection()
    {
        Action nullOpts = () => _ = new DapperAuditIntegrityVerifier(null!, _hmac);
        nullOpts.Should().Throw<ArgumentNullException>().WithParameterName("options");
        Action nullHmac = () => _ = new DapperAuditIntegrityVerifier(new DapperAuditStoreOptions(), null!);
        nullHmac.Should().Throw<ArgumentNullException>().WithParameterName("hmac");

        var conn = new FakeDbConnection();
        var opts = new DapperAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            Dialect = DapperSqlDialect.AnsiFetchFirst,
            IncludeExtendedSecurityColumns = true
        };
        var verifier = new DapperAuditIntegrityVerifier(opts, _hmac);

        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("  ", DateTimeOffset.MinValue, DateTimeOffset.UtcNow)))
            .Should().ThrowAsync<ArgumentException>();

        // 1. MinValue skips predecessor query, full signed record with Changes & Metadata & Impersonation passes
        var rec1 = (AuditRecordBuilder.Create()
            .WithTenant("t-v")
            .WithSource("svc")
            .WithActor(AuditActorType.User, "act-1", "User One")
            .WithAction(AuditAction.Update)
            .WithResource("Account", "acc-1", "Org", "org-1")
            .WithOutcome(AuditOutcome.Failure)
            .WithErrorCode("E9")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("org-1")
            .WithSecurityClassification(AuditSecurityClassification.SecuritySensitive)
            .WithImpersonation(new AuditImpersonation("imp-1", "Audit", "TKT-9", "S-9", AuditActorType.User, "Imp"))
            .AddChange("Plan", "Free", "Pro")
            .AddRedactedChange("Secret")
            .Build()) with
        {
            KeyId = "v1",
            Context = new AuditContext("t-v", "svc", "c", "ca", "r", "1.2.3.4", "ua", "idem-1", new Dictionary<string, string> { ["m"] = "1" })
            {
                ExecutionPlane = AuditExecutionPlane.Control,
                OrganizationId = "org-1"
            }
        };
        var h1 = _hmac.ComputeHash(rec1, null);
        var s1 = rec1 with { IntegrityHash = h1, PreviousHash = null };

        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(s1));
        var res1 = await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        res1.IsValid.Should().BeTrue();
        res1.VerifiedCount.Should().Be(1);
        conn.ExecutedCommands.Should().NotContain(c => c.CommandText.Contains("occurred_at < @From"));

        // 2. from > MinValue emits AnsiFetchFirst predecessor query & detects chain break and tamper
        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue("wrong-prev-hash");
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(s1));
        var resBreak = await verifier.VerifyChainAsync("t-v", DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);
        resBreak.IsValid.Should().BeFalse();
        resBreak.FirstFailedRecordId.Should().Be(s1.Id);
        resBreak.FailureReason.Should().Contain("Chain break");
        conn.ExecutedCommands[0].CommandText.Should().Contain("FETCH FIRST 1 ROWS ONLY;");

        var tampered = s1 with { IntegrityHash = "tampered" };
        conn.ScalarResults.Enqueue(null);
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(tampered));
        var resTamper = await verifier.VerifyChainAsync("t-v", DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);
        resTamper.IsValid.Should().BeFalse();
        resTamper.FirstFailedRecordId.Should().Be(tampered.Id);
        resTamper.FailureReason.Should().Contain("Integrity hash mismatch");

        // 3. IncludeExtendedSecurityColumns = false & edge metadata "{}" / empty changes "[]"
        opts.IncludeExtendedSecurityColumns = false;
        opts.Dialect = DapperSqlDialect.StandardLimit;
        var baseRec = AuditRecordBuilder.BuildDefault("t-leg");
        var signedBase = baseRec with { IntegrityHash = _hmac.ComputeHash(baseRec, null), PreviousHash = null };
        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue(null);
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.StandardColumns,
            [[
                signedBase.Id, signedBase.OccurredAt.UtcDateTime, "t-leg", signedBase.Context.Source,
                (byte)signedBase.Actor.Type, signedBase.Actor.Id, signedBase.Actor.DisplayName,
                signedBase.Action.Code, signedBase.Resource.Type, signedBase.Resource.Id, null, null,
                (byte)signedBase.Outcome, null, null, null, null, null, null,
                "[]", signedBase.IntegrityHash, null
            ]]));
        var resLeg = await verifier.VerifyChainAsync("t-leg", DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);
        resLeg.IsValid.Should().BeTrue();
        conn.ExecutedCommands[0].CommandText.Should().Contain("LIMIT 1;");
        var normalizedSelect = System.Text.RegularExpressions.Regex.Replace(conn.ExecutedCommands[1].CommandText, "\\s+", " ");
        normalizedSelect.Should().Contain("previous_hash AS PreviousHash FROM audit_records");

        // 3b. Verifier edge rows: MetadataJson = "{}"/"null"/"   ", ChangesJson = "null", partial impersonation, ImpersonatorType null vs Service
        opts.IncludeExtendedSecurityColumns = true;
        var baseImpUser = AuditRecordBuilder.Create()
            .WithTenant("t-v-edge")
            .WithActor(AuditActorType.User, "u1", "Alice")
            .WithAction(AuditAction.Read)
            .WithResource("Doc", "d1")
            .WithImpersonation(new AuditImpersonation("imp-u", "Check"))
            .Build();
        var signedImpUser = baseImpUser with { IntegrityHash = _hmac.ComputeHash(baseImpUser, null), PreviousHash = null };

        var baseImpSvc = AuditRecordBuilder.Create()
            .WithTenant("t-v-edge")
            .WithOccurredAt(baseImpUser.OccurredAt.AddSeconds(1))
            .WithActor(AuditActorType.User, "u1", "Alice")
            .WithAction(AuditAction.Read)
            .WithResource("Doc", "d2")
            .WithImpersonation(new AuditImpersonation("imp-s", "Svc", ImpersonatorType: AuditActorType.Service))
            .Build();
        var signedImpSvc = baseImpSvc with { IntegrityHash = _hmac.ComputeHash(baseImpSvc, signedImpUser.IntegrityHash), PreviousHash = signedImpUser.IntegrityHash };

        var baseNoImp = AuditRecordBuilder.Create()
            .WithTenant("t-v-edge")
            .WithOccurredAt(baseImpUser.OccurredAt.AddSeconds(2))
            .WithActor(AuditActorType.User, "u1", "Alice")
            .WithAction(AuditAction.Read)
            .WithResource("Doc", "d3")
            .Build();
        var signedNoImp = baseNoImp with { IntegrityHash = _hmac.ComputeHash(baseNoImp, signedImpSvc.IntegrityHash), PreviousHash = signedImpSvc.IntegrityHash };

        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedStandardColumns,
            [
                [
                    signedImpUser.Id, signedImpUser.OccurredAt.UtcDateTime, "t-v-edge", signedImpUser.Context.Source,
                    (byte)signedImpUser.Actor.Type, signedImpUser.Actor.Id, signedImpUser.Actor.DisplayName,
                    signedImpUser.Action.Code, signedImpUser.Resource.Type, signedImpUser.Resource.Id, null, null,
                    (byte)signedImpUser.Outcome, null, null, null, null, null, null, null, null,
                    (byte)signedImpUser.Context.ExecutionPlane, null, (byte)signedImpUser.SecurityClassification,
                    null, "imp-u", null, "Check", null, null, "{}", "null", signedImpUser.IntegrityHash, null
                ],
                [
                    signedImpSvc.Id, signedImpSvc.OccurredAt.UtcDateTime, "t-v-edge", signedImpSvc.Context.Source,
                    (byte)signedImpSvc.Actor.Type, signedImpSvc.Actor.Id, signedImpSvc.Actor.DisplayName,
                    signedImpSvc.Action.Code, signedImpSvc.Resource.Type, signedImpSvc.Resource.Id, null, null,
                    (byte)signedImpSvc.Outcome, null, null, null, null, null, null, null, null,
                    (byte)signedImpSvc.Context.ExecutionPlane, null, (byte)signedImpSvc.SecurityClassification,
                    (byte)AuditActorType.Service, "imp-s", null, "Svc", null, null, "null", "[]", signedImpSvc.IntegrityHash, signedImpUser.IntegrityHash
                ],
                [
                    signedNoImp.Id, signedNoImp.OccurredAt.UtcDateTime, "t-v-edge", signedNoImp.Context.Source,
                    (byte)signedNoImp.Actor.Type, signedNoImp.Actor.Id, signedNoImp.Actor.DisplayName,
                    signedNoImp.Action.Code, signedNoImp.Resource.Type, signedNoImp.Resource.Id, null, null,
                    (byte)signedNoImp.Outcome, null, null, null, null, null, null, null, null,
                    (byte)signedNoImp.Context.ExecutionPlane, null, (byte)signedNoImp.SecurityClassification,
                    null, "imp-partial", null, "   ", null, null, "   ", "", signedNoImp.IntegrityHash, signedImpSvc.IntegrityHash
                ]
            ]));
        var edgeVerRes = await verifier.VerifyChainAsync("t-v-edge", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        edgeVerRes.FailureReason.Should().BeNull();
        edgeVerRes.IsValid.Should().BeTrue();
        edgeVerRes.VerifiedCount.Should().Be(3);

        // 4. NonDbConnectionWrapper closed/open path for store and verifier (including closed verifier & NonDb cancellation)
        var closedInner = new FakeDbConnection();
        var nonDbClosed = new NonDbConnectionWrapper(closedInner, ConnectionState.Closed);
        var nonDbStore = new DapperAuditStore(new DapperAuditStoreOptions { ConnectionFactory = () => nonDbClosed });
        await nonDbStore.AppendAsync(signedBase);
        nonDbClosed.OpenCalls.Should().Be(1);

        var closedVerifierInner = new FakeDbConnection();
        var nonDbClosedVerifier = new NonDbConnectionWrapper(closedVerifierInner, ConnectionState.Closed);
        opts.ConnectionFactory = () => nonDbClosedVerifier;
        closedVerifierInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(s1));
        var closedVerRes = await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        closedVerRes.IsValid.Should().BeTrue();
        nonDbClosedVerifier.OpenCalls.Should().Be(1);

        var openInner = new FakeDbConnection();
        openInner.Open();
        var nonDbOpen = new NonDbConnectionWrapper(openInner, ConnectionState.Open);
        opts.ConnectionFactory = () => nonDbOpen;
        opts.IncludeExtendedSecurityColumns = true;
        openInner.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(s1));
        var nonDbRes = await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        nonDbRes.IsValid.Should().BeTrue();
        nonDbOpen.OpenCalls.Should().Be(0);

        using var cts = new CancellationTokenSource();
        openInner.ReaderQueues.Enqueue(_ =>
        {
            cts.Cancel();
            return FakeDbDataReaderFactory.Create(s1);
        });
        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow, cts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();

        using var dbConnCts = new CancellationTokenSource();
        opts.ConnectionFactory = () => conn;
        conn.ReaderQueues.Enqueue(_ =>
        {
            dbConnCts.Cancel();
            return FakeDbDataReaderFactory.Create(s1);
        });
        await ((Func<Task>)(async () => await verifier.VerifyChainAsync("t-v", DateTimeOffset.MinValue, DateTimeOffset.UtcNow, dbConnCts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class StubAuditBuilder(IServiceCollection services) : IAuditBuilder
    {
        public IServiceCollection Services { get; } = services;

        public IAuditBuilder UseActorProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
            where TProvider : class, IAuditActorProvider => this;

        public IAuditBuilder EnableIntegrityChain() => this;

        public IAuditBuilder UseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
            where TStore : class, IAuditStore => this;
    }

    private sealed class NonDbConnectionWrapper(FakeDbConnection inner, ConnectionState initialState) : IDbConnection
    {
        private ConnectionState _state = initialState;

        public int OpenCalls { get; private set; }

        [AllowNull]
        public string ConnectionString
        {
            get => inner.ConnectionString;
            set => inner.ConnectionString = value ?? string.Empty;
        }

        public int ConnectionTimeout => inner.ConnectionTimeout;
        public string Database => inner.Database;
        public ConnectionState State => _state;

        public IDbTransaction BeginTransaction() => inner.BeginTransaction();
        public IDbTransaction BeginTransaction(IsolationLevel il) => inner.BeginTransaction(il);
        public void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);
        public void Close()
        {
            _state = ConnectionState.Closed;
            inner.Close();
        }
        public IDbCommand CreateCommand() => inner.CreateCommand();
        public void Dispose() => inner.Dispose();
        public void Open()
        {
            OpenCalls++;
            _state = ConnectionState.Open;
            inner.Open();
        }
    }
}
