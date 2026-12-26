// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EricksonLopez.Auditing;

/// <summary>Provides computation and verification of HMAC-SHA256 integrity hashes for cryptographic chaining of audit records.</summary>
/// <remarks>
/// Canonicalization binds <see cref="AuditRecord.OccurredAt"/> at millisecond precision (<c>ToUnixTimeMilliseconds()</c>)
/// to maintain deterministic cross-engine verification parity across persistence providers (including 1 ms BSON DateTime in MongoDB
/// and SQL datetime types). Sub-millisecond cursor precision is preserved separately in <see cref="AuditCursorToken"/>.
/// </remarks>
public sealed class HmacAuditIntegrityService
{
    private readonly IAuditIntegrityProvider _keyProvider;
    private readonly IAuditHashAlgorithm _hashAlgorithm;

    /// <summary>Initializes a new instance of the <see cref="HmacAuditIntegrityService"/> class.</summary>
    /// <param name="keyProvider">The cryptographic key provider for tenant integrity keys.</param>
    /// <param name="hashAlgorithm">The cryptographic hash algorithm used for integrity signatures.</param>
    /// <exception cref="ArgumentNullException"><paramref name="keyProvider"/> or <paramref name="hashAlgorithm"/> is <see langword="null"/>.</exception>
    public HmacAuditIntegrityService(IAuditIntegrityProvider keyProvider, IAuditHashAlgorithm hashAlgorithm)
    {
        _keyProvider = keyProvider ?? throw new ArgumentNullException(nameof(keyProvider));
        _hashAlgorithm = hashAlgorithm ?? throw new ArgumentNullException(nameof(hashAlgorithm));
    }

    /// <summary>Gets the cryptographic integrity key provider used by this service.</summary>
    public IAuditIntegrityProvider KeyProvider => _keyProvider;

    /// <summary>Computes the HMAC-SHA256 hash for an audit record, incorporating the preceding record hash.</summary>
    /// <param name="record">The audit record to hash.</param>
    /// <param name="previousHash">The hash of the preceding record in the tenant chain, or <see langword="null"/> for the initial record.</param>
    /// <returns>The lowercase hexadecimal HMAC-SHA256 digest string.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    public string ComputeHash(AuditRecord record, string? previousHash)
    {
        ArgumentNullException.ThrowIfNull(record);

        int digestLength = _hashAlgorithm.HashLengthInBytes;
        byte[]? rentedDigest = digestLength > 128 ? System.Buffers.ArrayPool<byte>.Shared.Rent(digestLength) : null;
        Span<byte> hash = rentedDigest is not null ? rentedDigest.AsSpan(0, digestLength) : stackalloc byte[128];
        hash = hash.Slice(0, digestLength);
        try
        {
            ComputeDigest(record, previousHash, hash);
            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            // Stryker disable once Statement : Equivalent mutation - stackalloc span is local to stack frame and unobservable in safe managed execution; pooled arrays are cleared by ArrayPool.Return(..., clearArray: true)
            hash.Clear();
            if (rentedDigest is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rentedDigest, clearArray: true);
            }
        }
    }

    /// <summary>Determines whether the integrity hash of a stored audit record matches its recomputed value.</summary>
    /// <param name="record">The audit record whose integrity is to be verified.</param>
    /// <returns><see langword="true"/> if the integrity hash is valid and matches; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    public bool Verify(AuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        int digestLength = _hashAlgorithm.HashLengthInBytes;
        if (string.IsNullOrEmpty(record.IntegrityHash) || record.IntegrityHash.Length != digestLength * 2)
        {
            return false;
        }

        byte[]? rentedExpected = digestLength > 128 ? System.Buffers.ArrayPool<byte>.Shared.Rent(digestLength) : null;
        byte[]? rentedActual = digestLength > 128 ? System.Buffers.ArrayPool<byte>.Shared.Rent(digestLength) : null;
        Span<byte> expectedDigest = rentedExpected is not null ? rentedExpected.AsSpan(0, digestLength) : stackalloc byte[128];
        expectedDigest = expectedDigest.Slice(0, digestLength);
        Span<byte> actualDigest = rentedActual is not null ? rentedActual.AsSpan(0, digestLength) : stackalloc byte[128];
        actualDigest = actualDigest.Slice(0, digestLength);
        try
        {
            if (!TryDecodeHex(record.IntegrityHash, actualDigest))
            {
                return false;
            }

            ComputeDigest(record, record.PreviousHash, expectedDigest);
            return CryptographicOperations.FixedTimeEquals(expectedDigest, actualDigest);
        }
        finally
        {
            // Stryker disable once Statement : Equivalent mutation - stackalloc span is local to stack frame and unobservable in safe managed execution; pooled arrays are cleared by ArrayPool.Return(..., clearArray: true)
            expectedDigest.Clear();
            // Stryker disable once Statement : Equivalent mutation - stackalloc span is local to stack frame and unobservable in safe managed execution; pooled arrays are cleared by ArrayPool.Return(..., clearArray: true)
            actualDigest.Clear();
            if (rentedExpected is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rentedExpected, clearArray: true);
            }
            if (rentedActual is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rentedActual, clearArray: true);
            }
        }
    }

    private void ComputeDigest(AuditRecord record, string? previousHash, Span<byte> destination)
    {
        Span<char> initialCharSpan = stackalloc char[512];
        var charBuffer = new CharBuffer(initialCharSpan);
        try
        {
            BuildCanonicalChars(ref charBuffer, record, previousHash);
            var canonicalChars = charBuffer.AsSpan();

            int maxByteCount = Encoding.UTF8.GetMaxByteCount(canonicalChars.Length);
            byte[]? byteBuffer = maxByteCount > 1023
                ? System.Buffers.ArrayPool<byte>.Shared.Rent(maxByteCount)
                : null;
            Span<byte> utf8Span = byteBuffer != null
                ? byteBuffer.AsSpan(0, maxByteCount)
                : stackalloc byte[1024];

            try
            {
                int byteCount = Encoding.UTF8.GetBytes(canonicalChars, utf8Span);
                var canonicalBytes = utf8Span.Slice(0, byteCount);

                var key = string.IsNullOrWhiteSpace(record.KeyId)
                    ? _keyProvider.GetCurrentKey(record.Context.TenantId)
                    : _keyProvider.GetKey(record.Context.TenantId, record.KeyId);

                _hashAlgorithm.ComputeHash(canonicalBytes, key.Span, destination);
            }
            finally
            {
                // Stryker disable once Statement : Equivalent mutation - stackalloc span is local to stack frame and unobservable in safe managed execution; pooled arrays are cleared by ArrayPool.Return(..., clearArray: true)
                utf8Span.Clear();
                if (byteBuffer is not null)
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(byteBuffer, clearArray: true);
                }
            }
        }
        finally
        {
            // Stryker disable once Statement : Equivalent mutation - stackalloc span is local to stack frame and unobservable in safe managed execution; pooled CharBuffer is cleared in Dispose()
            initialCharSpan.Clear();
            charBuffer.Dispose();
        }
    }

    private static bool TryDecodeHex(ReadOnlySpan<char> hex, Span<byte> destination)
    {
        // Caller Verify guarantees hex.Length == destination.Length * 2
        for (int i = 0; i < destination.Length; i++)
        {
            int hi = ParseHexNibble(hex[i * 2]);
            int lo = ParseHexNibble(hex[i * 2 + 1]);
            if (hi < 0 || lo < 0)
            {
                return false;
            }

            destination[i] = (byte)((hi << 4) | lo);
        }

        return true;
    }

    private static int ParseHexNibble(char c)
    {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    }

    // Canonical byte representation — deterministic, includes all persisted forensic fields
    private static void BuildCanonicalChars(ref CharBuffer buffer, AuditRecord record, string? previousHash)
    {
        buffer.AppendField(record.Id);
        buffer.AppendField(record.OccurredAt.ToUnixTimeMilliseconds());
        buffer.AppendField(record.Context.TenantId.Value);
        buffer.AppendField(record.Context.Source);
        buffer.AppendField((int)record.Actor.Type);
        buffer.AppendField(record.Actor.Id);
        buffer.AppendField(record.Actor.DisplayName);
        buffer.AppendField(record.Action.Code);
        buffer.AppendField(record.Resource.Type);
        buffer.AppendField(record.Resource.Id);
        buffer.AppendField(record.Resource.AggregateType);
        buffer.AppendField(record.Resource.AggregateId);
        buffer.AppendField((int)record.Outcome);
        buffer.AppendField(record.ErrorCode);
        buffer.AppendField(record.Context.CorrelationId);
        buffer.AppendField(record.Context.CausationId);
        buffer.AppendField(record.Context.RequestId);
        buffer.AppendField(record.Context.IpAddress);
        buffer.AppendField(record.Context.UserAgent);
        buffer.AppendField(record.Context.IdempotencyKey);
        buffer.AppendField(previousHash);

        if (record.Changes is null || record.Changes.Count == 0)
        {
            buffer.Append("0#");
        }
        else
        {
            var sorted = new List<AuditChange>(record.Changes);
            sorted.Sort(static (a, b) =>
            {
                int cmp = string.CompareOrdinal(a.Field, b.Field);
                if (cmp != 0) return cmp;
                cmp = a.IsRedacted.CompareTo(b.IsRedacted);
                if (cmp != 0) return cmp;
                cmp = string.CompareOrdinal(a.OldValue, b.OldValue);
                if (cmp != 0) return cmp;
                return string.CompareOrdinal(a.NewValue, b.NewValue);
            });
            buffer.Append(sorted.Count);
            buffer.Append('#');
            for (int i = 0; i < sorted.Count; i++)
            {
                var c = sorted[i];
                buffer.AppendField(c.Field);
                buffer.AppendField(c.OldValue);
                buffer.AppendField(c.NewValue);
                buffer.Append(c.IsRedacted ? '1' : '0');
                buffer.Append('|');
            }
        }

        if (HasExtendedSecurityContext(record))
        {
            buffer.Append("sec1#");
            buffer.AppendField((int)record.Context.ExecutionPlane);
            buffer.AppendField(record.Context.OrganizationId);
            buffer.AppendField((int)record.SecurityClassification);

            if (record.Impersonation is { } imp)
            {
                buffer.Append('1');
                buffer.Append('#');
                buffer.AppendField((int)imp.ImpersonatorType);
                buffer.AppendField(imp.ImpersonatorId);
                buffer.AppendField(imp.ImpersonatorDisplayName);
                buffer.AppendField(imp.Justification);
                buffer.AppendField(imp.TicketReference);
                buffer.AppendField(imp.SessionId);
            }
            else
            {
                buffer.Append("0#");
            }
        }

        if (!string.IsNullOrWhiteSpace(record.KeyId))
        {
            buffer.Append("key1#");
            buffer.AppendField(record.KeyId);
        }
    }

    private static bool HasExtendedSecurityContext(AuditRecord record)
    {
        return record.Context.ExecutionPlane != AuditExecutionPlane.Unspecified
            || record.Context.OrganizationId is not null
            || record.SecurityClassification != AuditSecurityClassification.Standard
            || record.Impersonation is not null;
    }

    private ref struct CharBuffer
    {
        private char[]? _rentedBuffer;
        private Span<char> _buffer;
        private int _position;

        public CharBuffer(Span<char> initialBuffer)
        {
            _rentedBuffer = null;
            _buffer = initialBuffer;
            _position = 0;
        }

        public void Append(scoped ReadOnlySpan<char> value)
        {
            EnsureCapacity(value.Length);
            value.CopyTo(_buffer.Slice(_position));
            _position += value.Length;
        }

        public void Append(char value)
        {
            EnsureCapacity(1);
            _buffer[_position++] = value;
        }

        public void Append(int value)
        {
            Span<char> span = stackalloc char[11];
            value.TryFormat(span, out int charsWritten, default, CultureInfo.InvariantCulture);
            Append(span.Slice(0, charsWritten));
        }


        public void AppendField(string? value)
        {
            if (value is null)
            {
                Append("-1~");
            }
            else
            {
                Append(value.Length);
                Append('~');
                Append(value);
            }
            Append('|');
        }

        public void AppendField(int value)
        {
            Span<char> span = stackalloc char[11];
            value.TryFormat(span, out int charsWritten, default, CultureInfo.InvariantCulture);
            Append(charsWritten);
            Append('~');
            Append(span.Slice(0, charsWritten));
            Append('|');
        }

        public void AppendField(long value)
        {
            Span<char> span = stackalloc char[20];
            value.TryFormat(span, out int charsWritten, default, CultureInfo.InvariantCulture);
            Append(charsWritten);
            Append('~');
            Append(span.Slice(0, charsWritten));
            Append('|');
        }

        public void AppendField(Guid value)
        {
            Span<char> span = stackalloc char[32]; // "N" format is 32 chars
            value.TryFormat(span, out int charsWritten, "N");
            Append(charsWritten);
            Append('~');
            Append(span.Slice(0, charsWritten));
            Append('|');
        }

        private void EnsureCapacity(int length)
        {
            if (_position + length > _buffer.Length)
            {
                int required = _position + length;
                // Stryker disable once Arithmetic : Equivalent mutation - _buffer.Length is always 2^k >= 512 and required > 2^k, so Math.Max(2^(k+1), required) and Math.Max(2^(k-1), required) always map to the same ArrayPool<char>.Shared power-of-2 bucket
                int newCap = Math.Max(_buffer.Length * 2, required);
                var newBuffer = System.Buffers.ArrayPool<char>.Shared.Rent(newCap);
                _buffer.Slice(0, _position).CopyTo(newBuffer);
                if (_rentedBuffer != null)
                {
                    System.Buffers.ArrayPool<char>.Shared.Return(_rentedBuffer, clearArray: true);
                }
                _rentedBuffer = newBuffer;
                _buffer = newBuffer;
            }
        }

        public ReadOnlySpan<char> AsSpan() => _buffer.Slice(0, _position);

        public void Dispose()
        {
            if (_rentedBuffer != null)
            {
                System.Buffers.ArrayPool<char>.Shared.Return(_rentedBuffer, clearArray: true);
                _rentedBuffer = null;
            }
        }
    }
}
