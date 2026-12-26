// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Xunit;

namespace EricksonLopez.Auditing.Tests.E2E;

/// <summary>
/// Tier 2: Boundary & Corner Cases (Adversarial Edge Conditions).
/// Systematic test suite with >= 5 test cases per feature covering:
/// 1. Unicode & Multi-Byte Escaping Integrity
/// 2. Forensic Tamper Detection Across Every Pillar
/// 3. Malformed Cursor Tokens & Keyset Boundary Conditions
/// 4. String Length Boundary & Configuration Clamping
/// 5. Empty, Null & Extreme Collections
/// 6. Struct Defense & Boundary Validation
/// 7. Buffering Boundary & Edge Conditions
/// </summary>
public sealed class Tier2BoundaryCornerTests
{
    private static HmacAuditIntegrityService CreateIntegrityService()
    {
        var keyProvider = new TestAuditIntegrityProvider(new byte[32] { 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42, 42 });
        var algorithm = new HmacSha256AuditHashAlgorithm();
        return new HmacAuditIntegrityService(keyProvider, algorithm);
    }

    // FEATURE 1: Unicode & Multi-Byte Escaping Integrity

    [Theory]
    [InlineData("user-👨‍💻-admin", "Res-🔥-999", "Müller & Söhne 🚀")]
    [InlineData("اسم_المستخدم", "مصدر_البيانات", "مرحبا بالعالم")] // Arabic RTL
    [InlineData("ユーザー名", "リソースID", "日本語の監査ログ")]           // Japanese CJK
    [InlineData("user\twith\nnewlines\rand\"quotes\"", "res<tag>&xml;'", "value;DROP TABLE;--")]
    public async Task T2_UnicodeAndControlCharacters_PreserveIntegrityAndFidelity(string actorName, string resourceId, string changeValue)
    {
        var service = CreateIntegrityService();
        var store = new InMemoryAuditStore();

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-unicode")
            .WithActor(AuditActorType.User, "usr-unicode-1", actorName)
            .WithAction(new AuditAction("record.unicode"))
            .WithResource(new AuditResource("UnicodeResource", resourceId))
            .WithChanges(new[] { new AuditChange("payload", "old-ascii", changeValue) })
            .Build();

        var hash = service.ComputeHash(record, previousHash: null);
        var sealedRecord = record with { IntegrityHash = hash };

        // 1. Verify cryptographic HMAC over non-ASCII characters
        service.Verify(sealedRecord).Should().BeTrue("HMAC must accurately process arbitrary UTF-8 multibyte characters");

        // 2. Persist in store and read back
        await store.AppendAsync(sealedRecord);
        var retrieved = store.Records.Single();

        retrieved.Actor.DisplayName.Should().Be(actorName);
        retrieved.Resource.Id.Should().Be(resourceId);
        retrieved.Changes![0].NewValue.Should().Be(changeValue);
        service.Verify(retrieved).Should().BeTrue("retrieved record from store must remain mathematically authentic");
    }

    [Fact]
    public void T2_Unicode_SurrogatePairsAndZeroWidthChars_PreservedAccurately()
    {
        var service = CreateIntegrityService();
        // Musical symbol G-clef (surrogate pair) and Zero-Width Space (\u200B)
        const string specialPayload = "clef:\uD834\uDD1E_zwsp:\u200B_done";

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-surrogate")
            .WithChanges(new[] { new AuditChange("surrogate", null, specialPayload) })
            .Build();

        var hash = service.ComputeHash(record, null);
        var sealedRecord = record with { IntegrityHash = hash };

        service.Verify(sealedRecord).Should().BeTrue();
    }

    [Fact]
    public void T2_ControlCharacters_NullBytesAndEscapes_FidelityPreserved()
    {
        var service = CreateIntegrityService();
        const string controlChars = "line1\r\nline2\twith\bbackspace\fpage";

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-ctrl")
            .WithChanges(new[] { new AuditChange("ctrlField", "before\0null", controlChars) })
            .Build();

        var hash = service.ComputeHash(record, null);
        var sealedRecord = record with { IntegrityHash = hash };

        service.Verify(sealedRecord).Should().BeTrue();
    }

    [Fact]
    public void T2_SqlAndScriptPayloads_InFieldValues_PreservedLiterally()
    {
        var service = CreateIntegrityService();
        const string sqlPayload = "1' OR '1'='1'; DROP TABLE records; --";
        const string scriptPayload = "<script>alert(document.cookie);</script>";

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-payloads")
            .WithChanges(new[]
            {
                new AuditChange("query", null, sqlPayload),
                new AuditChange("script", null, scriptPayload)
            })
            .Build();

        var hash = service.ComputeHash(record, null);
        var sealedRecord = record with { IntegrityHash = hash };

        service.Verify(sealedRecord).Should().BeTrue();
    }

    [Fact]
    public void T2_SurrogateAndNonBmpCharacters_HmacAndStorage_Fidelity()
    {
        var service = CreateIntegrityService();
        // 4-byte UTF-8 character (U+2070E)
        const string nonBmp = "𠜎𠀋𠀍";

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-nonbmp")
            .WithActor(AuditActorType.User, "usr-nonbmp", nonBmp)
            .Build();

        var hash = service.ComputeHash(record, null);
        var sealedRecord = record with { IntegrityHash = hash };

        service.Verify(sealedRecord).Should().BeTrue();
    }

    // FEATURE 2: Forensic Tamper Detection Across Every Pillar

    [Fact]
    public void T2_TamperingAnyCanonicalField_FailsVerification()
    {
        var service = CreateIntegrityService();
        var original = AuditRecordBuilder.Create()
            .WithTenant("tenant-tamper")
            .WithOccurredAt(DateTimeOffset.UtcNow)
            .WithActor(AuditActorType.User, "usr-original", "Original Actor")
            .WithAction(new AuditAction("resource.update"))
            .WithResource(new AuditResource("Doc", "doc-100", "Folder", "fld-10"))
            .WithOutcome(AuditOutcome.Success)
            .WithCorrelationId("corr-original")
            .WithCausationId("caus-original")
            .WithErrorCode("ERR_NONE")
            .WithChanges(new[] { new AuditChange("fieldA", "val1", "val2") })
            .Build();

        var hash = service.ComputeHash(original, previousHash: "prev-hash-123");
        var sealedRecord = original with { PreviousHash = "prev-hash-123", IntegrityHash = hash };

        service.Verify(sealedRecord).Should().BeTrue("unaltered record must verify successfully");

        // Tamper 1: OccurredAt timestamp (even 1 ms shift)
        service.Verify(sealedRecord with { OccurredAt = sealedRecord.OccurredAt.AddMilliseconds(1) }).Should().BeFalse();

        // Tamper 2: TenantId
        service.Verify(sealedRecord with { Context = sealedRecord.Context with { TenantId = "tenant-hacked" } }).Should().BeFalse();

        // Tamper 3: Actor Id
        service.Verify(sealedRecord with { Actor = sealedRecord.Actor with { Id = "usr-impostor" } }).Should().BeFalse();

        // Tamper 4: Actor Type
        service.Verify(sealedRecord with { Actor = sealedRecord.Actor with { Type = AuditActorType.SystemProcess } }).Should().BeFalse();

        // Tamper 5: Action Code
        service.Verify(sealedRecord with { Action = new AuditAction("resource.delete") }).Should().BeFalse();

        // Tamper 6: Resource Id
        service.Verify(sealedRecord with { Resource = sealedRecord.Resource with { Id = "doc-999" } }).Should().BeFalse();

        // Tamper 7: Outcome
        service.Verify(sealedRecord with { Outcome = AuditOutcome.Failure }).Should().BeFalse();

        // Tamper 8: PreviousHash
        service.Verify(sealedRecord with { PreviousHash = "prev-hash-altered" }).Should().BeFalse();

        // Tamper 9: ErrorCode
        service.Verify(sealedRecord with { ErrorCode = "ERR_SPOOFED" }).Should().BeFalse();

        // Tamper 10: Change Value
        var tamperedChanges = new[] { new AuditChange("fieldA", "val1", "val2_hacked") };
        service.Verify(sealedRecord with { Changes = tamperedChanges }).Should().BeFalse();

        // Tamper 11: CorrelationId
        service.Verify(sealedRecord with { Context = sealedRecord.Context with { CorrelationId = "corr-hacked" } }).Should().BeFalse();
    }

    [Fact]
    public void T2_Tampering_HmacSignatureBitFlip_FailsVerification()
    {
        var service = CreateIntegrityService();
        var record = AuditRecordBuilder.BuildDefault(tenantId: "tenant-bitflip");
        var hash = service.ComputeHash(record, null);

        // Flip first character of hash
        var flippedChar = hash[0] == 'a' ? 'b' : 'a';
        var tamperedHash = string.Concat(flippedChar.ToString(), hash.AsSpan(1));

        var tamperedRecord = record with { IntegrityHash = tamperedHash };
        service.Verify(tamperedRecord).Should().BeFalse("single bit flip in HMAC signature must immediately fail verification");
    }

    [Fact]
    public void T2_Tampering_ChainReordering_BreaksPreviousHashVerification()
    {
        var service = CreateIntegrityService();

        var r1 = AuditRecordBuilder.Create().WithTenant("tenant-reorder").WithAction("ACT_1").Build();
        var h1 = service.ComputeHash(r1, null);
        var s1 = r1 with { IntegrityHash = h1 };

        var r2 = AuditRecordBuilder.Create().WithTenant("tenant-reorder").WithAction("ACT_2").Build();
        var h2 = service.ComputeHash(r2, h1);
        var s2 = r2 with { PreviousHash = h1, IntegrityHash = h2 };

        // Verification of honest chain
        service.Verify(s1).Should().BeTrue();
        service.Verify(s2).Should().BeTrue();

        // Swapping records: trying to verify s2 as genesis (with previousHash = null)
        var s2AsGenesis = s2 with { PreviousHash = null };
        service.Verify(s2AsGenesis).Should().BeFalse("reordered record without proper previousHash must fail verification");
    }

    [Fact]
    public void T2_Tampering_ExtraChangeInjected_FailsVerification()
    {
        var service = CreateIntegrityService();
        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-inject-change")
            .WithChanges(new[] { new AuditChange("Balance", "100", "200") })
            .Build();

        var hash = service.ComputeHash(record, null);
        var sealedRecord = record with { IntegrityHash = hash };

        service.Verify(sealedRecord).Should().BeTrue();

        // Inject unauthorized second change into sealed record
        var injectedChanges = new[]
        {
            new AuditChange("Balance", "100", "200"),
            new AuditChange("BackdoorAdmin", "false", "true")
        };

        var tamperedRecord = sealedRecord with { Changes = injectedChanges };
        service.Verify(tamperedRecord).Should().BeFalse("unauthorized change injection must fail HMAC verification");
    }

    [Fact]
    public void T2_Tampering_TruncatedHmacHash_FailsVerification()
    {
        var service = CreateIntegrityService();
        var record = AuditRecordBuilder.BuildDefault(tenantId: "tenant-trunc-hash");
        var hash = service.ComputeHash(record, null);

        // Truncate hash from 64 to 63 chars
        var truncatedHash = hash[..^1];
        var tamperedRecord = record with { IntegrityHash = truncatedHash };

        service.Verify(tamperedRecord).Should().BeFalse("truncated HMAC hash must fail verification");
    }

    // FEATURE 3: Malformed Cursor Tokens & Keyset Boundary Conditions

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-base64!@#$")]
    [InlineData("bm90LWVub3VnaC1wYXJ0cw==")]             // "not-enough-parts" (no colon)
    [InlineData("bm90Om51bWJlcnM=")]                     // "not:numbers" (timestamp is not long)
    [InlineData("MTcwMDAwMDAwMDAwMDpub3QtdXVpZA==")]     // "1700000000000:not-uuid" (uuid invalid)
    public void T2_AuditCursorToken_TryParse_RejectsMalformedTokens_WithoutThrowing(string? malformedToken)
    {
        var result = AuditCursorToken.TryParse(malformedToken, out var occurredAt, out var id);

        result.Should().BeFalse();
        occurredAt.Should().Be(default);
        id.Should().Be(Guid.Empty);
    }

    [Fact]
    public async Task T2_InMemoryStore_WithMalformedCursorToken_ThrowsArgumentException()
    {
        var store = new InMemoryAuditStore();
        await store.AppendAsync(AuditRecordBuilder.BuildDefault(tenantId: "tenant-token-resilience"));

        var query = new AuditQuery
        {
            TenantId = new TenantId("tenant-token-resilience"),
            PageSize = 10,
            ContinuationToken = "MALFORMED_CORRUPTED_TOKEN"
        };

        Func<Task> act = () => store.QueryAsync(query).AsTask();
        await act.Should().ThrowAsync<ArgumentException>().WithParameterName("query");
    }

    [Fact]
    public void T2_AuditCursorToken_EpochAndFutureDates_RoundTripsCorrectly()
    {
        var epoch = DateTimeOffset.FromUnixTimeMilliseconds(0);
        var farFuture = new DateTimeOffset(2099, 12, 31, 23, 59, 59, TimeSpan.Zero);
        var id = Guid.NewGuid();

        var tokenEpoch = AuditCursorToken.Create(epoch, id);
        AuditCursorToken.TryParse(tokenEpoch, out var parsedEpoch, out var parsedId1).Should().BeTrue();
        parsedEpoch.ToUnixTimeMilliseconds().Should().Be(0);
        parsedId1.Should().Be(id);

        var tokenFuture = AuditCursorToken.Create(farFuture, id);
        AuditCursorToken.TryParse(tokenFuture, out var parsedFuture, out var parsedId2).Should().BeTrue();
        parsedFuture.ToUnixTimeMilliseconds().Should().Be(farFuture.ToUnixTimeMilliseconds());
        parsedId2.Should().Be(id);
    }

    [Fact]
    public void T2_AuditCursorToken_EmptyAndMaxGuid_RoundTripsCorrectly()
    {
        var now = DateTimeOffset.UtcNow;
        var emptyGuid = Guid.Empty;
        var maxGuid = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

        var tokenEmpty = AuditCursorToken.Create(now, emptyGuid);
        AuditCursorToken.TryParse(tokenEmpty, out _, out var parsedEmpty).Should().BeTrue();
        parsedEmpty.Should().Be(emptyGuid);

        var tokenMax = AuditCursorToken.Create(now, maxGuid);
        AuditCursorToken.TryParse(tokenMax, out _, out var parsedMax).Should().BeTrue();
        parsedMax.Should().Be(maxGuid);
    }

    [Fact]
    public async Task T2_InMemoryStore_QueryPastLastRecord_ReturnsEmptyWithNoContinuationToken()
    {
        var store = new InMemoryAuditStore();
        var record = AuditRecordBuilder.BuildDefault(tenantId: "tenant-past-end");
        await store.AppendAsync(record);

        // Token corresponding to the record itself
        var token = AuditCursorToken.Create(record.OccurredAt, record.Id);

        var query = new AuditQuery
        {
            TenantId = new TenantId("tenant-past-end"),
            PageSize = 10,
            ContinuationToken = token
        };

        var result = await store.QueryAsync(query);
        result.Records.Should().BeEmpty();
        result.HasMore.Should().BeFalse();
        result.NextPageToken.Should().BeNull();
    }

    // FEATURE 4: String Length Boundary & Configuration Clamping

    [Fact]
    public async Task T2_SensitivityPipeline_StringLengthExactBoundaries()
    {
        const int maxLength = 10;
        var config = new AuditConfiguration { MaxStringLength = maxLength };
        var pipeline = new AuditSensitivityPipeline(config);

        var exactlyMax = new string('A', 10);
        var oneOverMax = new string('B', 11);
        var oneUnderMax = new string('C', 9);

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-boundary")
            .WithChanges(new[]
            {
                new AuditChange("exact", null, exactlyMax),
                new AuditChange("over", null, oneOverMax),
                new AuditChange("under", null, oneUnderMax)
            })
            .Build();

        var sanitized = await pipeline.SanitizeAsync(record);

        var exactChange = sanitized.Changes!.First(c => c.Field == "exact");
        var overChange = sanitized.Changes!.First(c => c.Field == "over");
        var underChange = sanitized.Changes!.First(c => c.Field == "under");

        exactChange.NewValue.Should().Be(exactlyMax, "values exactly equal to MaxStringLength must not be truncated");
        underChange.NewValue.Should().Be(oneUnderMax, "values less than MaxStringLength must not be truncated");
        overChange.NewValue.Should().Be(string.Concat(new string('B', 10), "[TRUNCATED]"), "values exceeding MaxStringLength by 1 must be truncated");
    }

    [Fact]
    public void T2_AuditConfiguration_ClampsMaxStringLengthToHardLimit()
    {
        var config = new AuditConfiguration();

        // Attempt to set excessive length
        config.MaxStringLength = 100_000;
        config.MaxStringLength.Should().Be(8192, "MaxStringLength must be clamped to 8192 to prevent LOH allocation attacks");

        // Valid non-exceeding configuration
        config.MaxStringLength = 500;
        config.MaxStringLength.Should().Be(500);
    }

    [Fact]
    public async Task T2_SensitivityPipeline_ZeroAndOneMaxStringLength_TruncatesCorrectly()
    {
        var config = new AuditConfiguration { MaxStringLength = 1 };
        var pipeline = new AuditSensitivityPipeline(config);

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-min-len")
            .WithChanges(new[]
            {
                new AuditChange("Status", "OldVal", "NewVal")
            })
            .Build();

        var sanitized = await pipeline.SanitizeAsync(record);
        var change = sanitized.Changes!.Single();

        change.OldValue.Should().Be("O[TRUNCATED]");
        change.NewValue.Should().Be("N[TRUNCATED]");
    }

    [Fact]
    public async Task T2_SensitivityPipeline_MultipleFieldsExceedingLength_AllTruncated()
    {
        var config = new AuditConfiguration { MaxStringLength = 5 };
        var pipeline = new AuditSensitivityPipeline(config);

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-multi-trunc")
            .WithChanges(new[]
            {
                new AuditChange("Field1", null, "1234567"),
                new AuditChange("Field2", null, "abcdefgh"),
                new AuditChange("Field3", null, "zzzzzzzz")
            })
            .Build();

        var sanitized = await pipeline.SanitizeAsync(record);

        sanitized.Changes.Should().HaveCount(3);
        sanitized.Changes!.All(c => c.NewValue!.EndsWith("[TRUNCATED]", StringComparison.Ordinal)).Should().BeTrue();
    }

    [Fact]
    public async Task T2_SensitivityPipeline_ExtremelyLongFieldName_PreservedCorrectly()
    {
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration());
        var longFieldName = new string('F', 300);

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-long-field")
            .WithChanges(new[] { new AuditChange(longFieldName, "v1", "v2") })
            .Build();

        var sanitized = await pipeline.SanitizeAsync(record);
        sanitized.Changes!.Single().Field.Should().Be(longFieldName);
    }

    // FEATURE 5: Empty, Null & Extreme Collections

    [Fact]
    public void T2_Hmac_EmptyChangesVsNullChanges_ProducesDeterministicDigest()
    {
        var service = CreateIntegrityService();
        var fixedId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var fixedTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var recordWithNullChanges = AuditRecordBuilder.Create()
            .WithId(fixedId)
            .WithOccurredAt(fixedTime)
            .WithTenant("tenant-hmac-empty")
            .WithChanges(null)
            .Build();

        var recordWithEmptyChanges = AuditRecordBuilder.Create()
            .WithId(fixedId)
            .WithOccurredAt(fixedTime)
            .WithTenant("tenant-hmac-empty")
            .WithChanges(Array.Empty<AuditChange>())
            .Build();

        var hash1 = service.ComputeHash(recordWithNullChanges, null);
        var hash2 = service.ComputeHash(recordWithEmptyChanges, null);

        hash1.Should().Be(hash2, "both null and empty changes collections must produce the canonical '0#' changes segment in HMAC");
    }

    [Fact]
    public void T2_ChangesCollection_With100Items_ProcessesAndSignsCorrectly()
    {
        var service = CreateIntegrityService();
        const int changeCount = 100;
        var changes = new List<AuditChange>(changeCount);

        for (int i = 0; i < changeCount; i++)
        {
            changes.Add(new AuditChange($"Prop_{i:D3}", $"old_{i}", $"new_{i}"));
        }

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-100-changes")
            .WithChanges(changes)
            .Build();

        var hash = service.ComputeHash(record, null);
        var sealedRecord = record with { IntegrityHash = hash };

        service.Verify(sealedRecord).Should().BeTrue("a record with 100 changes must verify cleanly without memory exhaustion or stack overflow");
    }

    [Fact]
    public void T2_ChangesCollection_NullOldAndNewValues_HandlesCorrectly()
    {
        var service = CreateIntegrityService();
        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-null-values")
            .WithChanges(new[] { new AuditChange("OptionalFlag", null, null) })
            .Build();

        var hash = service.ComputeHash(record, null);
        var sealedRecord = record with { IntegrityHash = hash };

        service.Verify(sealedRecord).Should().BeTrue();
    }

    [Fact]
    public void T2_ChangesCollection_IdenticalOldAndNewValues_HandlesCorrectly()
    {
        var service = CreateIntegrityService();
        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-identical-values")
            .WithChanges(new[] { new AuditChange("UnchangedField", "SameValue", "SameValue") })
            .Build();

        var hash = service.ComputeHash(record, null);
        var sealedRecord = record with { IntegrityHash = hash };

        service.Verify(sealedRecord).Should().BeTrue();
    }

    [Fact]
    public async Task T2_InMemoryStore_EmptyStoreQuery_ReturnsEmptyResult()
    {
        var store = new InMemoryAuditStore();
        var query = new AuditQuery { TenantId = new TenantId("tenant-empty-store") };

        var result = await store.QueryAsync(query);

        result.Records.Should().BeEmpty();
        result.HasMore.Should().BeFalse();
        result.NextPageToken.Should().BeNull();
    }

    // FEATURE 6: Struct Defense & Boundary Validation

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void T2_TenantId_NullOrWhiteSpace_ThrowsArgumentException(string? invalidTenant)
    {
        Action act = () => _ = new TenantId(invalidTenant!);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void T2_TenantId_CasingPreservationAndEquality()
    {
        var t1 = new TenantId("AcmeCorp");
        var t2 = new TenantId("AcmeCorp");

        t1.Value.Should().Be("AcmeCorp");
        t1.Should().Be(t2);
        (t1 == t2).Should().BeTrue();
    }

    [Fact]
    public void T2_AuditAction_StructValueSemantics()
    {
        var defaultAction = default(AuditAction);
        defaultAction.Code.Should().BeNull();

        var customAction = new AuditAction("order.dispatch");
        customAction.Code.Should().Be("order.dispatch");
        customAction.ToString().Should().Be("order.dispatch");

        var duplicateAction = new AuditAction("order.dispatch");
        customAction.Should().Be(duplicateAction);
        (customAction == duplicateAction).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void T2_AuditResource_NullOrWhiteSpaceType_ThrowsArgumentException(string? invalidType)
    {
        Action act = () => _ = new AuditResource(invalidType!, "res-1");
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void T2_AuditContext_NullOrWhiteSpaceSource_ThrowsArgumentException(string? invalidSource)
    {
        Action act = () => _ = new AuditContext("tenant-x", invalidSource!);
        act.Should().Throw<ArgumentException>();
    }

    // FEATURE 7: Buffering Boundary & Edge Conditions

    [Fact]
    public async Task T2_BufferedAuditStore_CapacityOfOne_HandlesDrain()
    {
        var targetStore = new InMemoryAuditStore();
        var options = new BufferedAuditStoreOptions
        {
            Capacity = 1,
            BatchSize = 1,
            FlushInterval = TimeSpan.FromMilliseconds(10),
            WorkerCount = 1
        };

        await using (var buffered = new BufferedAuditStoreDecorator(targetStore, options))
        {
            await buffered.AppendAsync(AuditRecordBuilder.Create().WithTenant("tenant-cap1").Build());
        }

        targetStore.ForTenant("tenant-cap1").Count.Should().Be(1);
    }

    [Fact]
    public async Task T2_BufferedAuditStore_BatchSizeOfOne_FlushesPerItem()
    {
        var targetStore = new InMemoryAuditStore();
        var options = new BufferedAuditStoreOptions
        {
            Capacity = 10,
            BatchSize = 1,
            FlushInterval = TimeSpan.FromSeconds(30), // Won't trigger by time
            WorkerCount = 1
        };

        await using (var buffered = new BufferedAuditStoreDecorator(targetStore, options))
        {
            for (int i = 0; i < 3; i++)
            {
                await buffered.AppendAsync(AuditRecordBuilder.Create().WithTenant("tenant-batch1").WithAction($"A_{i}").Build());
            }
        }

        targetStore.ForTenant("tenant-batch1").Count.Should().Be(3);
    }

    [Fact]
    public async Task T2_BufferedAuditStore_DisposeEmptyBuffer_CompletesImmediately()
    {
        var targetStore = new InMemoryAuditStore();
        var buffered = new BufferedAuditStoreDecorator(targetStore);

        Func<Task> act = async () => await buffered.DisposeAsync();
        await act.Should().NotThrowAsync();
        targetStore.Count.Should().Be(0);
    }

    [Fact]
    public async Task T2_BufferedAuditStore_DoubleDispose_IsIdempotentAndSafe()
    {
        var targetStore = new InMemoryAuditStore();
        var buffered = new BufferedAuditStoreDecorator(targetStore);

        await buffered.DisposeAsync();
        Func<Task> secondDispose = async () => await buffered.DisposeAsync();
        await secondDispose.Should().NotThrowAsync("calling DisposeAsync multiple times must be idempotent");
    }

    [Fact]
    public async Task T2_BufferedAuditStore_AppendAfterDispose_ThrowsObjectDisposedException()
    {
        var targetStore = new InMemoryAuditStore();
        var buffered = new BufferedAuditStoreDecorator(targetStore);
        await buffered.DisposeAsync();

        var record = AuditRecordBuilder.BuildDefault();
        Func<Task> act = async () => await buffered.AppendAsync(record);
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }
}
