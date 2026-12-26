// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using AwesomeAssertions;
using Xunit;

namespace EricksonLopez.Auditing.Abstractions.Tests;

public sealed class AuditMerkleTreeTests
{
    private static readonly string[] SingleLeaf = new[] { "hash-0" };
    private static readonly string[] EvenLeaves = new[] { "hash-0", "hash-1", "hash-2", "hash-3" };
    private static readonly string[] EvenPaddedLeaves = new[] { "  hash-0  ", "hash-1", "hash-2", "hash-3" };
    private static readonly string[] OddLeaves = new[] { "hash-0", "hash-1", "hash-2", "hash-3", "hash-4" };
    private static readonly string[] OrderedLeaves = new[] { "entry-a", "entry-b", "entry-c" };
    private static readonly string[] ReorderedLeaves = new[] { "entry-b", "entry-a", "entry-c" };

    [Fact]
    public void ComputeRoot_NullHashes_ThrowsArgumentNullException()
    {
        Action act = () => _ = AuditMerkleTree.ComputeRoot(null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("recordHashes");
    }

    [Fact]
    public void ComputeRoot_EmptyCollection_ReturnsNull()
    {
        AuditMerkleTree.ComputeRoot(Array.Empty<string>()).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ComputeRoot_NullOrWhitespaceEntry_ThrowsArgumentException(string? invalidHash)
    {
        var list = new List<string> { "abc123", invalidHash! };
        Action act = () => _ = AuditMerkleTree.ComputeRoot(list);
        act.Should().Throw<ArgumentException>().WithParameterName("recordHashes");
    }

    [Fact]
    public void ComputeRoot_SingleEvenAndOddLeafCounts_ProducesDeterministic64CharHex()
    {
        var single = AuditMerkleTree.ComputeRoot(SingleLeaf);
        single.Should().NotBeNull();
        single!.Length.Should().Be(64);
        single.Should().MatchRegex("^[0-9a-f]{64}$");

        var even = AuditMerkleTree.ComputeRoot(EvenLeaves);
        var evenRepeat = AuditMerkleTree.ComputeRoot(EvenPaddedLeaves);
        even.Should().Be(evenRepeat);

        var odd = AuditMerkleTree.ComputeRoot(OddLeaves);
        odd.Should().NotBeNull();
        odd!.Length.Should().Be(64);
        odd.Should().NotBe(even);
    }

    [Fact]
    public void ComputeRoot_OddLeafDuplicationAdversarialAttack_ProducesDistinctRootsPreventingCve20122459()
    {
        var oddBatch = new[] { "h1", "h2", "h3" };
        var duplicatedTrailingBatch = new[] { "h1", "h2", "h3", "h3" };

        var rootOdd = AuditMerkleTree.ComputeRoot(oddBatch);
        var rootDuplicated = AuditMerkleTree.ComputeRoot(duplicatedTrailingBatch);

        rootOdd.Should().NotBe(rootDuplicated);
    }

    [Fact]
    public void ComputeRoot_ReorderedLeaves_ProducesDistinctRoot()
    {
        var ordered = AuditMerkleTree.ComputeRoot(OrderedLeaves);
        var reordered = AuditMerkleTree.ComputeRoot(ReorderedLeaves);

        ordered.Should().NotBe(reordered);
    }

    [Fact]
    public void VerifyRoot_ValidTamperedUppercaseShortAndEmptyInputs_EvaluatesAccurately()
    {
        Action nullHashes = () => _ = AuditMerkleTree.VerifyRoot(null!, "abc");
        nullHashes.Should().Throw<ArgumentNullException>();

        var hashes = new[] { "h1", "h2", "h3" };
        var validRoot = AuditMerkleTree.ComputeRoot(hashes)!;

        AuditMerkleTree.VerifyRoot(hashes, validRoot).Should().BeTrue();
        AuditMerkleTree.VerifyRoot(hashes, "  " + validRoot.ToUpperInvariant() + "  ").Should().BeTrue();

        var flipped = (validRoot[0] == 'a' ? 'b' : 'a') + validRoot.Substring(1);
        AuditMerkleTree.VerifyRoot(hashes, flipped).Should().BeFalse();
        AuditMerkleTree.VerifyRoot(hashes, "short-root").Should().BeFalse();
        AuditMerkleTree.VerifyRoot(hashes, null).Should().BeFalse();
        AuditMerkleTree.VerifyRoot(hashes, "   ").Should().BeFalse();
        AuditMerkleTree.VerifyRoot(Array.Empty<string>(), validRoot).Should().BeFalse();
    }
}
