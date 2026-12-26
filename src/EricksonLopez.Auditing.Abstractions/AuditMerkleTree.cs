// Copyright © Erickson Lopez. MIT License.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides deterministic, second-preimage-resistant binary SHA-256 Merkle tree root computation and constant-time batch integrity verification for sealed audit batches.
/// </summary>
public static class AuditMerkleTree
{
    private const byte _leafDomainPrefix = 0x00;
    private const byte _internalDomainPrefix = 0x01;
    private const byte _oddNodeDomainPrefix = 0x02;

    /// <summary>
    /// Computes the deterministic binary SHA-256 Merkle root over an ordered sequence of audit record hashes.
    /// </summary>
    /// <remarks>
    /// Uses RFC 6962 domain separation (<c>0x00</c> for leaves, <c>0x01</c> for internal nodes) and a dedicated
    /// <c>0x02</c> domain prefix with a big-endian positional index for odd trailing nodes instead of duplicating the trailing node,
    /// mitigating leaf-duplication collision vulnerabilities (CVE-2012-2459). Leaf hex strings are canonicalized to lowercase.
    /// </remarks>
    /// <param name="recordHashes">The ordered sequence of non-empty record integrity hashes.</param>
    /// <returns>The lowercase 64-character hexadecimal SHA-256 Merkle root, or <see langword="null"/> if <paramref name="recordHashes"/> is empty.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="recordHashes"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="recordHashes"/> contains a <see langword="null"/> or white-space hash entry.</exception>
    public static string? ComputeRoot(IReadOnlyList<string> recordHashes)
    {
        ArgumentNullException.ThrowIfNull(recordHashes);

        if (recordHashes.Count == 0)
        {
            return null;
        }

        var currentLevel = new byte[recordHashes.Count][];
        for (int i = 0; i < recordHashes.Count; i++)
        {
            var entry = recordHashes[i];
            if (string.IsNullOrWhiteSpace(entry))
            {
                throw new ArgumentException("Record hash entries cannot be null or whitespace.", nameof(recordHashes));
            }

            currentLevel[i] = HashLeaf(entry.Trim().ToLowerInvariant());
        }

        int currentLength = currentLevel.Length;
        Span<byte> pairBuffer = stackalloc byte[1 + 32 + 32];
        Span<byte> oddBuffer = stackalloc byte[1 + 32 + 4];

        while (currentLength > 1)
        {
            int nextLength = (currentLength + 1) / 2;
            for (int i = 0; i < currentLength; i += 2)
            {
                int targetIndex = i / 2;
                if (i + 1 < currentLength)
                {
                    pairBuffer[0] = _internalDomainPrefix;
                    currentLevel[i].CopyTo(pairBuffer.Slice(1, 32));
                    currentLevel[i + 1].CopyTo(pairBuffer.Slice(33, 32));
                    currentLevel[targetIndex] = SHA256.HashData(pairBuffer);
                }
                else
                {
                    oddBuffer[0] = _oddNodeDomainPrefix;
                    currentLevel[i].CopyTo(oddBuffer.Slice(1, 32));
                    BinaryPrimitives.WriteInt32BigEndian(oddBuffer.Slice(33, 4), i);
                    currentLevel[targetIndex] = SHA256.HashData(oddBuffer);
                }
            }

            currentLength = nextLength;
        }

        return FormatLowerHex(currentLevel[0]);
    }

    /// <summary>
    /// Verifies in constant time whether the recomputed Merkle root for the specified ordered hashes matches the expected sealed Merkle root.
    /// </summary>
    /// <param name="recordHashes">The ordered sequence of record integrity hashes in the batch.</param>
    /// <param name="expectedMerkleRoot">The expected sealed 64-character hexadecimal Merkle root.</param>
    /// <returns><see langword="true"/> if the batch hashes are non-empty and match <paramref name="expectedMerkleRoot"/>; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="recordHashes"/> is <see langword="null"/>.</exception>
    public static bool VerifyRoot(IReadOnlyList<string> recordHashes, string? expectedMerkleRoot)
    {
        ArgumentNullException.ThrowIfNull(recordHashes);

        if (string.IsNullOrWhiteSpace(expectedMerkleRoot) || recordHashes.Count == 0)
        {
            return false;
        }

        var computed = ComputeRoot(recordHashes)!;

        var normalizedExpected = expectedMerkleRoot.Trim().ToLowerInvariant();
        if (normalizedExpected.Length != computed.Length)
        {
            return false;
        }

        var expectedBytes = Encoding.ASCII.GetBytes(normalizedExpected);
        var computedBytes = Encoding.ASCII.GetBytes(computed);

        return CryptographicOperations.FixedTimeEquals(expectedBytes, computedBytes);
    }

    private static byte[] HashLeaf(string normalizedEntry)
    {
        int maxByteCount = Encoding.UTF8.GetMaxByteCount(normalizedEntry.Length) + 1;
        byte[]? rented = maxByteCount > 256 ? System.Buffers.ArrayPool<byte>.Shared.Rent(maxByteCount) : null;
        Span<byte> buffer = rented is not null ? rented.AsSpan(0, maxByteCount) : stackalloc byte[256];
        try
        {
            buffer[0] = _leafDomainPrefix;
            int bytesWritten = Encoding.UTF8.GetBytes(normalizedEntry, buffer.Slice(1));
            return SHA256.HashData(buffer.Slice(0, 1 + bytesWritten));
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented, clearArray: true);
            }
        }
    }

    private static string FormatLowerHex(ReadOnlySpan<byte> digest)
    {
        return Convert.ToHexStringLower(digest);
    }
}
