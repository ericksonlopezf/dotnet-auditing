// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.PostgreSql;
using EricksonLopez.Auditing.Testing;
using EricksonLopez.Auditing.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.PostgreSql.Tests;

public sealed class PostgreSqlMutationKillersRound2Tests
{
    private static readonly string[] KeyRowColumns =
    [
        "TenantId", "SubjectId", "WrappedDek", "KmsKeyUri", "KeyVersion", "IsShredded", "CreatedAt", "ShreddedAt"
    ];

    private static readonly string[] KeyStatusColumns =
    [
        "TenantId", "SubjectId", "WrappedDek", "IsShredded"
    ];

    private readonly HmacAuditIntegrityService _hmac = new(
        new TestAuditIntegrityProvider(),
        new HmacSha256AuditHashAlgorithm());

    /// <summary>
    /// Kills mutants in <see cref="LocalAesGcmEnvelopeKeyProtector"/> for error messages,
    /// random nonce generation, and minimum envelope length boundary (<c>1 + 12 + 16</c>).
    /// </summary>
    [Fact]
    public async Task LocalAesGcmEnvelopeKeyProtector_MessagesNonceAndMinimumLengthBoundary()
    {
        Action badKek = () => _ = new LocalAesGcmEnvelopeKeyProtector(new byte[16]);
        badKek.Should().Throw<ArgumentException>()
            .WithParameterName("keyEncryptionKey")
            .WithMessage("*Key Encryption Key (KEK) must be exactly 32 bytes (256 bits).*");

        using var protector = new LocalAesGcmEnvelopeKeyProtector(RandomNumberGenerator.GetBytes(32));
        var dek = RandomNumberGenerator.GetBytes(32);
        var aad = Encoding.UTF8.GetBytes("aad-round2");

        await ((Func<Task>)(async () => await protector.WrapKeyAsync(dek, ReadOnlyMemory<byte>.Empty)))
            .Should().ThrowAsync<ArgumentException>()
            .WithParameterName("associatedData")
            .WithMessage("*Contextual AssociatedData (AAD) is mandatory for DEK wrapping.*");

        await ((Func<Task>)(async () => await protector.UnwrapKeyAsync(new byte[40], ReadOnlyMemory<byte>.Empty)))
            .Should().ThrowAsync<ArgumentException>()
            .WithParameterName("associatedData")
            .WithMessage("*Contextual AssociatedData (AAD) is mandatory for DEK unwrapping.*");

        // Random nonce produces distinct ciphertexts for identical DEK + AAD
        var wrapped1 = await protector.WrapKeyAsync(dek, aad);
        var wrapped2 = await protector.WrapKeyAsync(dek, aad);
        wrapped1.Should().NotEqual(wrapped2);
        wrapped1.AsSpan(1, 12).ToArray().Should().NotEqual(wrapped2.AsSpan(1, 12).ToArray());

        // Exact boundary 1 + NonceBytes(12) + TagBytes(16) = 29 bytes with valid v1 header + tag
        var emptyPlaintextEnvelope = await protector.WrapKeyAsync(Array.Empty<byte>(), aad);
        emptyPlaintextEnvelope.Length.Should().Be(29);
        emptyPlaintextEnvelope[0].Should().Be(0x01);

        var exBoundary = await ((Func<Task>)(async () => await protector.UnwrapKeyAsync(emptyPlaintextEnvelope, aad)))
            .Should().ThrowAsync<CryptographicException>();
        exBoundary.Which.Message.Should().Contain("Wrapped DEK envelope is malformed or uses an unsupported version.");

        var badVer = wrapped1.ToArray();
        badVer[0] = 0x02;
        var exBadVer = await ((Func<Task>)(async () => await protector.UnwrapKeyAsync(badVer, aad)))
            .Should().ThrowAsync<CryptographicException>();
        exBadVer.Which.Message.Should().Contain("Wrapped DEK envelope is malformed or uses an unsupported version.");
    }

    /// <summary>
    /// Kills all mutants in <see cref="PostgreSqlAuditExtensions"/> <c>HasStoreRegistration</c>
    /// covering index 0, <see cref="ServiceDescriptor.ImplementationType"/>, <see cref="ServiceDescriptor.ImplementationFactory"/>, and idempotency.
    /// </summary>
    [Fact]
    public void Extensions_HasStoreRegistration_IndexZeroFactoryAndIdempotency()
    {
        // 1. Standard AddAuditing().UsePostgreSql() registers exactly one IAuditStore
        var stdServices = new ServiceCollection();
        stdServices.AddSingleton<IAuditIntegrityProvider, TestAuditIntegrityProvider>();
        stdServices.AddSingleton(_hmac);
        stdServices.AddAuditing()
            .UsePostgreSql(o => o.ConnectionFactory = () => new FakeDbConnection());

        stdServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);
        using (var spStd = stdServices.BuildServiceProvider())
        {
            spStd.GetRequiredService<IAuditStore>().Should().BeOfType<PostgreSqlAuditStore>();
            spStd.GetRequiredService<IAuditRecordWriter>().Should().BeSameAs(spStd.GetRequiredService<IAuditStore>());
            spStd.GetRequiredService<ITransactionalAuditStore>().Should().BeSameAs(spStd.GetRequiredService<IAuditStore>());
            spStd.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<PostgreSqlAuditIntegrityVerifier>();
        }

        // 2. Existing IAuditStore at index 0 with no-op UseStore is detected (i >= 0, not i > 0)
        var indexZeroServices = new ServiceCollection();
        indexZeroServices.AddSingleton<IAuditStore, PostgreSqlAuditStore>();
        var stubIndexZero = new NoOpStoreAuditBuilder(indexZeroServices);
        stubIndexZero.UsePostgreSql(o => o.ConnectionFactory = () => new FakeDbConnection());
        indexZeroServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);

        // 3. Another service registered via ImplementationFactory does NOT count as IAuditStore
        var otherFactoryServices = new ServiceCollection();
        otherFactoryServices.AddSingleton<string>(_ => "not-an-audit-store");
        var stubOtherFactory = new NoOpStoreAuditBuilder(otherFactoryServices);
        stubOtherFactory.UsePostgreSql(o => o.ConnectionFactory = () => new FakeDbConnection());
        otherFactoryServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);
        using (var spOther = otherFactoryServices.BuildServiceProvider())
        {
            spOther.GetRequiredService<IAuditStore>().Should().BeOfType<PostgreSqlAuditStore>();
        }

        // 4. Existing IAuditStore via ImplementationFactory is detected without adding duplicate
        var storeFactoryServices = new ServiceCollection();
        storeFactoryServices.AddSingleton<IAuditStore>(sp =>
            new PostgreSqlAuditStore(sp.GetRequiredService<PostgreSqlAuditStoreOptions>()));
        var stubStoreFactory = new NoOpStoreAuditBuilder(storeFactoryServices);
        stubStoreFactory.UsePostgreSql(o => o.ConnectionFactory = () => new FakeDbConnection());
        storeFactoryServices.Count(d => d.ServiceType == typeof(IAuditStore)).Should().Be(1);
    }

    /// <summary>
    /// Kills mutants in <see cref="PostgreSqlAuditIntegrityVerifier"/> for SQL projections,
    /// impersonation edge combinations, empty metadata, in-loop cancellation, and non-DbConnection open behavior.
    /// </summary>
    [Fact]
    public async Task Verifier_ExtendedAndLegacySql_ImpersonationEdges_EmptyMetadata_And_Cancellation()
    {
        var conn = new FakeDbConnection();
        var options = new PostgreSqlAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var verifier = new PostgreSqlAuditIntegrityVerifier(options, _hmac);

        // 1. Extended projection SQL assertion
        var baseRec = AuditRecordBuilder.BuildDefault("t-pg-ver");
        var signedBase = baseRec with { IntegrityHash = _hmac.ComputeHash(baseRec, null), PreviousHash = null };
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(signedBase));
        var resExt = await verifier.VerifyChainAsync("t-pg-ver", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        resExt.IsValid.Should().BeTrue();
        var extSql = Regex.Replace(conn.ExecutedCommands.Last().CommandText, "\\s+", " ");
        extSql.Should().Contain("previous_hash AS \"PreviousHash\", execution_plane AS \"ExecutionPlane\"");
        extSql.Should().Contain("key_id AS \"KeyId\"");

        // 2. IncludeExtendedSecurityColumns = false omits suffix cleanly without stray characters
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.StandardColumns,
            [
                [
                    signedBase.Id, signedBase.OccurredAt.UtcDateTime, "t-pg-ver", signedBase.Context.Source,
                    (byte)signedBase.Actor.Type, signedBase.Actor.Id, signedBase.Actor.DisplayName,
                    signedBase.Action.Code, signedBase.Resource.Type, signedBase.Resource.Id,
                    signedBase.Resource.AggregateType, signedBase.Resource.AggregateId,
                    (byte)signedBase.Outcome, signedBase.ErrorCode,
                    signedBase.Context.CorrelationId, signedBase.Context.CausationId,
                    signedBase.Context.RequestId, signedBase.Context.IpAddress, signedBase.Context.UserAgent,
                    null, signedBase.IntegrityHash, null
                ]
            ]));
        var resLeg = await verifier.VerifyChainAsync("t-pg-ver", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        resLeg.IsValid.Should().BeTrue();
        var legSql = Regex.Replace(conn.ExecutedCommands.Last().CommandText, "\\s+", " ");
        legSql.Should().Contain("previous_hash AS \"PreviousHash\" FROM audit.records");

        // 3. Partial impersonation (ImpersonatorId-only & Justification-only -> null Impersonation),
        //    ImpersonatorType null -> User fallback, ImpersonatorType Service preserved, and MetadataJson = "" / "   "
        options.IncludeExtendedSecurityColumns = true;
        var t0 = DateTimeOffset.FromUnixTimeMilliseconds(1760000100000);
        var rNoImp1 = AuditRecordBuilder.Create().WithTenant("t-pg-imp").WithOccurredAt(t0).WithResource("Doc", "1").Build();
        var sNoImp1 = rNoImp1 with { IntegrityHash = _hmac.ComputeHash(rNoImp1, null), PreviousHash = null };

        var rNoImp2 = AuditRecordBuilder.Create().WithTenant("t-pg-imp").WithOccurredAt(t0.AddSeconds(1)).WithResource("Doc", "2").Build();
        var sNoImp2 = rNoImp2 with { IntegrityHash = _hmac.ComputeHash(rNoImp2, sNoImp1.IntegrityHash), PreviousHash = sNoImp1.IntegrityHash };

        var rUserImp = AuditRecordBuilder.Create()
            .WithTenant("t-pg-imp")
            .WithOccurredAt(t0.AddSeconds(2))
            .WithActor(AuditActorType.User, "u1", "User 1")
            .WithResource("Doc", "3")
            .WithImpersonation(new AuditImpersonation("imp-u", "Check", ImpersonatorType: AuditActorType.User))
            .Build();
        var sUserImp = rUserImp with { IntegrityHash = _hmac.ComputeHash(rUserImp, sNoImp2.IntegrityHash), PreviousHash = sNoImp2.IntegrityHash };

        var rSvcImp = AuditRecordBuilder.Create()
            .WithTenant("t-pg-imp")
            .WithOccurredAt(t0.AddSeconds(3))
            .WithActor(AuditActorType.User, "u1", "User 1")
            .WithResource("Doc", "4")
            .WithImpersonation(new AuditImpersonation("imp-s", "SvcCheck", ImpersonatorType: AuditActorType.Service))
            .Build();
        var sSvcImp = rSvcImp with { IntegrityHash = _hmac.ComputeHash(rSvcImp, sUserImp.IntegrityHash), PreviousHash = sUserImp.IntegrityHash };

        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            FakeDbDataReaderFactory.ExtendedStandardColumns,
            [
                [
                    sNoImp1.Id, sNoImp1.OccurredAt.UtcDateTime, "t-pg-imp", sNoImp1.Context.Source,
                    (byte)sNoImp1.Actor.Type, sNoImp1.Actor.Id, sNoImp1.Actor.DisplayName,
                    sNoImp1.Action.Code, sNoImp1.Resource.Type, sNoImp1.Resource.Id, null, null,
                    (byte)sNoImp1.Outcome, null, null, null, null, null, null, null, null,
                    (byte)sNoImp1.Context.ExecutionPlane, null, (byte)sNoImp1.SecurityClassification,
                    null, "imp-only", null, "   ", null, null, "", null, sNoImp1.IntegrityHash, null
                ],
                [
                    sNoImp2.Id, sNoImp2.OccurredAt.UtcDateTime, "t-pg-imp", sNoImp2.Context.Source,
                    (byte)sNoImp2.Actor.Type, sNoImp2.Actor.Id, sNoImp2.Actor.DisplayName,
                    sNoImp2.Action.Code, sNoImp2.Resource.Type, sNoImp2.Resource.Id, null, null,
                    (byte)sNoImp2.Outcome, null, null, null, null, null, null, null, null,
                    (byte)sNoImp2.Context.ExecutionPlane, null, (byte)sNoImp2.SecurityClassification,
                    null, "   ", null, "just-only", null, null, "   ", null, sNoImp2.IntegrityHash, sNoImp1.IntegrityHash
                ],
                [
                    sUserImp.Id, sUserImp.OccurredAt.UtcDateTime, "t-pg-imp", sUserImp.Context.Source,
                    (byte)sUserImp.Actor.Type, sUserImp.Actor.Id, sUserImp.Actor.DisplayName,
                    sUserImp.Action.Code, sUserImp.Resource.Type, sUserImp.Resource.Id, null, null,
                    (byte)sUserImp.Outcome, null, null, null, null, null, null, null, null,
                    (byte)sUserImp.Context.ExecutionPlane, null, (byte)sUserImp.SecurityClassification,
                    null, "imp-u", null, "Check", null, null, "{}", null, sUserImp.IntegrityHash, sNoImp2.IntegrityHash
                ],
                [
                    sSvcImp.Id, sSvcImp.OccurredAt.UtcDateTime, "t-pg-imp", sSvcImp.Context.Source,
                    (byte)sSvcImp.Actor.Type, sSvcImp.Actor.Id, sSvcImp.Actor.DisplayName,
                    sSvcImp.Action.Code, sSvcImp.Resource.Type, sSvcImp.Resource.Id, null, null,
                    (byte)sSvcImp.Outcome, null, null, null, null, null, null, null, null,
                    (byte)sSvcImp.Context.ExecutionPlane, null, (byte)sSvcImp.SecurityClassification,
                    (byte)AuditActorType.Service, "imp-s", null, "SvcCheck", null, null, null, null, sSvcImp.IntegrityHash, sUserImp.IntegrityHash
                ]
            ]));

        var edgeRes = await verifier.VerifyChainAsync("t-pg-imp", DateTimeOffset.MinValue, DateTimeOffset.UtcNow);
        edgeRes.FailureReason.Should().BeNull();
        edgeRes.IsValid.Should().BeTrue();
        edgeRes.VerifiedCount.Should().Be(4);

        // 4. Cancellation triggered during row Read() hits ThrowIfCancellationRequested inside await foreach loop
        //    BEFORE HmacAuditIntegrityService.Verify invokes the key provider (kills L111 Statement ;)
        var countingIntegrity = new CountingAuditIntegrityProvider(new TestAuditIntegrityProvider());
        var countingHmac = new HmacAuditIntegrityService(countingIntegrity, new HmacSha256AuditHashAlgorithm());
        var countingVerifier = new PostgreSqlAuditIntegrityVerifier(options, countingHmac);
        using var inLoopCts = new CancellationTokenSource();
        conn.ReaderQueues.Enqueue(_ => new CancellingOnReadDbDataReader(
            FakeDbDataReaderFactory.Create(signedBase),
            inLoopCts));
        await ((Func<Task>)(async () => await countingVerifier.VerifyChainAsync(
            "t-pg-ver",
            DateTimeOffset.MinValue,
            DateTimeOffset.UtcNow,
            inLoopCts.Token)))
            .Should().ThrowAsync<OperationCanceledException>();
        countingIntegrity.KeyCallCount.Should().Be(0);
    }

    /// <summary>
    /// Kills mutants in <see cref="PostgreSqlAuditStore"/> covering transaction commits, early returns,
    /// validation messages, RLS save/restore null GUCs, SQL projections, sort order, and extended parameter bindings.
    /// </summary>
    [Fact]
    public async Task Store_CommitsEarlyReturnsMessagesRlsNullGucsSqlAndExtendedParameters()
    {
        var conn = new FakeDbConnection();
        var options = new PostgreSqlAuditStoreOptions
        {
            ConnectionFactory = () => conn,
            IncludeExtendedSecurityColumns = true
        };
        var store = new PostgreSqlAuditStore(options);

        var rec = (AuditRecordBuilder.Create()
            .WithTenant("t-pg-r2")
            .WithSource("Svc")
            .WithActor(AuditActorType.User, "u1", "User 1")
            .WithAction(AuditAction.Update)
            .WithResource("Order", "ord-1", "Org", "org-1")
            .WithOutcome(AuditOutcome.Failure)
            .WithErrorCode("E-1")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId(null)
            .WithSecurityClassification(AuditSecurityClassification.SecuritySensitive)
            .WithImpersonation(new AuditImpersonation("imp-1", "Support", "TKT-1", "S-1", AuditActorType.Service, "Imp"))
            .Build()) with
        {
            KeyId = "k-r2"
        };

        // 1. AppendAsync commits transaction & binds ExecutionPlane / SecurityClassification / empty OrganizationId RLS
        await store.AppendAsync(rec);
        conn.CreatedTransactions.Should().ContainSingle(t => t.Committed);
        var rls0 = conn.ExecutedCommands[0];
        rls0.Parameters["OrganizationId"].Value.Should().Be(string.Empty);
        var insert0 = conn.ExecutedCommands[1];
        insert0.Parameters["ExecutionPlane"].Value.Should().Be((byte)AuditExecutionPlane.Control);
        insert0.Parameters["SecurityClassification"].Value.Should().Be((byte)AuditSecurityClassification.SecuritySensitive);

        // 2. AppendAsync(record, conn, null) returns early after localTx commit (no SaveRlsContextAsync / second insert)
        conn.ExecutedCommands.Clear();
        conn.CreatedTransactions.Clear();
        await store.AppendAsync(rec, conn, transaction: null);
        conn.CreatedTransactions.Should().ContainSingle(t => t.Committed);
        conn.ExecutedCommands.Should().HaveCount(2);

        // 3. AppendBatchAsync commits transaction
        conn.ExecutedCommands.Clear();
        conn.CreatedTransactions.Clear();
        await store.AppendBatchAsync([rec]);
        conn.CreatedTransactions.Should().ContainSingle(t => t.Committed);

        // 4. AppendBatchAsync(records, conn, null) returns early after localTx commit (no SaveRlsContextAsync / second insert)
        conn.ExecutedCommands.Clear();
        conn.CreatedTransactions.Clear();
        await store.AppendBatchAsync([rec], conn, transaction: null);
        conn.CreatedTransactions.Should().ContainSingle(t => t.Committed);
        conn.ExecutedCommands.Should().HaveCount(2);

        // 5. Batch index 0 invalid tenant + Query validation messages
        var invalidContext = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
        var badTenantRec = AuditRecordBuilder.BuildDefault() with { Context = invalidContext };
        var batchEx = await ((Func<Task>)(async () => await store.AppendBatchAsync([badTenantRec])))
            .Should().ThrowAsync<ArgumentException>();
        batchEx.Which.ParamName.Should().Be("records");
        batchEx.Which.Message.Should().Contain("TenantId cannot be default or whitespace.");

        var queryTenantEx = await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery { TenantId = default })))
            .Should().ThrowAsync<ArgumentException>();
        queryTenantEx.Which.Message.Should().Contain("TenantId cannot be default or whitespace.");

        var badRangeEx = await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-pg-r2",
            From = DateTimeOffset.UtcNow,
            To = DateTimeOffset.UtcNow.AddMinutes(-1)
        }))).Should().ThrowAsync<ArgumentException>();
        badRangeEx.Which.Message.Should().Contain("Query From timestamp cannot be later than To timestamp.");

        var badTokenEx = await ((Func<Task>)(async () => await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-pg-r2",
            ContinuationToken = "not-a-valid-cursor"
        }))).Should().ThrowAsync<ArgumentException>();
        badTokenEx.Which.Message.Should().Contain("Invalid continuation token.");

        // 6. Enlisted SaveRlsContextAsync & RestoreRlsContextAsync with NULL GUC columns (extended = true)
        conn.ExecutedCommands.Clear();
        using var outerTx = conn.BeginTransaction();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            ["TenantId", "ExecutionPlane", "OrganizationId"],
            [[null, null, null]]));
        await store.AppendAsync(rec, conn, outerTx);
        conn.ExecutedCommands[0].CommandText.Should().Contain("audit.execution_plane").And.Contain("audit.organization_id");
        var restoreExt = conn.ExecutedCommands[^1];
        restoreExt.Parameters["TenantId"].Value.Should().Be(string.Empty);
        restoreExt.Parameters["ExecutionPlane"].Value.Should().Be(string.Empty);
        restoreExt.Parameters["OrganizationId"].Value.Should().Be(string.Empty);

        // 7. QueryAsync Ascending order, extended projection SQL, and COUNT(*) " AND " join
        conn.ExecutedCommands.Clear();
        conn.ScalarResults.Enqueue(1L);
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.Create(rec));
        await store.QueryAsync(new AuditQuery
        {
            TenantId = "t-pg-r2",
            ExecutionPlane = AuditExecutionPlane.Control,
            SortDirection = AuditSortDirection.Ascending,
            IncludeTotalCount = true
        });
        var countCmd = conn.ExecutedCommands[1];
        countCmd.CommandText.Should().Contain("tenant_id = @TenantId AND occurred_at >= @MinDate");
        countCmd.CommandText.Should().Contain(" AND execution_plane = @ExecutionPlane");
        var selectExtCmd = conn.ExecutedCommands[2];
        var normExtSelect = Regex.Replace(selectExtCmd.CommandText, "\\s+", " ");
        normExtSelect.Should().Contain("ORDER BY occurred_at ASC, id ASC");
        normExtSelect.Should().Contain("previous_hash AS \"PreviousHash\", execution_plane AS \"ExecutionPlane\"");
        normExtSelect.Should().Contain("key_id AS \"KeyId\"");

        // 8. Legacy IncludeExtendedSecurityColumns = false: tenant-only RLS, no fallthrough, Save/Restore NULL GUC, Insert/Select SQL
        options.IncludeExtendedSecurityColumns = false;
        conn.ExecutedCommands.Clear();
        await store.AppendAsync(rec);
        conn.ExecutedCommands.Should().HaveCount(2);
        conn.ExecutedCommands[0].CommandText.Should().Be("SELECT set_config('audit.tenant_id', @TenantId, true);");
        conn.ExecutedCommands[1].CommandText.Should().Contain("INSERT INTO audit.records").And.Contain("@IntegrityHash, @PreviousHash");

        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(["TenantId"], [[null]]));
        await store.AppendAsync(rec, conn, outerTx);
        conn.ExecutedCommands[0].CommandText.Should().NotContain("audit.execution_plane").And.Contain("current_setting('audit.tenant_id', true)");
        conn.ExecutedCommands[^1].Parameters["TenantId"].Value.Should().Be(string.Empty);

        conn.ExecutedCommands.Clear();
        conn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(FakeDbDataReaderFactory.StandardColumns, []));
        await store.QueryAsync(new AuditQuery { TenantId = "t-pg-r2" });
        var normLegSelect = Regex.Replace(conn.ExecutedCommands.Last().CommandText, "\\s+", " ");
        normLegSelect.Should().Contain("previous_hash AS \"PreviousHash\" FROM audit.records");
    }

    /// <summary>
    /// Kills mutants in <see cref="PostgreSqlKmsAuditKeyOptions"/> error messages and <see cref="SubjectEncryptionKeyRow"/> defaults.
    /// </summary>
    [Fact]
    public void KmsOptions_ValidationMessages_And_SubjectEncryptionKeyRow_Defaults()
    {
        var opts = new PostgreSqlKmsAuditKeyOptions();

        Action negTtl = () => opts.DekCacheTtl = TimeSpan.FromTicks(-1);
        negTtl.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("value")
            .WithMessage("*DekCacheTtl cannot be negative.*");

        Action badSchema = () => opts.Schema = "bad-schema!";
        badSchema.Should().Throw<ArgumentException>()
            .WithParameterName("value")
            .WithMessage("*Schema 'bad-schema!' is not a valid SQL identifier.*");

        Action badTable = () => opts.Table = "bad-table!";
        badTable.Should().Throw<ArgumentException>()
            .WithParameterName("value")
            .WithMessage("*Table 'bad-table!' is not a valid SQL identifier.*");

        var defaultRow = new SubjectEncryptionKeyRow();
        defaultRow.TenantId.Should().Be(string.Empty);
        defaultRow.SubjectId.Should().Be(string.Empty);
        defaultRow.KmsKeyUri.Should().Be(string.Empty);
        defaultRow.WrappedDek.Should().BeNull();
        defaultRow.KeyVersion.Should().Be(0);
        defaultRow.IsShredded.Should().BeFalse();
        defaultRow.CreatedAt.Should().Be(default);
        defaultRow.ShreddedAt.Should().BeNull();

        var now = DateTimeOffset.UtcNow;
        var populatedRow = new SubjectEncryptionKeyRow
        {
            TenantId = "t1",
            SubjectId = "s1",
            WrappedDek = [1, 2, 3],
            KmsKeyUri = "kms://v1",
            KeyVersion = 2,
            IsShredded = true,
            CreatedAt = now,
            ShreddedAt = now
        };
        populatedRow.TenantId.Should().Be("t1");
        populatedRow.SubjectId.Should().Be("s1");
        populatedRow.WrappedDek.Should().Equal([1, 2, 3]);
        populatedRow.KmsKeyUri.Should().Be("kms://v1");
        populatedRow.KeyVersion.Should().Be(2);
        populatedRow.IsShredded.Should().BeTrue();
        populatedRow.CreatedAt.Should().Be(now);
        populatedRow.ShreddedAt.Should().Be(now);
    }

    /// <summary>
    /// Kills mutants in <see cref="PostgreSqlKmsAuditKeyProvider"/> covering key derivation,
    /// outer/inner cache TTL boundaries, <see cref="TimeProvider"/> usage, DB shred verification,
    /// gate ref-counting/release, RLS GUC SQL, default shred reasons, and scoped subject parsing.
    /// </summary>
    [Fact]
    public async Task KmsKeyProvider_KeyDerivation_TtlBoundaries_Concurrency_ShredAndParsing()
    {
        using var innerProtector = new LocalAesGcmEnvelopeKeyProtector(RandomNumberGenerator.GetBytes(32));

        // 1. Constructor IntegrityMasterKey validation message + null array
        Action nullMaster = () => _ = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions { IntegrityMasterKey = null! },
            innerProtector);
        nullMaster.Should().Throw<ArgumentException>()
            .WithParameterName("options")
            .WithMessage("*IntegrityMasterKey must be at least 32 bytes (256 bits).*");

        // 2. GetKey with non-v1 keyId across default, system, t1, t2, v2, v3 + whitespace ConnectionString in-memory mode
        using var memProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                ConnectionString = "   "
            },
            innerProtector);

        var kDefaultV2 = memProvider.GetKey(default, "v2").ToArray();
        var kSystemV2 = memProvider.GetKey(new TenantId("system"), "v2").ToArray();
        var kT1V2 = memProvider.GetKey(new TenantId("t1"), "v2").ToArray();
        var kT2V2 = memProvider.GetKey(new TenantId("t2"), "v2").ToArray();
        var kT1V3 = memProvider.GetKey(new TenantId("t1"), "v3").ToArray();

        kDefaultV2.Should().Equal(kSystemV2);
        kT1V2.Should().NotEqual(kSystemV2);
        kT1V2.Should().NotEqual(kT2V2);
        kT1V2.Should().NotEqual(kT1V3);

        // 3. NormalizeSubject & ParseScopedSubject boundary cases
        var normDefault = await memProvider.GetEncryptionKeyAsync(new TenantId("t1"), "default");
        (await memProvider.GetEncryptionKeyAsync(new TenantId("t1"), "")).Should().Equal(normDefault);

        var defaultSysDefault = await memProvider.GetEncryptionKeyAsync(default, "default");
        (await memProvider.GetEncryptionKeyAsync("")).Should().Equal(defaultSysDefault);
        (await memProvider.GetEncryptionKeyAsync("   ")).Should().Equal(defaultSysDefault);

        (await memProvider.GetEncryptionKeyAsync("x:2:ab|s:1:y"))
            .Should().NotEqual(await memProvider.GetEncryptionKeyAsync(new TenantId("ab"), "y"));
        (await memProvider.GetEncryptionKeyAsync("t:0:|s:1:y"))
            .Should().Equal(await memProvider.GetEncryptionKeyAsync(default, "y"));
        (await memProvider.GetEncryptionKeyAsync("t:2:ab|s:0:"))
            .Should().Equal(await memProvider.GetEncryptionKeyAsync(new TenantId("ab"), "default"));
        (await memProvider.GetEncryptionKeyAsync("t:99:ab|s:1:y")).Length.Should().Be(32);
        (await memProvider.GetEncryptionKeyAsync("t:5:ab")).Length.Should().Be(32);

        // 4. Outer fast-path pre-shredded check throws AuditKeyShreddedException BEFORE gate WaitAsync checks cancelled token
        await memProvider.ShredKeyAsync(new TenantId("t1"), "shred-fast");
        using (var preCancelled = new CancellationTokenSource())
        {
            preCancelled.Cancel();
            await ((Func<Task>)(async () => await memProvider.GetEncryptionKeyAsync(new TenantId("t1"), "shred-fast", preCancelled.Token)))
                .Should().ThrowAsync<AuditKeyShreddedException>();
        }

        // 4b. Empty ConnectionString ("") with null DbConnectionFactory runs in-memory (kills L618)
        using (var emptyConnStrProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                ConnectionString = string.Empty,
                DbConnectionFactory = null
            },
            innerProtector))
        {
            var emptyConnDek = await emptyConnStrProvider.GetEncryptionKeyAsync(new TenantId("t-empty"), "s1");
            emptyConnDek.Length.Should().Be(32);
        }

        // 4c. Pre-shredded subject after Dispose() must throw ObjectDisposedException, not AuditKeyShreddedException (kills L257)
        using (var disposedShredProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions { IntegrityMasterKey = RandomNumberGenerator.GetBytes(32) },
            innerProtector))
        {
            await disposedShredProvider.ShredKeyAsync(new TenantId("t-disp"), "s-shred");
            disposedShredProvider.Dispose();
            await ((Func<Task>)(async () => await disposedShredProvider.GetEncryptionKeyAsync(new TenantId("t-disp"), "s-shred")))
                .Should().ThrowAsync<ObjectDisposedException>();
        }

        // 4d. Dispose occurring between GetEncryptionKeyCoreAsync entry and AcquireGate throws ObjectDisposedException at L638
        var disposeTimeProvider = new CallbackTimeProvider();
        using (var midDisposeProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions { IntegrityMasterKey = RandomNumberGenerator.GetBytes(32) },
            innerProtector,
            disposeTimeProvider))
        {
            disposeTimeProvider.OnGetUtcNow = () => midDisposeProvider.Dispose();
            await ((Func<Task>)(async () => await midDisposeProvider.GetEncryptionKeyAsync(new TenantId("t-mid"), "s-mid")))
                .Should().ThrowAsync<ObjectDisposedException>();
        }

        // 5. Outer cache fast-path hit/exact-TTL boundary & TimeProvider injection (VerifyShredOnCacheHit = false)
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var fakeTime = new SteppingTimeProvider(t0);
        var capturing = new CountingEnvelopeProtector(innerProtector);
        var ttlDbConn = new FakeDbConnection();
        ttlDbConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(KeyRowColumns, []));
        ttlDbConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            KeyRowColumns,
            [["t-ttl", "s-ttl", capturing.LastWrappedDek, "kms://v1", 1, false, t0, null]]));

        using var ttlProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DbConnectionFactory = () => ttlDbConn,
                DekCacheTtl = TimeSpan.FromSeconds(10),
                VerifyShredOnCacheHit = false,
                ApplyControlPlaneRlsGucs = false
            },
            capturing,
            fakeTime);

        var dek1 = await ttlProvider.GetEncryptionKeyAsync(new TenantId("t-ttl"), "s-ttl");
        // ApplyControlPlaneRlsGucs = false exact SQL
        ttlDbConn.ExecutedCommands[0].CommandText.Should().Be("SELECT set_config('audit.tenant_id', @TenantId, true);");

        // Cache hit before expiry with pre-cancelled token succeeds without touching semaphore or DB
        fakeTime.Advance(TimeSpan.FromSeconds(5));
        var cmdsBeforeHit = ttlDbConn.ExecutedCommands.Count;
        using (var cancelledForHit = new CancellationTokenSource())
        {
            cancelledForHit.Cancel();
            var dekHit = await ttlProvider.GetEncryptionKeyAsync(new TenantId("t-ttl"), "s-ttl", cancelledForHit.Token);
            dekHit.Should().Equal(dek1);
        }
        ttlDbConn.ExecutedCommands.Count.Should().Be(cmdsBeforeHit);

        // Advance to exact expiry boundary (t0 + 10s == ExpiresAt) -> must miss outer fast-path and reload from DB
        fakeTime.Advance(TimeSpan.FromSeconds(5));
        var freshDek = RandomNumberGenerator.GetBytes(32);
        var freshAad = Encoding.UTF8.GetBytes("ericksonlopez.audit.subject.dek.v2|t:5:t-ttl|s:5:s-ttl");
        var freshWrapped = await innerProtector.WrapKeyAsync(freshDek, freshAad);
        ttlDbConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            KeyRowColumns,
            [["t-ttl", "s-ttl", freshWrapped, "kms://v1", 1, false, fakeTime.GetUtcNow(), null]]));

        var dekAfterExpiry = await ttlProvider.GetEncryptionKeyAsync(new TenantId("t-ttl"), "s-ttl");
        dekAfterExpiry.Should().Equal(freshDek);
        ttlDbConn.ExecutedCommands.Count.Should().BeGreaterThan(cmdsBeforeHit);

        // 6. DB-backed VerifyShredOnCacheHit = true: verify _selectShredStatusSql text, tx commit, and ApplyControlPlaneRlsGucs = true single set_config
        var shredCheckConn = new FakeDbConnection();
        shredCheckConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(KeyRowColumns, []));
        shredCheckConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            KeyRowColumns,
            [["t-chk", "s-chk", capturing.LastWrappedDek, "kms://v1", 1, false, t0, null]]));

        using var shredCheckProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DbConnectionFactory = () => shredCheckConn,
                DekCacheTtl = TimeSpan.FromMinutes(5),
                VerifyShredOnCacheHit = true,
                ApplyControlPlaneRlsGucs = true
            },
            capturing);

        await shredCheckProvider.GetEncryptionKeyAsync(new TenantId("t-chk"), "s-chk");
        shredCheckConn.ExecutedCommands.Count(c => c.CommandText.Contains("set_config")).Should().Be(1);

        shredCheckConn.ExecutedCommands.Clear();
        shredCheckConn.CreatedTransactions.Clear();
        shredCheckConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            KeyStatusColumns,
            [["t-chk", "s-chk", capturing.LastWrappedDek, false]]));
        await shredCheckProvider.GetEncryptionKeyAsync(new TenantId("t-chk"), "s-chk");
        shredCheckConn.ExecutedCommands.Count(c => c.CommandText.Contains("set_config")).Should().Be(1);
        shredCheckConn.ExecutedCommands.Should().Contain(c =>
            c.CommandText.Contains("is_shredded AS IsShredded") &&
            c.CommandText.Contains("FROM audit.subject_encryption_keys") &&
            !c.CommandText.Contains("kms_key_uri"));
        shredCheckConn.CreatedTransactions.Should().ContainSingle(t => t.Committed);

        // 7. DB-backed ShredKeyAsync (both overloads) & ShredSubjectKeyAsync custom / null / "" reasons & tx commit
        shredCheckConn.ExecutedCommands.Clear();
        shredCheckConn.CreatedTransactions.Clear();
        await shredCheckProvider.ShredKeyAsync("t:5:t-chk|s:5:sub-a");
        shredCheckConn.ExecutedCommands.Last().Parameters["ShredReason"].Value.Should().Be("GDPR / Right to Erasure");
        shredCheckConn.CreatedTransactions.Last().Committed.Should().BeTrue();

        await shredCheckProvider.ShredKeyAsync(new TenantId("t-chk"), "sub-b");
        shredCheckConn.ExecutedCommands.Last().Parameters["ShredReason"].Value.Should().Be("GDPR / Right to Erasure");
        shredCheckConn.CreatedTransactions.Last().Committed.Should().BeTrue();

        await shredCheckProvider.ShredSubjectKeyAsync(new TenantId("t-chk"), "sub-c", reason: "Custom legal hold");
        shredCheckConn.ExecutedCommands.Last().Parameters["ShredReason"].Value.Should().Be("Custom legal hold");

        await shredCheckProvider.ShredSubjectKeyAsync(new TenantId("t-chk"), "sub-d", reason: null);
        shredCheckConn.ExecutedCommands.Last().Parameters["ShredReason"].Value.Should().Be("GDPR / Right to Erasure");

        await shredCheckProvider.ShredSubjectKeyAsync(new TenantId("t-chk"), "sub-e", reason: "");
        shredCheckConn.ExecutedCommands.Last().Parameters["ShredReason"].Value.Should().Be("GDPR / Right to Erasure");

        // 8. Concurrent inner double-check cache paths (in-memory, DB active, DB shredded, VerifyShredOnCacheHit=false, inner shred check, inner TTL boundary)
        await ExerciseInnerGateDoubleCheckPathsAsync(innerProtector);

        // 9. Concurrent ShredSubjectKeyAsync releases gate semaphore cleanly for blocked waiter
        await ExerciseShredGateReleaseAndEvictionAsync(innerProtector);
    }

    /// <summary>
    /// Kills memory-zeroing and cache-eviction mutants in <see cref="LocalAesGcmEnvelopeKeyProtector"/>
    /// (<c>L108</c>) and <see cref="PostgreSqlKmsAuditKeyProvider"/>
    /// (<c>L424</c>, <c>L487</c>, <c>L490</c>, <c>L491</c>, <c>L512</c>, <c>L672</c>, <c>L681</c>, <c>L690</c>).
    /// </summary>
    [Fact]
    public async Task KmsKeyProvider_And_Protector_ZeroMemoryAndCacheEviction_OnShredRefreshAndDispose()
    {
        // 1. LocalAesGcmEnvelopeKeyProtector.Dispose() zeroes _kek (kills L108)
        var protector = new LocalAesGcmEnvelopeKeyProtector(RandomNumberGenerator.GetBytes(32));
        var kekBytes = GetProtectorKekBytes(protector);
        kekBytes.Should().Contain(b => b != 0);
        protector.Dispose();
        kekBytes.Should().AllSatisfy(b => b.Should().Be(0));

        using var innerProtector = new LocalAesGcmEnvelopeKeyProtector(RandomNumberGenerator.GetBytes(32));

        // 2. ShredSubjectKeyAsync evicts _dekCache entry and zeroes Dek bytes (kills L424, L690)
        using (var shredEvictProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DekCacheTtl = TimeSpan.FromMinutes(5)
            },
            innerProtector))
        {
            await shredEvictProvider.GetEncryptionKeyAsync(new TenantId("t-ev"), "s-ev");
            const string compositeKey = "t:4:t-ev|s:4:s-ev";
            var cache = GetDekCache(shredEvictProvider);
            cache.Contains(compositeKey).Should().BeTrue();
            var cachedDek = GetCachedDekBytes(cache, compositeKey);
            cachedDek.Should().Contain(b => b != 0);

            await shredEvictProvider.ShredSubjectKeyAsync(new TenantId("t-ev"), "s-ev");
            cache.Count.Should().Be(0);
            cachedDek.Should().AllSatisfy(b => b.Should().Be(0));
        }

        // 3. Dispose() zeroes _dekCache DEKs, clears _dekCache, and zeroes _integrityMasterKey (kills L487, L490, L491)
        var dispProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DekCacheTtl = TimeSpan.FromMinutes(5)
            },
            innerProtector);
        await dispProvider.GetEncryptionKeyAsync(new TenantId("t-dp"), "s-dp");
        var dispCache = GetDekCache(dispProvider);
        var dispCachedDek = GetCachedDekBytes(dispCache, "t:4:t-dp|s:4:s-dp");
        var masterKeyBytes = GetIntegrityMasterKeyBytes(dispProvider);
        dispCachedDek.Should().Contain(b => b != 0);
        masterKeyBytes.Should().Contain(b => b != 0);

        dispProvider.Dispose();
        dispCache.Count.Should().Be(0);
        dispCachedDek.Should().AllSatisfy(b => b.Should().Be(0));
        masterKeyBytes.Should().AllSatisfy(b => b.Should().Be(0));

        // 4. VerifyShredOnCacheHit = true detecting DB shred evicts _dekCache and zeroes Dek (kills L512)
        var capturing = new CountingEnvelopeProtector(innerProtector);
        var dbConn = new FakeDbConnection();
        dbConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(KeyRowColumns, []));
        dbConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            KeyRowColumns,
            [["t-db-ev", "s-db-ev", capturing.LastWrappedDek, "kms://v1", 1, false, DateTimeOffset.UtcNow, null]]));

        using (var dbShredProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DbConnectionFactory = () => dbConn,
                DekCacheTtl = TimeSpan.FromMinutes(5),
                VerifyShredOnCacheHit = true
            },
            capturing))
        {
            await dbShredProvider.GetEncryptionKeyAsync(new TenantId("t-db-ev"), "s-db-ev");
            const string dbComposite = "t:7:t-db-ev|s:7:s-db-ev";
            var dbCache = GetDekCache(dbShredProvider);
            dbCache.Contains(dbComposite).Should().BeTrue();
            var dbCachedDek = GetCachedDekBytes(dbCache, dbComposite);
            dbCachedDek.Should().Contain(b => b != 0);

            dbConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
                KeyStatusColumns,
                [["t-db-ev", "s-db-ev", Array.Empty<byte>(), true]]));

            await ((Func<Task>)(async () => await dbShredProvider.GetEncryptionKeyAsync(new TenantId("t-db-ev"), "s-db-ev")))
                .Should().ThrowAsync<AuditKeyShreddedException>();

            dbCache.Contains(dbComposite).Should().BeFalse();
            dbCachedDek.Should().AllSatisfy(b => b.Should().Be(0));
        }

        // 5. CacheDek zeroes old.Dek when refreshing an expired entry (kills L681)
        var t0 = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var refreshTime = new SteppingTimeProvider(t0);
        using (var refreshProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DekCacheTtl = TimeSpan.FromSeconds(10)
            },
            innerProtector,
            refreshTime))
        {
            await refreshProvider.GetEncryptionKeyAsync(new TenantId("t-ref"), "s-ref");
            const string refComposite = "t:5:t-ref|s:5:s-ref";
            var refCache = GetDekCache(refreshProvider);
            var oldDek = GetCachedDekBytes(refCache, refComposite);
            oldDek.Should().Contain(b => b != 0);

            refreshTime.Advance(TimeSpan.FromSeconds(10));
            await refreshProvider.GetEncryptionKeyAsync(new TenantId("t-ref"), "s-ref");

            oldDek.Should().AllSatisfy(b => b.Should().Be(0));
            var newDek = GetCachedDekBytes(refCache, refComposite);
            newDek.Should().Contain(b => b != 0);
            ReferenceEquals(oldDek, newDek).Should().BeFalse();
        }

        // 6. CacheDek returns early when provider is disposed mid-flight (kills L672)
        var blocking = new BlockingEnvelopeProtector(innerProtector);
        using var midDisposeCacheProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DekCacheTtl = TimeSpan.FromMinutes(5)
            },
            blocking);

        var inFlight = midDisposeCacheProvider.GetEncryptionKeyAsync(new TenantId("t-cd"), "s-cd").AsTask();
        await blocking.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        midDisposeCacheProvider.Dispose();
        blocking.Release();
        await inFlight;

        GetDekCache(midDisposeCacheProvider).Count.Should().Be(0);
    }

    private static async Task ExerciseInnerGateDoubleCheckPathsAsync(LocalAesGcmEnvelopeKeyProtector innerProtector)
    {
        // A. In-memory double-check hit (no DB): Task 2 reuses Task 1's cached DEK inside gate without re-wrapping
        var blockingMem = new BlockingEnvelopeProtector(innerProtector);
        using var memProv = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DekCacheTtl = TimeSpan.FromMinutes(1)
            },
            blockingMem);

        var t1 = memProv.GetEncryptionKeyAsync(new TenantId("t-in"), "s-in").AsTask();
        await blockingMem.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var t2 = memProv.GetEncryptionKeyAsync(new TenantId("t-in"), "s-in").AsTask();
        await Task.Delay(20);
        blockingMem.Release();

        var r1 = await t1;
        var r2 = await t2.WaitAsync(TimeSpan.FromSeconds(5));
        r2.Should().Equal(r1);
        blockingMem.WrapCalls.Should().Be(1);
        memProv.ActiveGateCount.Should().Be(0);

        // B. Inner gate shred check after concurrent ShredSubjectKeyAsync (kills line 287 NoCoverage)
        var blockingShred = new BlockingEnvelopeProtector(innerProtector);
        using var shredGateProv = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions { IntegrityMasterKey = RandomNumberGenerator.GetBytes(32) },
            blockingShred);

        var holder = shredGateProv.GetEncryptionKeyAsync(new TenantId("t-sg"), "s-sg").AsTask();
        await blockingShred.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var shredTask = shredGateProv.ShredSubjectKeyAsync(new TenantId("t-sg"), "s-sg").AsTask();
        await Task.Delay(20);
        var waiterAfterShred = shredGateProv.GetEncryptionKeyAsync(new TenantId("t-sg"), "s-sg").AsTask();
        await Task.Delay(20);
        blockingShred.Release();

        await holder;
        await shredTask;
        await ((Func<Task>)(async () => await waiterAfterShred.WaitAsync(TimeSpan.FromSeconds(5))))
            .Should().ThrowAsync<AuditKeyShreddedException>();
        shredGateProv.ActiveGateCount.Should().Be(0);

        // C. DB-backed inner double-check with VerifyShredOnCacheHit = true (active then shredded)
        var blockingDb = new BlockingEnvelopeProtector(innerProtector);
        var dbConn = new FakeDbConnection();
        dbConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(KeyRowColumns, []));

        using var dbProv = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DbConnectionFactory = () => dbConn,
                DekCacheTtl = TimeSpan.FromMinutes(1),
                VerifyShredOnCacheHit = true
            },
            blockingDb);

        var dbT1 = dbProv.GetEncryptionKeyAsync(new TenantId("t-db-in"), "s-1").AsTask();
        await blockingDb.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var dbT2 = dbProv.GetEncryptionKeyAsync(new TenantId("t-db-in"), "s-1").AsTask();
        await Task.Delay(20);

        // Enqueue re-select for Task 1, then active status row for Task 2's inner IsShreddedInDbAsync
        dbConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            KeyRowColumns,
            [["t-db-in", "s-1", blockingDb.LastWrappedDek, "kms://v1", 1, false, DateTimeOffset.UtcNow, null]]));
        dbConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            KeyStatusColumns,
            [["t-db-in", "s-1", blockingDb.LastWrappedDek, false]]));

        blockingDb.Release();
        var dbR1 = await dbT1;
        var dbR2 = await dbT2.WaitAsync(TimeSpan.FromSeconds(5));
        dbR2.Should().Equal(dbR1);
        blockingDb.WrapCalls.Should().Be(1);

        // C2: DB-backed inner double-check detects shredded in DB and throws AuditKeyShreddedException
        var blockingDbShred = new BlockingEnvelopeProtector(innerProtector);
        var dbConnShred = new FakeDbConnection();
        dbConnShred.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(KeyRowColumns, []));
        using var dbProvShred = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DbConnectionFactory = () => dbConnShred,
                DekCacheTtl = TimeSpan.FromMinutes(1),
                VerifyShredOnCacheHit = true
            },
            blockingDbShred);

        var dbS1 = dbProvShred.GetEncryptionKeyAsync(new TenantId("t-db-sh"), "s-1").AsTask();
        await blockingDbShred.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var dbS2 = dbProvShred.GetEncryptionKeyAsync(new TenantId("t-db-sh"), "s-1").AsTask();
        await Task.Delay(20);

        dbConnShred.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            KeyRowColumns,
            [["t-db-sh", "s-1", blockingDbShred.LastWrappedDek, "kms://v1", 1, false, DateTimeOffset.UtcNow, null]]));
        dbConnShred.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            KeyStatusColumns,
            [["t-db-sh", "s-1", Array.Empty<byte>(), true]]));

        blockingDbShred.Release();
        await dbS1;
        await ((Func<Task>)(async () => await dbS2.WaitAsync(TimeSpan.FromSeconds(5))))
            .Should().ThrowAsync<AuditKeyShreddedException>();

        // D. DB-backed inner double-check with VerifyShredOnCacheHit = false skips IsShreddedInDbAsync
        var blockingNoVerify = new BlockingEnvelopeProtector(innerProtector);
        var noVerConn = new FakeDbConnection();
        noVerConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(KeyRowColumns, []));
        using var noVerProv = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DbConnectionFactory = () => noVerConn,
                DekCacheTtl = TimeSpan.FromMinutes(1),
                VerifyShredOnCacheHit = false
            },
            blockingNoVerify);

        var nv1 = noVerProv.GetEncryptionKeyAsync(new TenantId("t-nv"), "s-1").AsTask();
        await blockingNoVerify.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var nv2 = noVerProv.GetEncryptionKeyAsync(new TenantId("t-nv"), "s-1").AsTask();
        await Task.Delay(20);
        noVerConn.ReaderQueues.Enqueue(_ => FakeDbDataReaderFactory.CreateRaw(
            KeyRowColumns,
            [["t-nv", "s-1", blockingNoVerify.LastWrappedDek, "kms://v1", 1, false, DateTimeOffset.UtcNow, null]]));
        blockingNoVerify.Release();

        var nvR1 = await nv1;
        var nvR2 = await nv2.WaitAsync(TimeSpan.FromSeconds(5));
        nvR2.Should().Equal(nvR1);
        noVerConn.ExecutedCommands.Should().HaveCount(4);
        noVerConn.ExecutedCommands.Count(c => c.CommandText.Contains("set_config")).Should().Be(1);

        // E. Inner check exact TTL boundary (now == rechecked.ExpiresAt -> miss and re-wrap) and pre-expiry (now < ExpiresAt -> hit)
        var t0 = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        // Calls 1..4 return t0 (T1 outer, T1 inner, T2 outer, T1 CacheDek); Call 5+ return t0 + 10s (T2 inner == ExpiresAt)
        var exactExpiryTime = new SequenceTimeProvider([t0, t0, t0, t0], t0.AddSeconds(10));
        var blockingBoundary = new BlockingEnvelopeProtector(innerProtector);
        using var boundaryProv = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DekCacheTtl = TimeSpan.FromSeconds(10)
            },
            blockingBoundary,
            exactExpiryTime);

        var b1 = boundaryProv.GetEncryptionKeyAsync(new TenantId("t-bnd"), "s-bnd").AsTask();
        await blockingBoundary.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var b2 = boundaryProv.GetEncryptionKeyAsync(new TenantId("t-bnd"), "s-bnd").AsTask();
        await Task.Delay(20);
        blockingBoundary.Release();
        var br1 = await b1;
        var br2 = await b2.WaitAsync(TimeSpan.FromSeconds(5));
        br2.Should().NotEqual(br1);
        blockingBoundary.WrapCalls.Should().Be(2);

        // Pre-expiry in inner check (t0 + 5s < t0 + 10s -> hits inner cache)
        var preExpiryTime = new SequenceTimeProvider([t0, t0, t0, t0], t0.AddSeconds(5));
        var blockingPreExpiry = new BlockingEnvelopeProtector(innerProtector);
        using var preExpiryProv = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DekCacheTtl = TimeSpan.FromSeconds(10)
            },
            blockingPreExpiry,
            preExpiryTime);

        var p1 = preExpiryProv.GetEncryptionKeyAsync(new TenantId("t-pre"), "s-pre").AsTask();
        await blockingPreExpiry.Entered.WaitAsync(TimeSpan.FromSeconds(5));
        var p2 = preExpiryProv.GetEncryptionKeyAsync(new TenantId("t-pre"), "s-pre").AsTask();
        await Task.Delay(20);
        blockingPreExpiry.Release();
        var pr1 = await p1;
        var pr2 = await p2.WaitAsync(TimeSpan.FromSeconds(5));
        pr2.Should().Equal(pr1);
        blockingPreExpiry.WrapCalls.Should().Be(1);
    }

    private static async Task ExerciseShredGateReleaseAndEvictionAsync(LocalAesGcmEnvelopeKeyProtector innerProtector)
    {
        var enteredShred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseShred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var conn = new FakeDbConnection();
        conn.OnCommandExecute = cmd =>
        {
            if (cmd.CommandText.Contains("ON CONFLICT (tenant_id, subject_id) DO UPDATE"))
            {
                enteredShred.TrySetResult();
                releaseShred.Task.GetAwaiter().GetResult();
            }
            return null;
        };

        using var provider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                IntegrityMasterKey = RandomNumberGenerator.GetBytes(32),
                DbConnectionFactory = () => conn
            },
            innerProtector);

        var shredTask = Task.Run(() => provider.ShredSubjectKeyAsync(new TenantId("t-sh-gate"), "s-1").AsTask());
        await enteredShred.Task.WaitAsync(TimeSpan.FromSeconds(5));
        provider.ActiveGateCount.Should().Be(1);

        var blockedGet = provider.GetEncryptionKeyAsync(new TenantId("t-sh-gate"), "s-1").AsTask();
        await Task.Delay(20);
        releaseShred.TrySetResult();

        await shredTask;
        await ((Func<Task>)(async () => await blockedGet.WaitAsync(TimeSpan.FromSeconds(5))))
            .Should().ThrowAsync<AuditKeyShreddedException>();
        provider.ActiveGateCount.Should().Be(0);
    }

    private sealed class NoOpStoreAuditBuilder(IServiceCollection services) : IAuditBuilder
    {
        public IServiceCollection Services { get; } = services;

        public IAuditBuilder UseActorProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
            where TProvider : class, IAuditActorProvider => this;

        public IAuditBuilder EnableIntegrityChain() => this;

        public IAuditBuilder UseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
            where TStore : class, IAuditStore => this;
    }

    private sealed class SteppingTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class SequenceTimeProvider(DateTimeOffset[] initialSequence, DateTimeOffset subsequent) : TimeProvider
    {
        private int _index;

        public override DateTimeOffset GetUtcNow()
        {
            var idx = Interlocked.Increment(ref _index) - 1;
            return idx < initialSequence.Length ? initialSequence[idx] : subsequent;
        }
    }

    private sealed class CountingEnvelopeProtector(IKmsEnvelopeKeyProtector inner) : IKmsEnvelopeKeyProtector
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

    private sealed class BlockingEnvelopeProtector(IKmsEnvelopeKeyProtector inner) : IKmsEnvelopeKeyProtector
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;
        public int WrapCalls { get; private set; }
        public byte[] LastWrappedDek { get; private set; } = [];

        public void Release() => _release.TrySetResult();

        public async ValueTask<byte[]> WrapKeyAsync(
            ReadOnlyMemory<byte> plaintextKey,
            ReadOnlyMemory<byte> associatedData,
            CancellationToken cancellationToken = default)
        {
            WrapCalls++;
            var wrapped = await inner.WrapKeyAsync(plaintextKey, associatedData, cancellationToken).ConfigureAwait(false);
            LastWrappedDek = wrapped;
            if (WrapCalls == 1)
            {
                _entered.TrySetResult();
                await _release.Task.ConfigureAwait(false);
            }
            return wrapped;
        }

        public ValueTask<byte[]> UnwrapKeyAsync(
            ReadOnlyMemory<byte> wrappedKey,
            ReadOnlyMemory<byte> associatedData,
            CancellationToken cancellationToken = default) =>
            inner.UnwrapKeyAsync(wrappedKey, associatedData, cancellationToken);
    }

    private sealed class CancellingOnReadDbDataReader(DbDataReader inner, CancellationTokenSource cts) : DbDataReader
    {
        public override int FieldCount => inner.FieldCount;
        public override bool HasRows => inner.HasRows;
        public override bool IsClosed => inner.IsClosed;
        public override int RecordsAffected => inner.RecordsAffected;
        public override int Depth => inner.Depth;
        public override object this[int ordinal] => inner[ordinal];
        public override object this[string name] => inner[name];

        public override bool Read()
        {
            var hasRow = inner.Read();
            if (hasRow)
            {
                cts.Cancel();
            }
            return hasRow;
        }

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());
        public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);
        public override byte GetByte(int ordinal) => inner.GetByte(ordinal);
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
            inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
        public override char GetChar(int ordinal) => inner.GetChar(ordinal);
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
            inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
        public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
        public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
        public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
        public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
        public override System.Collections.IEnumerator GetEnumerator() => inner.GetEnumerator();

        [UnconditionalSuppressMessage("Trimming", "IL2073", Justification = "Forwards test reader field type.")]
        [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
        public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);

        public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);
        public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);
        public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);
        public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);
        public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);
        public override string GetName(int ordinal) => inner.GetName(ordinal);
        public override int GetOrdinal(string name) => inner.GetOrdinal(name);
        public override string GetString(int ordinal) => inner.GetString(ordinal);
        public override object GetValue(int ordinal) => inner.GetValue(ordinal);
        public override int GetValues(object[] values) => inner.GetValues(values);
        public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);
        public override bool NextResult() => inner.NextResult();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private sealed class CountingAuditIntegrityProvider(IAuditIntegrityProvider inner) : IAuditIntegrityProvider
    {
        public int KeyCallCount { get; private set; }

        public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId)
        {
            KeyCallCount++;
            return inner.GetCurrentKey(tenantId);
        }

        public ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId)
        {
            KeyCallCount++;
            return inner.GetKey(tenantId, keyId);
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Test reflection inspects private fields of known PostgreSQL provider types.")]
    private static IDictionary GetDekCache(PostgreSqlKmsAuditKeyProvider provider) =>
        (IDictionary)typeof(PostgreSqlKmsAuditKeyProvider)
            .GetField("_dekCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(provider)!;

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Test reflection inspects private nested CachedDek type.")]
    private static byte[] GetCachedDekBytes(IDictionary cache, string compositeKey)
    {
        var entry = cache[compositeKey]!;
        return (byte[])entry.GetType().GetProperty("Dek", BindingFlags.Instance | BindingFlags.Public)!.GetValue(entry)!;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Test reflection inspects private _integrityMasterKey field.")]
    private static byte[] GetIntegrityMasterKeyBytes(PostgreSqlKmsAuditKeyProvider provider) =>
        (byte[])typeof(PostgreSqlKmsAuditKeyProvider)
            .GetField("_integrityMasterKey", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(provider)!;

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Test reflection inspects private _kek field.")]
    private static byte[] GetProtectorKekBytes(LocalAesGcmEnvelopeKeyProtector protector) =>
        (byte[])typeof(LocalAesGcmEnvelopeKeyProtector)
            .GetField("_kek", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(protector)!;

    private sealed class CallbackTimeProvider : TimeProvider
    {
        public Action? OnGetUtcNow { get; set; }

        public override DateTimeOffset GetUtcNow()
        {
            OnGetUtcNow?.Invoke();
            return DateTimeOffset.UtcNow;
        }
    }
}
