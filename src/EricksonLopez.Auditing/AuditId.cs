// Copyright © Erickson Lopez. MIT License.
using System;
using System.Security.Cryptography;
using System.Threading;

namespace EricksonLopez.Auditing;

/// <summary>Provides factory methods for generating time-ordered unique identifiers conforming to RFC 9562 UUIDv7.</summary>
public static class AuditId
{
    // Packed state: bits 12..59 = 48-bit Unix ms timestamp, bits 0..11 = 12-bit monotonic sequence (rand_a)
    private static long _state;

    /// <summary>Creates a new strictly monotonic, time-ordered unique identifier conforming to RFC 9562 Section 6.2 UUIDv7.</summary>
    /// <remarks>
    /// Embeds a 48-bit millisecond-precision Unix timestamp and a 12-bit lock-free monotonic counter (<c>rand_a</c>)
    /// with clock-rollback clamping and zero heap allocations, ensuring strict chronological ordering across tight bursts.
    /// </remarks>
    /// <returns>A new time-ordered <see cref="Guid"/> identifier.</returns>
    public static Guid NewId()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long nextMs;
        int nextSeq;

        var spin = new SpinWait();
        while (true)
        {
            var prevState = Volatile.Read(ref _state);
            var prevMs = prevState >> 12;
            var prevSeq = (int)(prevState & 0xFFF);

            if (nowMs > prevMs)
            {
                nextMs = nowMs;
                nextSeq = 0;
            }
            else if (prevSeq < 0xFFF)
            {
                nextMs = prevMs;
                nextSeq = prevSeq + 1;
            }
            else
            {
                nextMs = prevMs + 1;
                nextSeq = 0;
            }

            var nextState = (nextMs << 12) | (uint)nextSeq;
            if (Interlocked.CompareExchange(ref _state, nextState, prevState) == prevState)
            {
                break;
            }

            spin.SpinOnce();
        }

        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes.Slice(8, 8));

        // 48-bit big-endian Unix timestamp in milliseconds
        bytes[0] = (byte)(nextMs >> 40);
        bytes[1] = (byte)(nextMs >> 32);
        bytes[2] = (byte)(nextMs >> 24);
        bytes[3] = (byte)(nextMs >> 16);
        bytes[4] = (byte)(nextMs >> 8);
        bytes[5] = (byte)nextMs;

        // 4-bit version (7) + top 4 bits of 12-bit monotonic counter (rand_a)
        bytes[6] = (byte)(0x70 | ((nextSeq >> 8) & 0x0F));
        bytes[7] = (byte)(nextSeq & 0xFF);

        // 2-bit variant (10) in byte 8
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

        return new Guid(bytes, bigEndian: true);
    }
}
