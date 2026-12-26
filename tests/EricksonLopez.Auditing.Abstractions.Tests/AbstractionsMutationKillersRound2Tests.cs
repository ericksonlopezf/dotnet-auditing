// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Xunit;

namespace EricksonLopez.Auditing.Abstractions.Tests;

public sealed class AbstractionsMutationKillersRound2Tests
{
    private static readonly string[] OddMerkleInputsA = { "h1", "h2", "h3" };
    private static readonly string[] OddMerkleInputsB = { "h1", "h2", "h4" };
    private sealed class CapturingHashAlgorithm : IAuditHashAlgorithm
    {
        private readonly byte[]? _fixedDigest;
        private readonly bool _throwOnCompute;

        public CapturingHashAlgorithm(int hashLengthInBytes, byte[]? fixedDigest = null, bool throwOnCompute = false)
        {
            HashLengthInBytes = hashLengthInBytes;
            _fixedDigest = fixedDigest;
            _throwOnCompute = throwOnCompute;
        }

        public string AlgorithmId => $"TEST-{HashLengthInBytes}";
        public int HashLengthInBytes { get; }
        public int LastDataLength { get; private set; }

        public int ComputeHash(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key, Span<byte> destination)
        {
            LastDataLength = data.Length;
            if (_throwOnCompute)
            {
                throw new InvalidOperationException("Simulated hash failure.");
            }

            destination.Clear();
            if (_fixedDigest is not null)
            {
                _fixedDigest.AsSpan(0, Math.Min(_fixedDigest.Length, destination.Length)).CopyTo(destination);
                return destination.Length;
            }

            var sha = SHA512.HashData(data);
            for (int i = 0; i < destination.Length; i++)
            {
                destination[i] = (byte)(sha[i % sha.Length] ^ key[i % key.Length]);
            }

            return destination.Length;
        }
    }

    private sealed class StrictKeyIdIntegrityProvider : IAuditIntegrityProvider
    {
        private readonly byte[] _currentKey;
        private readonly byte[] _v1Key;

        public StrictKeyIdIntegrityProvider(byte[] currentKey, byte[] v1Key)
        {
            _currentKey = currentKey;
            _v1Key = v1Key;
        }

        public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId) => _currentKey;

        public string? GetCurrentKeyId(TenantId tenantId) => "v2";

        public ReadOnlyMemory<byte> GetKey(TenantId tenantId, string? keyId)
        {
            if (string.IsNullOrWhiteSpace(keyId))
            {
                throw new InvalidOperationException("GetKey must not be called when KeyId is null or whitespace.");
            }

            return keyId == "v1" ? _v1Key : _currentKey;
        }
    }

    private static AuditRecord CreateMinimalCanonicalRecord(string? userAgent = null)
    {
        return new AuditRecord
        {
            Id = Guid.Empty,
            OccurredAt = DateTimeOffset.FromUnixTimeMilliseconds(0),
            Actor = new AuditActor(AuditActorType.User, "a"),
            Action = new AuditAction("C"),
            Resource = new AuditResource("R", "1"),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext("t", "s") { UserAgent = userAgent },
        };
    }

    private static void RunOnDedicatedThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    // AmbientAuditTimeProvider

    [Fact]
    public async Task AmbientAuditTimeProvider_CapturedExecutionContextWithDisposedScopes_SkipsDisposedAndMaintainsIdempotency()
    {
        var t0 = new DateTimeOffset(2020, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var t1 = new DateTimeOffset(2020, 1, 2, 11, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2020, 1, 3, 12, 0, 0, TimeSpan.Zero);

        // 1. Captured ExecutionContext holds a disposed child whose Parent is active -> covers TryGetAmbientTime & BeginScope loops
        using (AmbientAuditTimeProvider.BeginScope(t0))
        {
            var s1 = AmbientAuditTimeProvider.BeginScope(t1);
            var capturedWithS1 = ExecutionContext.Capture()!;
            s1.Dispose();

            ExecutionContext.Run(capturedWithS1, _ =>
            {
                AmbientAuditTimeProvider.TryGetAmbientTime(out var active).Should().BeTrue();
                active.Should().Be(t0);

                using var inner = AmbientAuditTimeProvider.BeginScope(t2);
                AmbientAuditTimeProvider.TryGetAmbientTime(out var innerTime).Should().BeTrue();
                innerTime.Should().Be(t2);
            }, null);

            // Disposing s1 a second time inside a context where s1 is still _currentScope.Value must be a no-op (kills L82 return; -> ;)
            var sSolo = AmbientAuditTimeProvider.BeginScope(t1);
            var capturedSolo = ExecutionContext.Capture()!;
            sSolo.Dispose();
            ExecutionContext.Run(capturedSolo, _ =>
            {
                sSolo.Dispose();
                AmbientAuditTimeProvider.Instance.GetUtcNow().Should().Be(t1);
            }, null);
        }

        // 2. Main flow has _currentScope.Value == null while disposing a scope created inside Task.Run (kills null deref mutants)
        IDisposable? childCreatedScope = null;
        await Task.Run(() =>
        {
            childCreatedScope = AmbientAuditTimeProvider.BeginScope(t1);
        });
        AmbientAuditTimeProvider.TryGetAmbientTime(out _).Should().BeFalse();
        childCreatedScope!.Dispose();
        AmbientAuditTimeProvider.TryGetAmbientTime(out _).Should().BeFalse();
    }

    // AuditAction, AuditActor, AuditChange, AuditImpersonation, AuditRecord, AuditCursorToken

    [Fact]
    public void Primitives_InitSettersAndGuards_EnforceValidationAndMessageContracts()
    {
        // AuditAction.Code init setter + IsValid true
        var action = AuditAction.Create with { Code = "UpdatedCode" };
        action.Code.Should().Be("UpdatedCode");
        action.IsValid.Should().BeTrue();
        Action badActionInit = () => _ = AuditAction.Create with { Code = "   " };
        badActionInit.Should().Throw<ArgumentException>();

        // AuditActor.Type ctor message + init setter valid & invalid
        Action badActorCtor = () => _ = new AuditActor((AuditActorType)99, "u1");
        badActorCtor.Should().Throw<ArgumentOutOfRangeException>()
            .WithMessage("*Actor Type must be a defined AuditActorType value.*");

        var actor = AuditActor.System with { Type = AuditActorType.Service };
        actor.Type.Should().Be(AuditActorType.Service);
        Action badActorTypeInit = () => _ = AuditActor.System with { Type = (AuditActorType)99 };
        badActorTypeInit.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("Type")
            .WithMessage("*Actor Type must be a defined AuditActorType value.*");

        // AuditChange.Field init setter
        var change = new AuditChange("Old", "1", "2") with { Field = "New" };
        change.Field.Should().Be("New");
        Action badChangeFieldInit = () => _ = change with { Field = "   " };
        badChangeFieldInit.Should().Throw<ArgumentException>();

        // AuditImpersonation.ImpersonatorType init setter + ForSupportSession(null) + ValidateTarget messages
        var imp = new AuditImpersonation("op-1", "reason") with { ImpersonatorType = AuditActorType.Integration };
        imp.ImpersonatorType.Should().Be(AuditActorType.Integration);
        Action badImpTypeInit = () => _ = imp with { ImpersonatorType = (AuditActorType)99 };
        badImpTypeInit.Should().Throw<ArgumentOutOfRangeException>()
            .WithParameterName("ImpersonatorType")
            .WithMessage("*ImpersonatorType must be a defined AuditActorType value.*");

        Action supportNullTicket = () => _ = AuditImpersonation.ForSupportSession("op-1", null!, "Reason");
        supportNullTicket.Should().Throw<ArgumentNullException>().WithParameterName("ticketReference");

        Action anonTarget = () => imp.ValidateTarget(AuditActor.Anonymous);
        anonTarget.Should().Throw<InvalidOperationException>()
            .WithMessage("*Delegated impersonation cannot target an actor of type 'Anonymous'*");
        Action sysTarget = () => imp.ValidateTarget(AuditActor.System);
        sysTarget.Should().Throw<InvalidOperationException>()
            .WithMessage("*Delegated impersonation cannot target an actor of type 'SystemProcess'*");

        // AuditRecord.Action init with default(AuditAction) + FreezeChanges reference preservation & default ImmutableArray guard
        var baseRec = AuditRecordBuilder.BuildDefault();
        Action badActionRecord = () => _ = baseRec with { Action = default };
        badActionRecord.Should().Throw<ArgumentException>().WithParameterName("Action");

        IReadOnlyList<AuditChange> frozenChanges = ImmutableArray.Create(change);
        var recWithFrozen = baseRec with { Changes = frozenChanges };
        recWithFrozen.Changes.Should().BeSameAs(frozenChanges);

        Action defaultImmutableChanges = () => _ = baseRec with { Changes = default(ImmutableArray<AuditChange>) };
        defaultImmutableChanges.Should().Throw<InvalidOperationException>();

        // AuditCursorToken v2 non-numeric utcTicks
        var badV2NonNumeric = Convert.ToBase64String(Encoding.UTF8.GetBytes($"v2:notanumber:{Guid.NewGuid():N}"));
        AuditCursorToken.TryParse(badV2NonNumeric, out _, out _).Should().BeFalse();
    }

    // AuditMerkleTree

    [Fact]
    public void AuditMerkleTree_GoldenOddNodeVectorAndArrayPoolBoundaries_KillAllMutants()
    {
        // Golden vector independently verified via RFC 6962 + 0x02 odd trailing node with big-endian index 2
        byte[] LeafHash(string s)
        {
            var utf8 = Encoding.UTF8.GetBytes(s);
            var buf = new byte[1 + utf8.Length];
            buf[0] = 0x00;
            utf8.CopyTo(buf, 1);
            return SHA256.HashData(buf);
        }

        var l0 = LeafHash("h1");
        var l1 = LeafHash("h2");
        var l2 = LeafHash("h3");
        var pair = new byte[65];
        pair[0] = 0x01;
        l0.CopyTo(pair, 1);
        l1.CopyTo(pair, 33);
        var n0 = SHA256.HashData(pair);

        var odd = new byte[37];
        odd[0] = 0x02;
        l2.CopyTo(odd, 1);
        odd[36] = 2; // big-endian int32 index = 2
        var n1 = SHA256.HashData(odd);

        pair[0] = 0x01;
        n0.CopyTo(pair, 1);
        n1.CopyTo(pair, 33);
        var expectedHex = Convert.ToHexString(SHA256.HashData(pair)).ToLowerInvariant();

        AuditMerkleTree.ComputeRoot(OddMerkleInputsA).Should().Be(expectedHex);
        AuditMerkleTree.ComputeRoot(OddMerkleInputsA)
            .Should().NotBe(AuditMerkleTree.ComputeRoot(OddMerkleInputsB));

        RunOnDedicatedThread(() =>
        {
            // 1. L = 60 -> maxByteCount = 184 <= 256 (stackalloc; kills true ? Rent : null)
            var canary256 = ArrayPool<byte>.Shared.Rent(256);
            Array.Fill(canary256, (byte)0xAA);
            ArrayPool<byte>.Shared.Return(canary256, clearArray: false);
            _ = AuditMerkleTree.ComputeRoot(new[] { new string('a', 60) });
            var check256 = ArrayPool<byte>.Shared.Rent(256);
            ReferenceEquals(check256, canary256).Should().BeTrue();
            check256.Should().OnlyContain(b => b == 0xAA);

            // 2. L = 84 -> maxByteCount = (84 + 1) * 3 + 1 = 256 (exact boundary; kills maxByteCount >= 256)
            Array.Fill(check256, (byte)0xBB);
            ArrayPool<byte>.Shared.Return(check256, clearArray: false);
            _ = AuditMerkleTree.ComputeRoot(new[] { new string('b', 84) });
            var checkExact = ArrayPool<byte>.Shared.Rent(256);
            ReferenceEquals(checkExact, check256).Should().BeTrue();
            checkExact.Should().OnlyContain(b => b == 0xBB);
            ArrayPool<byte>.Shared.Return(checkExact, clearArray: true);

            // 3. L = 170 -> maxByteCount = 513 + 1 = 514 (bucket 1024) vs mutant -1 = 512 (bucket 512)
            var canary512 = ArrayPool<byte>.Shared.Rent(512);
            Array.Fill(canary512, (byte)0xCC);
            ArrayPool<byte>.Shared.Return(canary512, clearArray: false);
            _ = AuditMerkleTree.ComputeRoot(new[] { new string('c', 170) });
            var check512 = ArrayPool<byte>.Shared.Rent(512);
            ReferenceEquals(check512, canary512).Should().BeTrue();
            check512.Should().OnlyContain(b => b == 0xCC);

            // 4. L = 100 -> maxByteCount = 304 > 256 (bucket 512); verifies Return(..., clearArray: true)
            Array.Fill(check512, (byte)0xDD);
            ArrayPool<byte>.Shared.Return(check512, clearArray: false);
            _ = AuditMerkleTree.ComputeRoot(new[] { new string('d', 100) });
            var reRented512 = ArrayPool<byte>.Shared.Rent(512);
            ReferenceEquals(reRented512, check512).Should().BeTrue();
            reRented512.Should().OnlyContain(b => b == 0);
            ArrayPool<byte>.Shared.Return(reRented512, clearArray: true);
        });
    }

    // HmacAuditIntegrityService

    [Fact]
    public void HmacAuditIntegrityService_KeyIdSelection_SecurityExtensionsGoldenVectors_And_HexDecodeMutants()
    {
        var currentKey = RandomNumberGenerator.GetBytes(32);
        var v1Key = RandomNumberGenerator.GetBytes(32);
        var strictProvider = new StrictKeyIdIntegrityProvider(currentKey, v1Key);
        var strictSvc = new HmacAuditIntegrityService(strictProvider, new HmacSha256AuditHashAlgorithm());

        // 1. KeyId null and whitespace must call GetCurrentKey, NOT GetKey
        var recNullKey = CreateMinimalCanonicalRecord() with { KeyId = null };
        var recWsKey = CreateMinimalCanonicalRecord() with { KeyId = "   " };
        var hashNull = strictSvc.ComputeHash(recNullKey, null);
        var hashWs = strictSvc.ComputeHash(recWsKey, null);
        hashNull.Should().Be(hashWs);

        // Same key provider (TestAuditIntegrityProvider): KeyId = "v1" must still produce a distinct hash due to "key1#" canonicalization
        var sameKeySvc = new HmacAuditIntegrityService(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());
        var verifyNullEx = Assert.Throws<ArgumentNullException>(() => sameKeySvc.Verify(null!));
        verifyNullEx.ParamName.Should().Be("record");
        var hNoKeyId = sameKeySvc.ComputeHash(recNullKey, null);
        var hWithKeyId = sameKeySvc.ComputeHash(recNullKey with { KeyId = "v1" }, null);
        hWithKeyId.Should().NotBe(hNoKeyId);

        // Golden vector for KeyId = "v1" and extended security context (both with and without Impersonation)
        var secNoImp = CreateMinimalCanonicalRecord() with
        {
            Context = new AuditContext("t", "s") { ExecutionPlane = AuditExecutionPlane.Control },
            KeyId = "v1"
        };
        var secNoImpHash = sameKeySvc.ComputeHash(secNoImp, null);
        sameKeySvc.Verify(secNoImp with { IntegrityHash = secNoImpHash }).Should().BeTrue();

        // Tampering ExecutionPlane alone (when OrganizationId is null) or OrganizationId alone (when ExecutionPlane is Unspecified)
        var plainBase = CreateMinimalCanonicalRecord();
        var plainHash = sameKeySvc.ComputeHash(plainBase, null);
        sameKeySvc.Verify(plainBase with
        {
            Context = plainBase.Context with { ExecutionPlane = AuditExecutionPlane.Control },
            IntegrityHash = plainHash
        }).Should().BeFalse();
        sameKeySvc.Verify(plainBase with
        {
            Context = plainBase.Context with { OrganizationId = "org-1" },
            IntegrityHash = plainHash
        }).Should().BeFalse();

        // Explicit golden vector asserting exact canonical bytes ("sec1#", "1#", "0#", "key1#")
        var secWithImp = CreateMinimalCanonicalRecord() with
        {
            Context = new AuditContext("t", "s") { ExecutionPlane = AuditExecutionPlane.Control, OrganizationId = "o" },
            SecurityClassification = AuditSecurityClassification.PrivilegedControl,
            Impersonation = new AuditImpersonation("imp", "just", "tkt", "ses", AuditActorType.User, "Imp"),
            KeyId = "v1"
        };
        var expectedSecNoImp = ComputeExpectedHmacSha256(
            new TestAuditIntegrityProvider().GetCurrentKey("t").Span,
            "32~00000000000000000000000000000000|1~0|1~t|1~s|1~1|1~a|-1~|1~C|1~R|1~1|-1~|-1~|1~1|-1~|-1~|-1~|-1~|-1~|-1~|-1~|-1~|0#sec1#1~2|-1~|1~0|0#key1#2~v1|");
        secNoImpHash.Should().Be(expectedSecNoImp);

        var expectedSecWithImp = ComputeExpectedHmacSha256(
            new TestAuditIntegrityProvider().GetCurrentKey("t").Span,
            "32~00000000000000000000000000000000|1~0|1~t|1~s|1~1|1~a|-1~|1~C|1~R|1~1|-1~|-1~|1~1|-1~|-1~|-1~|-1~|-1~|-1~|-1~|-1~|0#sec1#1~2|1~o|1~2|1#1~1|3~imp|3~Imp|4~just|3~tkt|3~ses|key1#2~v1|");
        sameKeySvc.ComputeHash(secWithImp, null).Should().Be(expectedSecWithImp);

        // 2. Hex decode mutant killers (TryDecodeHex L173 || -> &&, L175 return true, L188 >= 'A' || <= 'F', L189 return +1)
        var testKeyProvider = new TestAuditIntegrityProvider();
        var zeroDigest = new byte[32];
        var zeroSvc = new HmacAuditIntegrityService(testKeyProvider, new CapturingHashAlgorithm(32, zeroDigest));
        var zeroHex = zeroSvc.ComputeHash(plainBase, null);
        zeroHex.Should().StartWith("00");
        zeroSvc.Verify(plainBase with { IntegrityHash = "g" + zeroHex[1..] }).Should().BeFalse();

        var ff11Digest = new byte[32];
        ff11Digest[0] = 0xFF;
        ff11Digest[1] = 0x11;
        var ff11Svc = new HmacAuditIntegrityService(testKeyProvider, new CapturingHashAlgorithm(32, ff11Digest));
        var ff11Hex = ff11Svc.ComputeHash(plainBase, null);
        ff11Hex.Should().StartWith("ff11");
        ff11Svc.Verify(plainBase with { IntegrityHash = "gf" + ff11Hex[2..] }).Should().BeFalse();
        ff11Svc.Verify(plainBase with { IntegrityHash = "fg" + ff11Hex[2..] }).Should().BeFalse();
        ff11Svc.Verify(plainBase with { IntegrityHash = "ffg" + ff11Hex[3..] }).Should().BeFalse();

        var ninetyDigest = new byte[32];
        ninetyDigest[0] = 0x90;
        var ninetySvc = new HmacAuditIntegrityService(testKeyProvider, new CapturingHashAlgorithm(32, ninetyDigest));
        var ninetyHex = ninetySvc.ComputeHash(plainBase, null);
        ninetyHex.Should().StartWith("90");
        ninetySvc.Verify(plainBase with { IntegrityHash = "@" + ninetyHex[1..] }).Should().BeFalse();
    }

    [Fact]
    public void HmacAuditIntegrityService_DigestAndUtf8AndCharBufferPools_KillAllBoundaryAndCleanupMutants()
    {
        var keyProvider = new TestAuditIntegrityProvider();

        RunOnDedicatedThread(() =>
        {
            // Digest rental boundary (> 128) & ArrayPool<byte>.Shared cleanup
            var svc32 = new HmacAuditIntegrityService(keyProvider, new CapturingHashAlgorithm(32));
            var svc128 = new HmacAuditIntegrityService(keyProvider, new CapturingHashAlgorithm(128));
            var svc129 = new HmacAuditIntegrityService(keyProvider, new CapturingHashAlgorithm(129));
            var recSmall = CreateMinimalCanonicalRecord();

            // 1. digestLength = 32 must NOT rent from bucket 32 (kills true ? Rent : null)
            var canary32 = ArrayPool<byte>.Shared.Rent(32);
            Array.Fill(canary32, (byte)0xAA);
            ArrayPool<byte>.Shared.Return(canary32, clearArray: false);
            var h32 = svc32.ComputeHash(recSmall, null);
            svc32.Verify(recSmall with { IntegrityHash = h32 }).Should().BeTrue();
            var check32 = ArrayPool<byte>.Shared.Rent(32);
            ReferenceEquals(check32, canary32).Should().BeTrue();
            check32.Should().OnlyContain(b => b == 0xAA);
            ArrayPool<byte>.Shared.Return(check32, clearArray: true);

            // 2. digestLength = 128 must NOT rent from bucket 128 (kills >= 128)
            var canary128 = ArrayPool<byte>.Shared.Rent(128);
            Array.Fill(canary128, (byte)0xBB);
            ArrayPool<byte>.Shared.Return(canary128, clearArray: false);
            var h128 = svc128.ComputeHash(recSmall, null);
            svc128.Verify(recSmall with { IntegrityHash = h128 }).Should().BeTrue();
            var check128 = ArrayPool<byte>.Shared.Rent(128);
            ReferenceEquals(check128, canary128).Should().BeTrue();
            check128.Should().OnlyContain(b => b == 0xBB);
            ArrayPool<byte>.Shared.Return(check128, clearArray: true);

            // 3. digestLength = 129 rents > 128 (kills false ? ... and < 128 on L44/L45/L86/L87/L88/L89)
            var h129 = svc129.ComputeHash(recSmall, null);
            svc129.Verify(recSmall with { IntegrityHash = h129 }).Should().BeTrue();

            // 4. digestLength = 8193 (bucket 16384, isolated) verifies Return(..., clearArray: true) on ComputeHash & Verify independently
            var svc8193 = new HmacAuditIntegrityService(keyProvider, new CapturingHashAlgorithm(8193));
            var canary16kA = ArrayPool<byte>.Shared.Rent(16384);
            Array.Fill(canary16kA, (byte)0xCC);
            ArrayPool<byte>.Shared.Return(canary16kA, clearArray: false);

            var h8193 = svc8193.ComputeHash(recSmall, null);
            var re16kAfterCompute = ArrayPool<byte>.Shared.Rent(16384);
            ReferenceEquals(re16kAfterCompute, canary16kA).Should().BeTrue();
            re16kAfterCompute.Should().OnlyContain(b => b == 0);

            var canary16kB = ArrayPool<byte>.Shared.Rent(16384);
            Array.Fill(re16kAfterCompute, (byte)0xCC);
            Array.Fill(canary16kB, (byte)0xDD);
            ArrayPool<byte>.Shared.Return(re16kAfterCompute, clearArray: false);
            ArrayPool<byte>.Shared.Return(canary16kB, clearArray: false);

            svc8193.Verify(recSmall with { IntegrityHash = h8193 }).Should().BeTrue();

            var re16kA = ArrayPool<byte>.Shared.Rent(16384);
            var re16kB = ArrayPool<byte>.Shared.Rent(16384);
            new[] { re16kA, re16kB }.Should().BeEquivalentTo(new[] { re16kAfterCompute, canary16kB });
            re16kA.Should().OnlyContain(b => b == 0);
            re16kB.Should().OnlyContain(b => b == 0);
            ArrayPool<byte>.Shared.Return(re16kA, clearArray: true);
            ArrayPool<byte>.Shared.Return(re16kB, clearArray: true);

            // ComputeDigest UTF-8 rental boundary (> 1023) & ArrayPool<byte>.Shared cleanup
            var capAlgo = new CapturingHashAlgorithm(32);
            var capSvc = new HmacAuditIntegrityService(keyProvider, capAlgo);

            // 5. canonicalChars.Length == 340 -> maxByteCount == 1023 (kills maxByteCount >= 1023 & true ? ...)
            var canaryByte1024 = ArrayPool<byte>.Shared.Rent(1024);
            Array.Fill(canaryByte1024, (byte)0xEE);
            ArrayPool<byte>.Shared.Return(canaryByte1024, clearArray: false);

            var rec340 = CreateMinimalCanonicalRecord(new string('x', 221));
            _ = capSvc.ComputeHash(rec340, null);
            capAlgo.LastDataLength.Should().Be(340);

            var checkByte1024 = ArrayPool<byte>.Shared.Rent(1024);
            ReferenceEquals(checkByte1024, canaryByte1024).Should().BeTrue();
            checkByte1024.Should().OnlyContain(b => b == 0xEE);
            ArrayPool<byte>.Shared.Return(checkByte1024, clearArray: true);

            // 6. canonicalChars.Length == 341 -> maxByteCount == 1026 > 1023 (kills false ? ... & < 1023)
            var rec341 = CreateMinimalCanonicalRecord(new string('x', 222));
            _ = capSvc.ComputeHash(rec341, null);
            capAlgo.LastDataLength.Should().Be(341);

            // 7. Large payload (maxByteCount > 4096 -> byte bucket 8192) verifies Return(..., clearArray: true)
            var canaryByte8192 = ArrayPool<byte>.Shared.Rent(8192);
            Array.Fill(canaryByte8192, (byte)0x55);
            ArrayPool<byte>.Shared.Return(canaryByte8192, clearArray: false);

            var recBigUtf8 = CreateMinimalCanonicalRecord(new string('u', 1900));
            _ = capSvc.ComputeHash(recBigUtf8, null);
            capAlgo.LastDataLength.Should().BeGreaterThan(1900);

            var reByte8192 = ArrayPool<byte>.Shared.Rent(8192);
            ReferenceEquals(reByte8192, canaryByte8192).Should().BeTrue();
            reByte8192.Should().OnlyContain(b => b == 0);
            ArrayPool<byte>.Shared.Return(reByte8192, clearArray: true);

            // CharBuffer capacity boundary (== 512), multi-step growth (512->1024->2048), Dispose cleanup

            // 8. Exact canonicalChars.Length == 512 (kills >= on _position + length > _buffer.Length)
            var canaryChar1024 = ArrayPool<char>.Shared.Rent(1024);
            Array.Fill(canaryChar1024, '\u00AA');
            ArrayPool<char>.Shared.Return(canaryChar1024, clearArray: false);

            var rec512 = CreateMinimalCanonicalRecord(new string('p', 393));
            _ = capSvc.ComputeHash(rec512, null);
            capAlgo.LastDataLength.Should().Be(512);

            var checkChar1024 = ArrayPool<char>.Shared.Rent(1024);
            ReferenceEquals(checkChar1024, canaryChar1024).Should().BeTrue();
            checkChar1024.Should().OnlyContain(c => c == '\u00AA');

            // 9. Single CharBuffer growth (512 -> 1024) verifies Dispose returns & clears bucket 1024
            Array.Fill(checkChar1024, '\u00BB');
            ArrayPool<char>.Shared.Return(checkChar1024, clearArray: false);

            var rec700 = CreateMinimalCanonicalRecord(new string('q', 581));
            _ = capSvc.ComputeHash(rec700, null);
            capAlgo.LastDataLength.Should().Be(700);

            var reChar1024 = ArrayPool<char>.Shared.Rent(1024);
            ReferenceEquals(reChar1024, checkChar1024).Should().BeTrue();
            reChar1024.Should().OnlyContain(c => c == '\0');

            // 10. Multi-step CharBuffer growth (512 -> 1024 -> 2048) verifies EnsureCapacity returns & clears old 1024 buffer
            var canaryChar2048 = ArrayPool<char>.Shared.Rent(2048);
            Array.Fill(reChar1024, '\u00CC');
            Array.Fill(canaryChar2048, '\u00DD');
            ArrayPool<char>.Shared.Return(reChar1024, clearArray: false);
            ArrayPool<char>.Shared.Return(canaryChar2048, clearArray: false);

            var recMultiStep = CreateMinimalCanonicalRecord(new string('m', 420)) with
            {
                Changes = new[]
                {
                    new AuditChange("F1", new string('a', 300), new string('b', 300)),
                    new AuditChange("F2", new string('c', 300), new string('d', 300))
                }
            };
            _ = capSvc.ComputeHash(recMultiStep, null);
            capAlgo.LastDataLength.Should().BeGreaterThan(1500);

            var reStep1024 = ArrayPool<char>.Shared.Rent(1024);
            var reStep2048 = ArrayPool<char>.Shared.Rent(2048);
            ReferenceEquals(reStep1024, reChar1024).Should().BeTrue();
            reStep1024.Should().OnlyContain(c => c == '\0');
            ReferenceEquals(reStep2048, canaryChar2048).Should().BeTrue();
            reStep2048.Should().OnlyContain(c => c == '\0');

            // 11. Exception path in ComputeDigest still clears & returns both byteBuffer (8192) and CharBuffer (2048)
            var exByteSeed = ArrayPool<byte>.Shared.Rent(8192);
            Array.Fill(reStep2048, '\u00EE');
            Array.Fill(exByteSeed, (byte)0x77);
            ArrayPool<char>.Shared.Return(reStep2048, clearArray: false);
            ArrayPool<byte>.Shared.Return(exByteSeed, clearArray: false);
            ArrayPool<char>.Shared.Return(reStep1024, clearArray: true);

            var throwingSvc = new HmacAuditIntegrityService(keyProvider, new CapturingHashAlgorithm(32, throwOnCompute: true));
            var recException = CreateMinimalCanonicalRecord(new string('e', 1600));
            Action throwAct = () => _ = throwingSvc.ComputeHash(recException, null);
            throwAct.Should().Throw<InvalidOperationException>();

            var reExChar2048 = ArrayPool<char>.Shared.Rent(2048);
            var reExByte8192 = ArrayPool<byte>.Shared.Rent(8192);
            ReferenceEquals(reExChar2048, reStep2048).Should().BeTrue();
            reExChar2048.Should().OnlyContain(c => c == '\0');
            ReferenceEquals(reExByte8192, exByteSeed).Should().BeTrue();
            reExByte8192.Should().OnlyContain(b => b == 0);

            ArrayPool<char>.Shared.Return(reExChar2048, clearArray: true);
            ArrayPool<byte>.Shared.Return(reExByte8192, clearArray: true);
        });
    }

    private static string ComputeExpectedHmacSha256(ReadOnlySpan<byte> key, string canonical)
    {
        var bytes = Encoding.UTF8.GetBytes(canonical);
        var digest = HMACSHA256.HashData(key, bytes);
        return Convert.ToHexString(digest).ToLowerInvariant();
    }
}
