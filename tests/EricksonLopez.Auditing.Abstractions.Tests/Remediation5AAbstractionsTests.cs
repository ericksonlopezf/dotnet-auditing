// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.Abstractions.Tests;

public sealed class Remediation5AAbstractionsTests
{
    private sealed class RotatingIntegrityProvider : IAuditIntegrityProvider
    {
        private readonly Dictionary<string, byte[]> _keys = new(StringComparer.Ordinal);
        public string ActiveKeyId { get; set; } = "v1";

        public RotatingIntegrityProvider(byte[] v1Key, byte[] v2Key)
        {
            _keys["v1"] = v1Key;
            _keys["v2"] = v2Key;
        }

        public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId) => _keys[ActiveKeyId];
        public string? GetCurrentKeyId(TenantId tenantId) => ActiveKeyId;
        public ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId) =>
            keyId is not null && _keys.TryGetValue(keyId, out var k) ? k : GetCurrentKey(tenantId);
    }

    [Fact]
    public void AUD0008_HmacAuditIntegrityService_DuplicateChangeFields_ProducesDeterministicHashAcrossPermutations()
    {
        var keyProvider = new TestAuditIntegrityProvider(RandomNumberGenerator.GetBytes(32));
        var service = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());

        var changesOrderA = new List<AuditChange>();
        var changesOrderB = new List<AuditChange>();
        for (int i = 0; i < 20; i++)
        {
            changesOrderA.Add(new AuditChange("Items", $"old-{i}", $"new-{i}", i % 2 == 0));
            changesOrderB.Add(new AuditChange("Items", $"old-{19 - i}", $"new-{19 - i}", (19 - i) % 2 == 0));
        }

        var id = Guid.NewGuid();
        var ts = DateTimeOffset.UtcNow;
        var r1 = new AuditRecord
        {
            Id = id,
            OccurredAt = ts,
            Actor = AuditActor.System,
            Action = AuditAction.Update,
            Resource = new AuditResource("Order", "ord-1"),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext("tenant-1", "Orders"),
            Changes = changesOrderA
        };
        var r2 = r1 with { Changes = changesOrderB };

        service.ComputeHash(r1, null).Should().Be(service.ComputeHash(r2, null));
    }

    [Fact]
    public void AUD0021_HmacAuditIntegrityService_Verify_AcceptsUppercaseHexAndRejectsOversizedWithoutStackOverflow()
    {
        var keyProvider = new TestAuditIntegrityProvider(RandomNumberGenerator.GetBytes(32));
        var service = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());

        var record = AuditRecordBuilder.BuildDefault(tenantId: "tenant-hex");
        var lowerHex = service.ComputeHash(record, null);

        service.Verify(record with { IntegrityHash = lowerHex.ToUpperInvariant() }).Should().BeTrue();
        service.Verify(record with { IntegrityHash = new string('A', 200_000) }).Should().BeFalse();
        service.Verify(record with { IntegrityHash = new string('Z', lowerHex.Length) }).Should().BeFalse();
    }

    [Fact]
    public void AUD0023_AuditContextMetadata_DefensivelyCopiedOnConstructionAndWith()
    {
        var mutableDict = new Dictionary<string, string> { ["Env"] = "Prod" };
        var ctx = new AuditContext("tenant-1", "Service", Metadata: mutableDict);
        mutableDict["Env"] = "Tampered";
        mutableDict["Injected"] = "Evil";

        ctx.Metadata.Should().ContainSingle();
        ctx.Metadata!["Env"].Should().Be("Prod");

        var mutableDict2 = new Dictionary<string, string> { ["Region"] = "us-east" };
        var ctx2 = ctx with { Metadata = mutableDict2 };
        mutableDict2["Region"] = "Mutated";

        ctx2.Metadata!["Region"].Should().Be("us-east");
    }

    [Fact]
    public void AUD0024_AuditCursorToken_PreservesSubMillisecondTicksAndRejectsOutOfRangeUnixMs()
    {
        var ts1 = new DateTimeOffset(2026, 12, 13, 10, 0, 0, 123, TimeSpan.Zero).AddTicks(4567);
        var id = Guid.NewGuid();

        var token = AuditCursorToken.Create(ts1, id);
        AuditCursorToken.TryParse(token, out var parsed, out var parsedId).Should().BeTrue();
        parsed.UtcTicks.Should().Be(ts1.UtcTicks);
        parsedId.Should().Be(id);

        // Legacy v1 valid token still parses
        var legacyV1 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"1700000000000:{id:N}"));
        AuditCursorToken.TryParse(legacyV1, out var v1Dt, out var v1Id).Should().BeTrue();
        v1Dt.ToUnixTimeMilliseconds().Should().Be(1700000000000);
        v1Id.Should().Be(id);

        // Out-of-range unixMs must return false without throwing ArgumentOutOfRangeException
        var overflowV1 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"999999999999999:{id:N}"));
        AuditCursorToken.TryParse(overflowV1, out _, out _).Should().BeFalse();

        var underflowV1 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"-999999999999999:{id:N}"));
        AuditCursorToken.TryParse(underflowV1, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void AUD0042_AuditContext_Pre310EightParameterConstructor_RemainsCallableWithoutAmbiguity()
    {
        var ctx = new AuditContext(
            new TenantId("tenant-compat"),
            "CompatService",
            "corr-1",
            "caus-1",
            "req-1",
            "10.0.0.1",
            "Agent/1.0",
            "idem-1");

        ctx.TenantId.Value.Should().Be("tenant-compat");
        ctx.Source.Should().Be("CompatService");
        ctx.IdempotencyKey.Should().Be("idem-1");
        ctx.Metadata.Should().BeNull();
    }

    [Fact]
    public void AUD0046_AuditMerkleTree_LowercaseAndUppercaseLeavesProduceIdenticalRoot()
    {
        var lower = new[] { "abcdef01", "12345678", "deadbeef" };
        var upper = new[] { "ABCDEF01", "12345678", "DEADBEEF" };

        AuditMerkleTree.ComputeRoot(upper).Should().Be(AuditMerkleTree.ComputeRoot(lower));
    }

    [Fact]
    public void AUD0047_HmacAuditIntegrityService_VerifiesHistoricalKeyVersionsAfterRotation()
    {
        var provider = new RotatingIntegrityProvider(
            RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(32));
        var service = new HmacAuditIntegrityService(provider, new HmacSha256AuditHashAlgorithm());

        var r1 = AuditRecordBuilder.BuildDefault(tenantId: "tenant-rot") with { KeyId = "v1" };
        var h1 = service.ComputeHash(r1, null);
        var sealedR1 = r1 with { IntegrityHash = h1 };

        // Rotate active key to v2
        provider.ActiveKeyId = "v2";

        // Historical record signed with KeyId = "v1" must still verify validly!
        service.Verify(sealedR1).Should().BeTrue();
    }

    [Fact]
    public void AUD0051_DomainPrimitives_EnforceValidationAndUtcNormalization()
    {
        Action badAction = () => _ = new AuditAction("  ");
        badAction.Should().Throw<ArgumentException>();

        Action badChange = () => _ = new AuditChange("", "a", "b");
        badChange.Should().Throw<ArgumentException>();

        Action badActorType = () => _ = new AuditActor((AuditActorType)99, "u1");
        badActorType.Should().Throw<ArgumentOutOfRangeException>();

        Action badPlane = () => _ = new AuditContext("t1", "src") { ExecutionPlane = (AuditExecutionPlane)99 };
        badPlane.Should().Throw<ArgumentOutOfRangeException>();

        Action badAgg = () => _ = new AuditResource("Order", "1", "   ", null);
        badAgg.Should().Throw<ArgumentException>();

        var localDt = new DateTimeOffset(2026, 12, 13, 15, 0, 0, TimeSpan.FromHours(5));
        var rec = new AuditRecord
        {
            Id = Guid.NewGuid(),
            OccurredAt = localDt,
            Actor = AuditActor.System,
            Action = AuditAction.Create,
            Resource = new AuditResource("Order", "1"),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext("t1", "src")
        };
        rec.OccurredAt.Offset.Should().Be(TimeSpan.Zero);
        rec.OccurredAt.Hour.Should().Be(10);
    }

    [Fact]
    public void AUD0055_AmbientAuditTimeProvider_NormalizesUtcAndHandlesOutOfOrderDispose()
    {
        var nonUtc = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.FromHours(4));
        var outer = AmbientAuditTimeProvider.BeginScope(nonUtc);
        AmbientAuditTimeProvider.Instance.GetUtcNow().Offset.Should().Be(TimeSpan.Zero);
        AmbientAuditTimeProvider.Instance.GetUtcNow().Hour.Should().Be(14);

        var inner = AmbientAuditTimeProvider.BeginScope(nonUtc.AddHours(1));
        outer.Dispose();
        // Inner remains active until disposed
        AmbientAuditTimeProvider.TryGetAmbientTime(out var active).Should().BeTrue();
        active.Hour.Should().Be(15);

        inner.Dispose();
        // After inner disposes, must NOT wedge on disposed outer!
        AmbientAuditTimeProvider.TryGetAmbientTime(out _).Should().BeFalse();
    }

    private sealed class OversizedHashAlgorithm : IAuditHashAlgorithm
    {
        public string AlgorithmId => "SHA512x2";
        public int HashLengthInBytes => 256;

        public int ComputeHash(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key, Span<byte> destination)
        {
            destination.Clear();
            var digest = SHA512.HashData(data);
            for (int i = 0; i < destination.Length; i++)
            {
                destination[i] = (byte)(digest[i % digest.Length] ^ key[i % key.Length]);
            }
            return destination.Length;
        }
    }

    private sealed class DummyEnricher : IAuditEnricher
    {
        public ValueTask<AuditRecord> EnrichAsync(AuditRecord record, System.Threading.CancellationToken cancellationToken = default)
            => ValueTask.FromResult(record);
    }

    private static readonly char[] BadHexChars = { '/', ':', '@', 'G', '`', 'g' };
    private static readonly string[] BadMerkleLeaves = { "abc", "   " };

    private sealed class TestAuditBuilder : IAuditBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();
        public IAuditBuilder UseActorProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
            where TProvider : class, IAuditActorProvider => this;
        public IAuditBuilder EnableIntegrityChain() => this;
        public IAuditBuilder UseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
            where TStore : class, IAuditStore => this;
    }

    [Fact]
    public void Abstractions_MutationKillers_IntegrityAlgorithmTieBreakersMerkleCursorAndPrimitives()
    {
        // 1. HmacAuditIntegrityService > 128-byte digest (ArrayPool branch) + invalid nibbles & boundaries + KeyId whitespace + ExecutionPlane without OrgId
        var keyProvider = new TestAuditIntegrityProvider(RandomNumberGenerator.GetBytes(32));
        var oversizedSvc = new HmacAuditIntegrityService(keyProvider, new OversizedHashAlgorithm());
        var baseRec = AuditRecordBuilder.BuildDefault(tenantId: "t-big") with
        {
            KeyId = "   ",
            Context = new AuditContext("t-big", "Svc") { ExecutionPlane = AuditExecutionPlane.Control },
        };
        var bigHash = oversizedSvc.ComputeHash(baseRec, "prev-1");
        bigHash.Should().HaveLength(512);
        var sealedBig = baseRec with { PreviousHash = "prev-1", IntegrityHash = bigHash };
        oversizedSvc.Verify(sealedBig).Should().BeTrue();
        oversizedSvc.Verify(sealedBig with { IntegrityHash = bigHash.ToUpperInvariant() }).Should().BeTrue();
        oversizedSvc.Verify(sealedBig with { IntegrityHash = null }).Should().BeFalse();
        oversizedSvc.Verify(sealedBig with { IntegrityHash = bigHash[..^2] }).Should().BeFalse();
        // Test boundary non-hex chars: '/', ':', '@', 'G', '`', 'g' in both hi and lo nibble positions
        foreach (var badChar in BadHexChars)
        {
            oversizedSvc.Verify(sealedBig with { IntegrityHash = badChar + bigHash[1..] }).Should().BeFalse();
            oversizedSvc.Verify(sealedBig with { IntegrityHash = "0" + badChar + bigHash[2..] }).Should().BeFalse();
        }

        // Tie-breaker sort tests across Field, IsRedacted, OldValue, NewValue
        var standardSvc = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());
        var c1 = new AuditChange("A", "1", "2", false);
        var c2 = new AuditChange("A", "1", "2", true);
        var c3 = new AuditChange("A", "2", "1", true);
        var c4 = new AuditChange("A", "2", "3", true);
        var c5 = new AuditChange("B", "1", "1", false);
        var rForward = baseRec with { Changes = new[] { c1, c2, c3, c4, c5 } };
        var rReverse = baseRec with { Changes = new[] { c5, c4, c3, c2, c1 } };
        standardSvc.ComputeHash(rForward, null).Should().Be(standardSvc.ComputeHash(rReverse, null));
        standardSvc.ComputeHash(baseRec with { Changes = Array.Empty<AuditChange>() }, null)
            .Should().Be(standardSvc.ComputeHash(baseRec with { Changes = null }, null));

        // 2. AuditMerkleTree > 256 byte leaf UTF-8 + odd-node index discrimination + error message
        var bigEntryA = new string('a', 300);
        var bigEntryB = new string('b', 300);
        var bigEntryC = new string('c', 300);
        var oddRoot1 = AuditMerkleTree.ComputeRoot(new[] { bigEntryA, bigEntryB, bigEntryC });
        var oddRootDup = AuditMerkleTree.ComputeRoot(new[] { bigEntryA, bigEntryB, bigEntryC, bigEntryC });
        var oddRootSwap = AuditMerkleTree.ComputeRoot(new[] { bigEntryA, bigEntryC, bigEntryB });
        oddRoot1.Should().NotBe(oddRootDup);
        oddRoot1.Should().NotBe(oddRootSwap);
        AuditMerkleTree.VerifyRoot(new[] { bigEntryA, bigEntryB, bigEntryC }, oddRoot1).Should().BeTrue();
        AuditMerkleTree.VerifyRoot(new[] { bigEntryA, bigEntryB, bigEntryC }, "short").Should().BeFalse();
        Action badLeaf = () => AuditMerkleTree.ComputeRoot(BadMerkleLeaves);
        badLeaf.Should().Throw<ArgumentException>().WithMessage("*Record hash entries cannot be null or whitespace.*");

        // 3. AuditCursorToken boundaries (MinValue, MaxValue, malformed parts)
        var guid = Guid.NewGuid();
        var minTok = AuditCursorToken.Create(DateTimeOffset.MinValue, guid);
        AuditCursorToken.TryParse(minTok, out var parsedMin, out var parsedMinId).Should().BeTrue();
        parsedMin.UtcTicks.Should().Be(DateTimeOffset.MinValue.UtcTicks);
        parsedMinId.Should().Be(guid);

        var maxTok = AuditCursorToken.Create(DateTimeOffset.MaxValue, guid);
        AuditCursorToken.TryParse(maxTok, out var parsedMax, out _).Should().BeTrue();
        parsedMax.UtcTicks.Should().Be(DateTimeOffset.MaxValue.UtcTicks);

        var badV2TicksLow = Convert.ToBase64String(Encoding.UTF8.GetBytes($"v2:{DateTimeOffset.MinValue.UtcTicks - 1}:{guid:N}"));
        AuditCursorToken.TryParse(badV2TicksLow, out _, out _).Should().BeFalse();
        var badV2TicksHigh = Convert.ToBase64String(Encoding.UTF8.GetBytes($"v2:{DateTimeOffset.MaxValue.UtcTicks + 1}:{guid:N}"));
        AuditCursorToken.TryParse(badV2TicksHigh, out _, out _).Should().BeFalse();
        var badV2BadGuid = Convert.ToBase64String(Encoding.UTF8.GetBytes($"v2:{DateTimeOffset.UtcNow.UtcTicks}:not-a-guid"));
        AuditCursorToken.TryParse(badV2BadGuid, out _, out _).Should().BeFalse();
        var badV2ExtraPart = Convert.ToBase64String(Encoding.UTF8.GetBytes($"v2:{DateTimeOffset.UtcNow.UtcTicks}:{guid:N}:extra"));
        AuditCursorToken.TryParse(badV2ExtraPart, out _, out _).Should().BeFalse();

        // v1 exact bounds (-62135596800000 .. 253402300799999)
        var v1MinBound = Convert.ToBase64String(Encoding.UTF8.GetBytes($"-62135596800000:{guid:N}"));
        AuditCursorToken.TryParse(v1MinBound, out _, out _).Should().BeTrue();
        var v1MaxBound = Convert.ToBase64String(Encoding.UTF8.GetBytes($"253402300799999:{guid:N}"));
        AuditCursorToken.TryParse(v1MaxBound, out _, out _).Should().BeTrue();

        // 4. AuditKeyShreddedException constructors
        var ex1 = new AuditKeyShreddedException("subj-42");
        ex1.SubjectId.Should().Be("subj-42");
        ex1.Message.Should().Contain("subj-42");
        var ex2 = new AuditKeyShreddedException("subj-99", "custom shredded msg");
        ex2.SubjectId.Should().Be("subj-99");
        ex2.Message.Should().Be("custom shredded msg");

        // 5. Domain primitive guards & immutable reuse
        Action badOutcome = () => _ = baseRec with { Outcome = (AuditOutcome)99 };
        badOutcome.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*Outcome must be a defined AuditOutcome value.*");
        Action badClass = () => _ = baseRec with { SecurityClassification = (AuditSecurityClassification)99 };
        badClass.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*SecurityClassification must be a defined AuditSecurityClassification value.*");
        Action badImpType = () => _ = new AuditImpersonation("imp-1", "Support", ImpersonatorType: (AuditActorType)99);
        badImpType.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*ImpersonatorType must be a defined AuditActorType value.*");
        var supportImp = AuditImpersonation.ForSupportSession("sup-1", "TKT-1", "Help");
        supportImp.Justification.Should().Be("Help");
        Action badPlaneWire = () => _ = ((AuditExecutionPlane)99).ToWireCode();
        badPlaneWire.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*Unsupported audit execution plane.*");

        Action badActionMsg = () => _ = new AuditAction(" ");
        badActionMsg.Should().Throw<ArgumentException>().WithMessage("*Action code cannot be null or whitespace.*");
        Action badActorIdMsg = () => _ = new AuditActor(AuditActorType.User, " ");
        badActorIdMsg.Should().Throw<ArgumentException>().WithMessage("*Actor ID cannot be null or whitespace.*");
        Action badChangeFieldMsg = () => _ = new AuditChange(" ", null, null);
        badChangeFieldMsg.Should().Throw<ArgumentException>().WithMessage("*Change Field cannot be null or whitespace.*");
        Action badCtxTenantMsg = () => _ = new AuditContext(default, "src");
        badCtxTenantMsg.Should().Throw<ArgumentException>().WithMessage("*TenantId cannot be default or whitespace.*");
        Action badCtxPlaneMsg = () => _ = new AuditContext("t1", "src") { ExecutionPlane = (AuditExecutionPlane)99 };
        badCtxPlaneMsg.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*ExecutionPlane must be a defined AuditExecutionPlane value.*");

        Action badAlertCode = () => _ = new AuditSecurityAlert(Guid.NewGuid(), AuditSecuritySeverity.Critical, " ", "msg", baseRec, DateTimeOffset.UtcNow);
        badAlertCode.Should().Throw<ArgumentException>().WithMessage("*AlertCode cannot be null or whitespace.*");
        Action badAlertMsg = () => _ = new AuditSecurityAlert(Guid.NewGuid(), AuditSecuritySeverity.Critical, "CODE", " ", baseRec, DateTimeOffset.UtcNow);
        badAlertMsg.Should().Throw<ArgumentException>().WithMessage("*Summary cannot be null or whitespace.*");

        default(TenantId).IsValid.Should().BeFalse();
        Action blankTenantId = () => _ = new TenantId("   ");
        blankTenantId.Should().Throw<ArgumentException>();
        new TenantId("t-valid").IsValid.Should().BeTrue();

        var frozenChanges = ImmutableArray.Create(c1);
        var recWithFrozen = baseRec with { Changes = frozenChanges };
        recWithFrozen.Changes.Should().ContainSingle();
        Action badClassification = () => _ = baseRec with { SecurityClassification = (AuditSecurityClassification)250 };
        badClassification.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*SecurityClassification must be a defined AuditSecurityClassification value.*");
        Action emptyMerkleEntry = () => _ = AuditMerkleTree.ComputeRoot(["ok", " "]);
        emptyMerkleEntry.Should().Throw<ArgumentException>();

        var frozenDict = ImmutableDictionary<string, string>.Empty.Add("k", "v");
        var ctxFrozen = new AuditContext("t1", "src", Metadata: frozenDict);
        ctxFrozen.Metadata.Should().BeSameAs(frozenDict);
        var ctxEmpty = new AuditContext("t1", "src", Metadata: new Dictionary<string, string>());
        ctxEmpty.Metadata.Should().BeSameAs(ImmutableDictionary<string, string>.Empty);

        // IAuditBuilder.AddEnricher default method
        var testBuilder = new TestAuditBuilder();
        ((IAuditBuilder)testBuilder).AddEnricher<DummyEnricher>().Should().BeSameAs(testBuilder);
        testBuilder.Services.Should().ContainSingle(d => d.ServiceType == typeof(IAuditEnricher) && d.ImplementationType == typeof(DummyEnricher));

        // AmbientAuditTimeProvider out-of-order with null/double dispose
        var a1 = AmbientAuditTimeProvider.BeginScope(DateTimeOffset.UtcNow);
        var a2 = AmbientAuditTimeProvider.BeginScope(DateTimeOffset.UtcNow.AddMinutes(1));
        a2.Dispose();
        a2.Dispose(); // double dispose
        a1.Dispose();
        AmbientAuditTimeProvider.TryGetAmbientTime(out _).Should().BeFalse();
    }
}
