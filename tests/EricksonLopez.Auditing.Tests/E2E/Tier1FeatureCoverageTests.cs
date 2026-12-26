// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.Tests.E2E;

/// <summary>
/// Tier 1: Feature Coverage (Core Happy Paths & Contract Verification).
/// Systematic test suite with >= 5 comprehensive test cases per feature:
/// 1. Temporal Monotonicity & RFC 9562 UUIDv7 (AuditId)
/// 2. Domain Models & Value Objects (AuditRecord, Actor, Action, Resource, Context, Changes)
/// 3. Ambient Context Propagation (AuditScope)
/// 4. Cryptographic HMAC Integrity Chaining (HmacAuditIntegrityService)
/// 5. Privacy & Sensitivity Redaction (AuditSensitivityPipeline)
/// 6. In-Memory Persistence & Keyset Pagination (InMemoryAuditStore)
/// 7. Outbox & Channel Buffering (BufferedAuditStoreDecorator)
/// 8. High-Level Audit Logging & DI Registration (AuditLogger & AddAuditing)
/// </summary>
public sealed class Tier1FeatureCoverageTests
{
    private static HmacAuditIntegrityService CreateIntegrityService(byte[]? key = null)
    {
        var keyBytes = key ?? new byte[32] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32 };
        var keyProvider = new TestAuditIntegrityProvider(keyBytes);
        var algorithm = new HmacSha256AuditHashAlgorithm();
        return new HmacAuditIntegrityService(keyProvider, algorithm);
    }

    // FEATURE 1: Temporal Monotonicity & RFC 9562 UUIDv7 (AuditId)

    [Fact]
    public void T1_AuditId_GeneratesMonotonicUuidV7_AndConformsToRfc9562()
    {
        var id1 = AuditId.NewId();
        var id2 = AuditId.NewId();

        id1.Should().NotBe(Guid.Empty);
        id2.Should().NotBe(Guid.Empty);
        id1.Should().NotBe(id2);

        // RFC 9562 version 7 check: 13th character (index 14 in 'D' format) is '7'
        var str1 = id1.ToString("D");
        str1[14].Should().Be('7', "UUID version bit must be 7");
        "89ab89AB".Should().Contain(str1[19].ToString(), "UUID variant bits must be 10xx");

        // Lexicographical ordering: id2 generated strictly later in time must be greater than id1
        string.CompareOrdinal(id1.ToString("N"), id2.ToString("N")).Should().BeLessThan(0);
    }

    [Fact]
    public void T1_AuditId_RoundTrip_StringFormatsAndGuidConversion()
    {
        var id = AuditId.NewId();

        // Round-trip across all standard GUID formats
        var formatD = id.ToString("D");
        var formatN = id.ToString("N");
        var formatB = id.ToString("B");
        var formatP = id.ToString("P");

        Guid.Parse(formatD).Should().Be(id);
        Guid.Parse(formatN).Should().Be(id);
        Guid.Parse(formatB).Should().Be(id);
        Guid.Parse(formatP).Should().Be(id);

        // Byte array round trip
        var bytes = id.ToByteArray();
        new Guid(bytes).Should().Be(id);
    }

    [Fact]
    public void T1_AuditId_ChronologicalComparison_AccuratelyOrdersIds()
    {
        var ids = new List<Guid>(capacity: 25);
        for (int i = 0; i < 25; i++)
        {
            ids.Add(AuditId.NewId());
        }

        var sortedIds = ids.OrderBy(x => x.ToString("N"), StringComparer.Ordinal).ToList();
        sortedIds.Should().ContainInOrder(ids);
    }

    [Fact]
    public void T1_AuditId_HighConcurrency_GeneratesUniqueIdentifiers()
    {
        const int count = 2000;
        var generated = new Guid[count];

        Parallel.For(0, count, i =>
        {
            generated[i] = AuditId.NewId();
        });

        var uniqueSet = new HashSet<Guid>(generated);
        uniqueSet.Count.Should().Be(count, "all generated AuditIds under concurrency must be strictly unique");
    }

    [Theory]
    [InlineData("018d3f2a-7b3c-7000-8000-000000000000", true)]
    [InlineData("not-a-valid-guid-string", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void T1_AuditId_TryParse_HandlesValidAndInvalidStrings(string? input, bool expectedSuccess)
    {
        var success = Guid.TryParse(input, out var parsed);
        success.Should().Be(expectedSuccess);

        if (expectedSuccess)
        {
            parsed.Should().NotBe(Guid.Empty);
        }
    }

    // FEATURE 2: Domain Model & Record Invariants

    [Fact]
    public void T1_AuditRecordBuilder_ConstructsImmutableRecordWithAllPillars()
    {
        var occurredAt = DateTimeOffset.UtcNow;
        var change1 = new AuditChange("status", "Pending", "Approved");
        var change2 = new AuditChange("amount", "100.00", "150.00");

        var record = AuditRecordBuilder.Create()
            .WithId(AuditId.NewId())
            .WithOccurredAt(occurredAt)
            .WithTenant("enterprise-corp")
            .WithActor(AuditActorType.User, "usr-889", "Alice Analyst")
            .WithAction(new AuditAction("transfer.approve"))
            .WithResource(new AuditResource("WireTransfer", "tx-99901", "Ledger", "ledger-main"))
            .WithOutcome(AuditOutcome.Success)
            .WithCorrelationId("corr-12345")
            .WithCausationId("caus-67890")
            .WithChanges(new[] { change1, change2 })
            .Build();

        record.Id.Should().NotBeEmpty();
        record.Context.TenantId.Value.Should().Be("enterprise-corp");
        record.Actor.Type.Should().Be(AuditActorType.User);
        record.Actor.Id.Should().Be("usr-889");
        record.Actor.DisplayName.Should().Be("Alice Analyst");
        record.Action.Code.Should().Be("transfer.approve");
        record.Resource.Type.Should().Be("WireTransfer");
        record.Resource.Id.Should().Be("tx-99901");
        record.Resource.AggregateType.Should().Be("Ledger");
        record.Resource.AggregateId.Should().Be("ledger-main");
        record.Outcome.Should().Be(AuditOutcome.Success);
        record.Context.CorrelationId.Should().Be("corr-12345");
        record.Context.CausationId.Should().Be("caus-67890");
        record.Changes.Should().HaveCount(2);

        // Verification of immutability via record with-expression
        var modified = record with { Outcome = AuditOutcome.Failure };
        record.Outcome.Should().Be(AuditOutcome.Success);
        modified.Outcome.Should().Be(AuditOutcome.Failure);
    }

    [Fact]
    public void T1_AuditActor_AllActorTypesAndDisplayNames_PreserveIntegrity()
    {
        var actorTypes = new[]
        {
            AuditActorType.User,
            AuditActorType.SystemProcess,
            AuditActorType.Service,
            AuditActorType.ScheduledJob,
            AuditActorType.Integration,
            AuditActorType.Anonymous
        };

        foreach (var type in actorTypes)
        {
            var actor = new AuditActor(type, $"id-{type}", $"Display {type}");
            actor.Type.Should().Be(type);
            actor.Id.Should().Be($"id-{type}");
            actor.DisplayName.Should().Be($"Display {type}");
        }
    }

    [Fact]
    public void T1_AuditAction_StandardAndCustomActions_ValidateEquality()
    {
        var standardCreate = AuditAction.Create;
        var customCreate = new AuditAction("Create");
        var customOther = new AuditAction("order.process");

        standardCreate.Should().Be(customCreate);
        standardCreate.Code.Should().Be("Create");
        customOther.Code.Should().Be("order.process");

        AuditAction.Read.Code.Should().Be("Read");
        AuditAction.Update.Code.Should().Be("Update");
        AuditAction.Delete.Code.Should().Be("Delete");
        AuditAction.Approve.Code.Should().Be("Approve");
        AuditAction.RevokePermission.Code.Should().Be("RevokePermission");
    }

    [Fact]
    public void T1_AuditResource_AggregateHierarchy_PreservesData()
    {
        var resource = new AuditResource("Invoice", "inv-2026-001", "BillingAccount", "ba-888");

        resource.Type.Should().Be("Invoice");
        resource.Id.Should().Be("inv-2026-001");
        resource.AggregateType.Should().Be("BillingAccount");
        resource.AggregateId.Should().Be("ba-888");

        var standalone = new AuditResource("Session", "sess-555");
        standalone.AggregateType.Should().BeNull();
        standalone.AggregateId.Should().BeNull();
    }

    [Theory]
    [InlineData("192.168.1.150", "192.168.1.0")]
    [InlineData("10.0.4.99", "10.0.4.0")]
    [InlineData("2001:0db8:85a3:0000:0000:8a2e:0370:7334", "2001:db8:85a3::")]
    [InlineData("invalid-ip", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void T1_AuditContext_AnonymizeIp_CorrectlyMasksIpv4AndIpv6(string? rawIp, string? expectedAnonymized)
    {
        var result = AuditContext.AnonymizeIp(rawIp);
        result.Should().Be(expectedAnonymized);
    }

    [Fact]
    public void T1_AuditChange_Redacted_ProducesSecureChangeInstance()
    {
        var redacted = AuditChange.Redacted("SecretToken");

        redacted.Field.Should().Be("SecretToken");
        redacted.IsRedacted.Should().BeTrue();
        redacted.OldValue.Should().BeNull();
        redacted.NewValue.Should().BeNull();
    }

    // FEATURE 3: Ambient Context Scope (AuditScope)

    [Fact]
    public async Task T1_AuditScope_PropagatesAmbientMetadata_AcrossAsyncFlows()
    {
        AuditScope.Current.Should().BeNull();

        var initial = new Dictionary<string, string> { ["Env"] = "Production", ["Region"] = "us-east-1" };
        using (var parentScope = AuditScope.Begin(initial))
        {
            AuditScope.Current.Should().NotBeNull();
            AuditScope.Current!.Metadata["Env"].Should().Be("Production");

            // Async propagation across thread switch
            await Task.Run(async () =>
            {
                AuditScope.Current.Should().NotBeNull();
                AuditScope.Current!.Metadata["Region"].Should().Be("us-east-1");

                // Child scope isolation
                using (var childScope = AuditScope.Begin())
                {
                    childScope.WithMetadata("Subsystem", "Payments");
                    childScope.Metadata.Should().ContainKey("Subsystem");
                    childScope.Metadata.Should().NotContainKey("Env"); // Child does not inherit
                }

                // Child disposed -> Parent restored
                AuditScope.Current.Should().NotBeNull();
                AuditScope.Current!.Metadata.Should().ContainKey("Env");
                AuditScope.Current!.Metadata.Should().NotContainKey("Subsystem");
            });

            parentScope.WithMetadata("TraceId", "trc-abc");
            parentScope.Metadata["TraceId"].Should().Be("trc-abc");
        }

        AuditScope.Current.Should().BeNull();
    }

    [Fact]
    public void T1_AuditScope_NestedChildScopes_IsolateMetadataAndRestoreParent()
    {
        using var root = AuditScope.Begin();
        root.WithMetadata("Level", "Root");

        AuditScope.Current!.Metadata["Level"].Should().Be("Root");

        using (var level1 = AuditScope.Begin())
        {
            level1.WithMetadata("Level", "Child1");
            AuditScope.Current!.Metadata["Level"].Should().Be("Child1");

            using (var level2 = AuditScope.Begin())
            {
                level2.WithMetadata("Level", "Child2");
                AuditScope.Current!.Metadata["Level"].Should().Be("Child2");
            }

            AuditScope.Current!.Metadata["Level"].Should().Be("Child1");
        }

        AuditScope.Current!.Metadata["Level"].Should().Be("Root");
    }

    [Fact]
    public async Task T1_AuditScope_ConcurrentExecution_MaintainsIndependentScopes()
    {
        var bothStarted = new CountdownEvent(2);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var task1 = Task.Run(async () =>
        {
            using var scope1 = AuditScope.Begin();
            scope1.WithMetadata("TaskKey", "Val1");
            bothStarted.Signal();
            await release.Task;
            AuditScope.Current!.Metadata["TaskKey"].Should().Be("Val1");
        });

        var task2 = Task.Run(async () =>
        {
            using var scope2 = AuditScope.Begin();
            scope2.WithMetadata("TaskKey", "Val2");
            bothStarted.Signal();
            await release.Task;
            AuditScope.Current!.Metadata["TaskKey"].Should().Be("Val2");
        });

        bothStarted.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
        release.SetResult();
        await Task.WhenAll(task1, task2);
        AuditScope.Current.Should().BeNull();
    }

    [Fact]
    public void T1_AuditScope_WithMetadata_AllowsAddingAndUpdatingMetadata()
    {
        using var scope = AuditScope.Begin();
        scope.WithMetadata("KeyA", "InitialA");
        scope.Metadata["KeyA"].Should().Be("InitialA");

        // Update existing key
        scope.WithMetadata("KeyA", "UpdatedA");
        scope.Metadata["KeyA"].Should().Be("UpdatedA");

        // Add second key
        scope.WithMetadata("KeyB", "ValueB");
        scope.Metadata.Should().HaveCount(2);
        scope.Metadata["KeyB"].Should().Be("ValueB");
    }

    [Fact]
    public void T1_AuditScope_BeginWithInitialMetadata_PopulatesDictionary()
    {
        var seed = new Dictionary<string, string>
        {
            ["App"] = "BillingService",
            ["Version"] = "2.4.1"
        };

        using var scope = AuditScope.Begin(seed);
        scope.Metadata.Should().HaveCount(2);
        scope.Metadata["App"].Should().Be("BillingService");
        scope.Metadata["Version"].Should().Be("2.4.1");
    }

    // FEATURE 4: Cryptographic HMAC Integrity Chaining (HmacAuditIntegrityService)

    [Fact]
    public void T1_HmacIntegrity_CalculatesGenesisRecord_AndChainedRecordCorrectly()
    {
        var service = CreateIntegrityService();

        // 1. Genesis record: PreviousHash is null
        var genesisRecord = AuditRecordBuilder.BuildDefault(tenantId: "tenant-genesis", resourceId: "gen-01");
        var genesisHash = service.ComputeHash(genesisRecord, previousHash: null);

        genesisHash.Should().NotBeNullOrWhiteSpace();
        genesisHash.Length.Should().Be(64); // 32 bytes in hex = 64 hex characters

        var sealedGenesis = genesisRecord with { IntegrityHash = genesisHash };
        service.Verify(sealedGenesis).Should().BeTrue();

        // 2. Chained record: PreviousHash is genesisHash
        var secondRecord = AuditRecordBuilder.BuildDefault(tenantId: "tenant-genesis", resourceId: "gen-02");
        var secondHash = service.ComputeHash(secondRecord, previousHash: genesisHash);

        var sealedSecond = secondRecord with
        {
            PreviousHash = genesisHash,
            IntegrityHash = secondHash
        };

        service.Verify(sealedSecond).Should().BeTrue();
        sealedSecond.PreviousHash.Should().Be(genesisHash);
        sealedSecond.IntegrityHash.Should().NotBe(genesisHash);
    }

    [Fact]
    public void T1_HmacIntegrity_LinearChainOfRecords_VerifiesCompletely()
    {
        var service = CreateIntegrityService();
        const int recordCount = 5;
        string? currentHash = null;
        var chain = new List<AuditRecord>();

        for (int i = 0; i < recordCount; i++)
        {
            var record = AuditRecordBuilder.Create()
                .WithTenant("tenant-chain")
                .WithAction($"ACTION_{i}")
                .WithResource("ChainItem", $"item-{i}")
                .Build();

            var hash = service.ComputeHash(record, currentHash);
            var sealedRecord = record with { PreviousHash = currentHash, IntegrityHash = hash };

            chain.Add(sealedRecord);
            currentHash = hash;
        }

        // Verify each record in the linear sequence
        for (int i = 0; i < recordCount; i++)
        {
            service.Verify(chain[i]).Should().BeTrue($"record at index {i} must be valid");
            if (i > 0)
            {
                chain[i].PreviousHash.Should().Be(chain[i - 1].IntegrityHash);
            }
        }
    }

    [Fact]
    public void T1_HmacIntegrity_TenantKeyIsolation_PreventsCrossTenantVerification()
    {
        var keyProvider = new PerTenantIntegrityProvider();
        keyProvider.SetKey("tenant-1", new byte[32] { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 });
        keyProvider.SetKey("tenant-2", new byte[32] { 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2 });

        var service = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());

        var record1 = AuditRecordBuilder.Create().WithTenant("tenant-1").WithResource("Res", "1").Build();
        var hash1 = service.ComputeHash(record1, null);
        var sealed1 = record1 with { IntegrityHash = hash1 };

        service.Verify(sealed1).Should().BeTrue();

        // Attempt verification with tenant-2 key context
        var crossTenantRecord = sealed1 with { Context = sealed1.Context with { TenantId = "tenant-2" } };
        service.Verify(crossTenantRecord).Should().BeFalse("signing key mismatch across tenants must fail verification");
    }

    [Fact]
    public void T1_HmacIntegrity_ChangesSorting_EnsuresDeterministicHash()
    {
        var service = CreateIntegrityService();
        var id = Guid.NewGuid();
        var time = DateTimeOffset.UtcNow;

        var changeA = new AuditChange("Apple", "1", "2");
        var changeB = new AuditChange("Banana", "3", "4");
        var changeC = new AuditChange("Cherry", "5", "6");

        // Record 1: changes in order A, B, C
        var record1 = AuditRecordBuilder.Create()
            .WithId(id)
            .WithOccurredAt(time)
            .WithTenant("tenant-sort")
            .WithChanges(new[] { changeA, changeB, changeC })
            .Build();

        // Record 2: identical changes in reverse order C, B, A
        var record2 = AuditRecordBuilder.Create()
            .WithId(id)
            .WithOccurredAt(time)
            .WithTenant("tenant-sort")
            .WithChanges(new[] { changeC, changeB, changeA })
            .Build();

        var hash1 = service.ComputeHash(record1, null);
        var hash2 = service.ComputeHash(record2, null);

        hash1.Should().Be(hash2, "changes collection must be sorted canonically by field name before hashing");
    }

    [Fact]
    public void T1_HmacIntegrity_TamperDetection_CatchesRecordModifications()
    {
        var service = CreateIntegrityService();
        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-tamper")
            .WithAction(AuditAction.Create)
            .WithResource("Document", "doc-123")
            .Build();

        var hash = service.ComputeHash(record, null);
        var sealedRecord = record with { IntegrityHash = hash };

        service.Verify(sealedRecord).Should().BeTrue();

        // Tamper with action
        var tamperedAction = sealedRecord with { Action = AuditAction.Delete };
        service.Verify(tamperedAction).Should().BeFalse();

        // Tamper with resource
        var tamperedResource = sealedRecord with { Resource = new AuditResource("Document", "doc-999") };
        service.Verify(tamperedResource).Should().BeFalse();
    }

    // FEATURE 5: Privacy & Sensitivity Redaction (AuditSensitivityPipeline)

    [Fact]
    public async Task T1_SensitivityPipeline_StripsDenylisted_AndTruncatesLongStrings()
    {
        var config = new AuditConfiguration
        {
            MaxStringLength = 20
        };

        var pipeline = new AuditSensitivityPipeline(config);

        var originalRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-privacy")
            .WithChanges(new[]
            {
                new AuditChange("username", "alice", "alice_new"),
                new AuditChange("password", "oldSecret123", "newSecret456"), // in default denylist -> stripped
                new AuditChange("apiKey", "k-12345", "k-67890"),              // in default denylist -> stripped
                new AuditChange("notes", "short note", "this string is definitely longer than twenty characters!"),
                AuditChange.Redacted("internalCode")
            })
            .Build();

        var sanitized = await pipeline.SanitizeAsync(originalRecord);

        sanitized.Changes.Should().NotBeNull();
        sanitized.Changes!.Select(c => c.Field).Should().NotContain("password");
        sanitized.Changes!.Select(c => c.Field).Should().NotContain("apiKey");

        var notesChange = sanitized.Changes.First(c => c.Field == "notes");
        notesChange.NewValue.Should().EndWith("[TRUNCATED]");
        notesChange.NewValue!.Length.Should().Be(20 + "[TRUNCATED]".Length);

        var redactedChange = sanitized.Changes.First(c => c.Field == "internalCode");
        redactedChange.IsRedacted.Should().BeTrue();
        redactedChange.OldValue.Should().BeNull();
        redactedChange.NewValue.Should().BeNull();
    }

    [Fact]
    public async Task T1_SensitivityPipeline_PreservesSafeFields_AndExplicitlyRedactedFields()
    {
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration());
        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-safe")
            .WithChanges(new[]
            {
                new AuditChange("Description", "Initial", "Modified"),
                AuditChange.Redacted("InternalDetails")
            })
            .Build();

        var sanitized = await pipeline.SanitizeAsync(record);

        sanitized.Changes.Should().HaveCount(2);
        sanitized.Changes![0].Field.Should().Be("Description");
        sanitized.Changes[0].NewValue.Should().Be("Modified");
        sanitized.Changes[1].Field.Should().Be("InternalDetails");
        sanitized.Changes[1].IsRedacted.Should().BeTrue();
    }

    [Fact]
    public void T1_SensitivityPipeline_HashValue_ProducesConsistentCryptographicDigest()
    {
        const string rawValue = "confidential-patient-id-98765";
        const string salt = "org-crypto-salt-2026";

        var digest1 = AuditSensitivityPipeline.HashValue(rawValue, salt);
        var digest2 = AuditSensitivityPipeline.HashValue(rawValue, salt);

        digest1.Should().NotBeNullOrWhiteSpace();
        digest1.Length.Should().Be(64); // SHA-256 hex
        digest1.Should().Be(digest2, "identical inputs and salt must yield identical hash digest");

        var digestWithDifferentSalt = AuditSensitivityPipeline.HashValue(rawValue, "different-salt");
        digestWithDifferentSalt.Should().NotBe(digest1);
    }

    [Fact]
    public async Task T1_SensitivityPipeline_CustomConfiguration_RespectsCustomDenylistAndLimits()
    {
        var config = new AuditConfiguration
        {
            MaxStringLength = 15
        };
        config.GlobalFieldDenylist.Add("CustomerTaxId");

        var pipeline = new AuditSensitivityPipeline(config);

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-custom-cfg")
            .WithChanges(new[]
            {
                new AuditChange("CustomerTaxId", "12-3456789", "98-7654321"),
                new AuditChange("Comment", "Short", "This is an excessively long comment that will be truncated.")
            })
            .Build();

        var sanitized = await pipeline.SanitizeAsync(record);

        sanitized.Changes!.Select(c => c.Field).Should().NotContain("CustomerTaxId");
        var commentChange = sanitized.Changes!.Single(c => c.Field == "Comment");
        commentChange.NewValue.Should().Be(string.Concat("This is an exce", "[TRUNCATED]"));
    }

    [Fact]
    public async Task T1_SensitivityPipeline_NullOrEmptyChanges_ReturnsUnmodified()
    {
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration());

        var recordNullChanges = AuditRecordBuilder.Create().WithChanges(null).Build();
        var sanitizedNull = await pipeline.SanitizeAsync(recordNullChanges);
        sanitizedNull.Changes.Should().BeNull();

        var recordEmptyChanges = AuditRecordBuilder.Create().WithChanges(Array.Empty<AuditChange>()).Build();
        var sanitizedEmpty = await pipeline.SanitizeAsync(recordEmptyChanges);
        sanitizedEmpty.Changes.Should().BeEmpty();
    }

    // FEATURE 6: In-Memory Store & Keyset Pagination (InMemoryAuditStore)

    [Fact]
    public async Task T1_InMemoryAuditStore_PerformsKeysetPagination_AcrossPages()
    {
        var store = new InMemoryAuditStore();
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-10);

        for (int i = 0; i < 10; i++)
        {
            var record = AuditRecordBuilder.Create()
                .WithId(AuditId.NewId())
                .WithOccurredAt(baseTime.AddSeconds(i))
                .WithTenant("tenant-paginated")
                .WithAction($"ACTION_{i}")
                .WithResource("Item", $"item-{i}")
                .Build();

            await store.AppendAsync(record);
        }

        // Page 1: PageSize = 4
        var result1 = await store.QueryAsync(new AuditQuery
        {
            TenantId = new TenantId("tenant-paginated"),
            PageSize = 4
        });

        result1.Records.Should().HaveCount(4);
        result1.HasMore.Should().BeTrue();
        result1.NextPageToken.Should().NotBeNullOrWhiteSpace();
        result1.Records.Select(r => r.Action.Code).Should().ContainInOrder("ACTION_0", "ACTION_1", "ACTION_2", "ACTION_3");

        // Page 2: with ContinuationToken
        var result2 = await store.QueryAsync(new AuditQuery
        {
            TenantId = new TenantId("tenant-paginated"),
            PageSize = 4,
            ContinuationToken = result1.NextPageToken
        });

        result2.Records.Should().HaveCount(4);
        result2.HasMore.Should().BeTrue();
        result2.Records.Select(r => r.Action.Code).Should().ContainInOrder("ACTION_4", "ACTION_5", "ACTION_6", "ACTION_7");

        // Page 3: remaining 2 records
        var result3 = await store.QueryAsync(new AuditQuery
        {
            TenantId = new TenantId("tenant-paginated"),
            PageSize = 4,
            ContinuationToken = result2.NextPageToken
        });

        result3.Records.Should().HaveCount(2);
        result3.HasMore.Should().BeFalse();
        result3.NextPageToken.Should().BeNull();
        result3.Records.Select(r => r.Action.Code).Should().ContainInOrder("ACTION_8", "ACTION_9");
    }

    [Fact]
    public async Task T1_InMemoryAuditStore_FilterByTenantActorActionAndResource()
    {
        var store = new InMemoryAuditStore();
        const string targetTenant = "tenant-filter";

        var r1 = AuditRecordBuilder.Create().WithTenant(targetTenant).WithActor(AuditActorType.User, "alice").WithAction("login").WithResource("Auth", "sess-1").Build();
        var r2 = AuditRecordBuilder.Create().WithTenant(targetTenant).WithActor(AuditActorType.User, "bob").WithAction("login").WithResource("Auth", "sess-2").Build();
        var r3 = AuditRecordBuilder.Create().WithTenant(targetTenant).WithActor(AuditActorType.User, "alice").WithAction("logout").WithResource("Auth", "sess-1").Build();
        var r4 = AuditRecordBuilder.Create().WithTenant("other-tenant").WithActor(AuditActorType.User, "alice").WithAction("login").WithResource("Auth", "sess-3").Build();

        await store.AppendBatchAsync(new[] { r1, r2, r3, r4 });

        // Query filtering by ActorId = alice AND ActionCode = login
        var query = new AuditQuery
        {
            TenantId = new TenantId(targetTenant),
            ActorId = "alice",
            ActionCode = "login"
        };

        var result = await store.QueryAsync(query);
        result.Records.Should().HaveCount(1);
        result.Records[0].Resource.Id.Should().Be("sess-1");
    }

    [Fact]
    public async Task T1_InMemoryAuditStore_FilterByDateRangeAndOutcome()
    {
        var store = new InMemoryAuditStore();
        var baseTime = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

        var r1 = AuditRecordBuilder.Create().WithTenant("tenant-time").WithOccurredAt(baseTime.AddHours(-2)).WithOutcome(AuditOutcome.Success).Build();
        var r2 = AuditRecordBuilder.Create().WithTenant("tenant-time").WithOccurredAt(baseTime).WithOutcome(AuditOutcome.Failure).Build();
        var r3 = AuditRecordBuilder.Create().WithTenant("tenant-time").WithOccurredAt(baseTime.AddHours(2)).WithOutcome(AuditOutcome.Success).Build();

        await store.AppendBatchAsync(new[] { r1, r2, r3 });

        var query = new AuditQuery
        {
            TenantId = new TenantId("tenant-time"),
            From = baseTime.AddHours(-1),
            To = baseTime.AddHours(3),
            Outcome = AuditOutcome.Success
        };

        var result = await store.QueryAsync(query);
        result.Records.Should().HaveCount(1);
        result.Records[0].OccurredAt.Should().Be(baseTime.AddHours(2));
    }

    [Fact]
    public async Task T1_InMemoryAuditStore_SortDirection_AscendingAndDescending()
    {
        var store = new InMemoryAuditStore();
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-5);

        var r1 = AuditRecordBuilder.Create().WithTenant("tenant-sort-dir").WithOccurredAt(baseTime.AddSeconds(10)).WithAction("FIRST").Build();
        var r2 = AuditRecordBuilder.Create().WithTenant("tenant-sort-dir").WithOccurredAt(baseTime.AddSeconds(20)).WithAction("SECOND").Build();

        await store.AppendBatchAsync(new[] { r1, r2 });

        var ascResult = await store.QueryAsync(new AuditQuery { TenantId = new TenantId("tenant-sort-dir"), SortDirection = AuditSortDirection.Ascending });
        ascResult.Records.Select(r => r.Action.Code).Should().ContainInOrder("FIRST", "SECOND");

        var descResult = await store.QueryAsync(new AuditQuery { TenantId = new TenantId("tenant-sort-dir"), SortDirection = AuditSortDirection.Descending });
        descResult.Records.Select(r => r.Action.Code).Should().ContainInOrder("SECOND", "FIRST");
    }

    [Fact]
    public async Task T1_InMemoryAuditStore_AppendBatchAsync_PersistsAllRecords()
    {
        var store = new InMemoryAuditStore();
        const int count = 25;
        var batch = new List<AuditRecord>(count);

        for (int i = 0; i < count; i++)
        {
            batch.Add(AuditRecordBuilder.Create().WithTenant("tenant-batch").WithAction($"ACT_{i}").Build());
        }

        await store.AppendBatchAsync(batch);

        store.Count.Should().Be(count);
        var stored = store.ForTenant("tenant-batch");
        stored.Count.Should().Be(count);
    }

    // FEATURE 7: Outbox & Channel Buffering (BufferedAuditStoreDecorator)

    [Fact]
    public async Task T1_BufferedAuditStoreDecorator_EnqueuesAndDrainsCleanly()
    {
        var targetStore = new InMemoryAuditStore();
        var options = new BufferedAuditStoreOptions
        {
            Capacity = 500,
            BatchSize = 10,
            FlushInterval = TimeSpan.FromMilliseconds(50),
            WorkerCount = 1
        };

        await using (var buffered = new BufferedAuditStoreDecorator(targetStore, options))
        {
            for (int i = 0; i < 15; i++)
            {
                var record = AuditRecordBuilder.Create()
                    .WithTenant("tenant-buffer")
                    .WithAction($"EVENT_{i}")
                    .Build();

                await buffered.AppendAsync(record);
            }
        }

        targetStore.ForTenant("tenant-buffer").Count.Should().Be(15);
    }

    [Fact]
    public async Task T1_BufferedAuditStoreDecorator_DisposeAsync_FlushesAllPendingRecords()
    {
        var targetStore = new InMemoryAuditStore();
        var options = new BufferedAuditStoreOptions
        {
            Capacity = 1000,
            BatchSize = 100, // Large batch size so flush won't trigger immediately by count
            FlushInterval = TimeSpan.FromSeconds(60), // Long interval so flush won't trigger by timer
            WorkerCount = 1
        };

        var buffered = new BufferedAuditStoreDecorator(targetStore, options);

        for (int i = 0; i < 42; i++)
        {
            await buffered.AppendAsync(AuditRecordBuilder.Create().WithTenant("tenant-flush").WithAction($"ACT_{i}").Build());
        }

        // DisposeAsync must complete channels and drain everything
        await buffered.DisposeAsync();

        targetStore.ForTenant("tenant-flush").Count.Should().Be(42);
    }

    [Fact]
    public async Task T1_BufferedAuditStoreDecorator_LargeBatch_ProcessesAllRecords()
    {
        var targetStore = new InMemoryAuditStore();
        var options = new BufferedAuditStoreOptions
        {
            Capacity = 2000,
            BatchSize = 50,
            FlushInterval = TimeSpan.FromMilliseconds(20),
            WorkerCount = 2
        };

        await using (var buffered = new BufferedAuditStoreDecorator(targetStore, options))
        {
            var tasks = new List<Task>();
            for (int i = 0; i < 100; i++)
            {
                int index = i;
                tasks.Add(buffered.AppendAsync(AuditRecordBuilder.Create().WithTenant("tenant-large").WithAction($"EVT_{index}").Build()).AsTask());
            }

            await Task.WhenAll(tasks);
        }

        targetStore.ForTenant("tenant-large").Count.Should().Be(100);
    }

    [Fact]
    public async Task T1_BufferedAuditStoreDecorator_MultiWorker_ProcessesRecordsSuccessfully()
    {
        var targetStore = new InMemoryAuditStore();
        var options = new BufferedAuditStoreOptions
        {
            Capacity = 500,
            BatchSize = 10,
            FlushInterval = TimeSpan.FromMilliseconds(25),
            WorkerCount = 4
        };

        await using (var buffered = new BufferedAuditStoreDecorator(targetStore, options))
        {
            for (int i = 0; i < 50; i++)
            {
                await buffered.AppendAsync(AuditRecordBuilder.Create().WithTenant("tenant-multi").WithAction($"M_{i}").Build());
            }
        }

        targetStore.ForTenant("tenant-multi").Count.Should().Be(50);
    }

    [Fact]
    public async Task T1_BufferedAuditStoreDecorator_AppendBatchAsync_EnqueuesSuccessfully()
    {
        var targetStore = new InMemoryAuditStore();
        var options = new BufferedAuditStoreOptions
        {
            Capacity = 500,
            BatchSize = 10,
            FlushInterval = TimeSpan.FromMilliseconds(20),
            WorkerCount = 1
        };

        await using (var buffered = new BufferedAuditStoreDecorator(targetStore, options))
        {
            var batch = Enumerable.Range(0, 20)
                .Select(i => AuditRecordBuilder.Create().WithTenant("tenant-batch-append").WithAction($"B_{i}").Build())
                .ToList();

            await buffered.AppendBatchAsync(batch);
        }

        targetStore.ForTenant("tenant-batch-append").Count.Should().Be(20);
    }

    // FEATURE 8: High-Level Audit Logging & DI Registration (AuditLogger & AddAuditing)

    private sealed class TestActorProvider : IAuditActorProvider
    {
        public AuditActor GetCurrentActor() =>
            new(AuditActorType.User, "sec-officer-1", "Security Officer");
    }

    private sealed class TestContextProvider : IAuditContextProvider
    {
        public AuditContext GetCurrentContext() =>
            new("tenant-enterprise", "PortalService", "corr-99", "caus-88", "req-77", "10.0.0.1", "Chrome/120");
    }

    private sealed class PerTenantIntegrityProvider : IAuditIntegrityProvider
    {
        private readonly Dictionary<string, byte[]> _keys = new(StringComparer.OrdinalIgnoreCase);

        public void SetKey(string tenantId, byte[] key) => _keys[tenantId] = key;

        public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId)
        {
            if (_keys.TryGetValue(tenantId.Value, out var key))
            {
                return key;
            }
            throw new InvalidOperationException($"No key for {tenantId.Value}");
        }
    }

    [Fact]
    public async Task T1_AuditLogger_ConstructsAndAppendsRecordWithProviders()
    {
        var store = new InMemoryAuditStore();
        var actorProvider = new TestActorProvider();
        var contextProvider = new TestContextProvider();

        var logger = new AuditLogger<Tier1FeatureCoverageTests>(store, actorProvider, contextProvider);

        await logger.LogAsync(
            new AuditAction("user.lockout"),
            new AuditResource("UserAccount", "usr-404"),
            AuditOutcome.Denied);

        store.Count.Should().Be(1);
        var record = store.Records[0];

        record.Actor.Id.Should().Be("sec-officer-1");
        record.Actor.DisplayName.Should().Be("Security Officer");
        record.Context.TenantId.Value.Should().Be("tenant-enterprise");
        record.Context.Source.Should().Be("PortalService");
        record.Action.Code.Should().Be("user.lockout");
        record.Resource.Id.Should().Be("usr-404");
        record.Outcome.Should().Be(AuditOutcome.Denied);
    }

    [Fact]
    public async Task T1_AuditLogger_WithoutContextProvider_UsesSystemTenantFallback()
    {
        var store = new InMemoryAuditStore();
        var actorProvider = new TestActorProvider();

        var logger = new AuditLogger<Tier1FeatureCoverageTests>(store, actorProvider, contextProvider: null);

        await logger.LogAsync(
            AuditAction.Create,
            new AuditResource("Setting", "s-1"),
            AuditOutcome.Success);

        store.Count.Should().Be(1);
        var record = store.Records[0];
        record.Context.TenantId.Value.Should().Be("system");
    }

    [Fact]
    public async Task T1_AuditLogger_LogsAllOutcomesCorrectly()
    {
        var store = new InMemoryAuditStore();
        var actorProvider = new TestActorProvider();
        var logger = new AuditLogger<Tier1FeatureCoverageTests>(store, actorProvider);

        var outcomes = new[]
        {
            AuditOutcome.Success,
            AuditOutcome.Failure,
            AuditOutcome.Denied,
            AuditOutcome.Cancelled,
            AuditOutcome.Partial
        };

        foreach (var outcome in outcomes)
        {
            await logger.LogAsync(AuditAction.Read, new AuditResource("Resource", "id"), outcome);
        }

        store.Records.Select(r => r.Outcome).Should().ContainInOrder(outcomes);
    }

    [Fact]
    public async Task T1_AuditLogger_DifferentCategoryTypes_LogToUnderlyingStore()
    {
        var store = new InMemoryAuditStore();
        var actorProvider = new TestActorProvider();

        var loggerA = new AuditLogger<Tier1FeatureCoverageTests>(store, actorProvider);
        var loggerB = new AuditLogger<string>(store, actorProvider);

        await loggerA.LogAsync(AuditAction.Create, new AuditResource("TypeA", "1"), AuditOutcome.Success);
        await loggerB.LogAsync(AuditAction.Create, new AuditResource("TypeB", "2"), AuditOutcome.Success);

        store.Count.Should().Be(2);
        store.Records[0].Resource.Type.Should().Be("TypeA");
        store.Records[1].Resource.Type.Should().Be("TypeB");
    }

    [Fact]
    public void T1_DependencyInjection_AddAuditing_RegistersAuditLoggerAndStore()
    {
        var services = new ServiceCollection();
        services.AddAuditing(config =>
        {
            config.MaxStringLength = 1000;
        }).UseStore<InMemoryAuditStore>();

        using var provider = services.BuildServiceProvider();

        var store = provider.GetRequiredService<IAuditStore>();
        var logger = provider.GetRequiredService<IAuditLogger<Tier1FeatureCoverageTests>>();
        var pipeline = provider.GetRequiredService<IAuditSensitivityPipeline>();

        store.Should().NotBeNull();
        logger.Should().NotBeNull();
        pipeline.Should().NotBeNull();
    }
}
