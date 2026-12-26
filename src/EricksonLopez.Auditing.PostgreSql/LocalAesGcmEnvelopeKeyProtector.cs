// Copyright © Erickson Lopez. MIT License.
using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.PostgreSql;

/// <summary>
/// Local AES-256-GCM implementation of <see cref="IKmsEnvelopeKeyProtector"/> enforcing mandatory contextual AAD and deterministic key scrubbing.
/// </summary>
public sealed class LocalAesGcmEnvelopeKeyProtector : IKmsEnvelopeKeyProtector, IDisposable
{
    private const int _nonceBytes = 12;
    private const int _tagBytes = 16;

    private readonly byte[] _kek;
    private volatile bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalAesGcmEnvelopeKeyProtector"/> class.
    /// </summary>
    /// <param name="keyEncryptionKey">A 32-byte (256-bit) Key Encryption Key.</param>
    /// <exception cref="ArgumentException"><paramref name="keyEncryptionKey"/> is not exactly 32 bytes long.</exception>
    public LocalAesGcmEnvelopeKeyProtector(ReadOnlySpan<byte> keyEncryptionKey)
    {
        if (keyEncryptionKey.Length != 32)
        {
            throw new ArgumentException("Key Encryption Key (KEK) must be exactly 32 bytes (256 bits).", nameof(keyEncryptionKey));
        }

        _kek = keyEncryptionKey.ToArray();
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The protector has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> is canceled.</exception>
    /// <exception cref="ArgumentException"><paramref name="associatedData"/> is empty.</exception>
    public ValueTask<byte[]> WrapKeyAsync(
        ReadOnlyMemory<byte> plaintextDek,
        ReadOnlyMemory<byte> associatedData,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (associatedData.IsEmpty)
        {
            throw new ArgumentException("Contextual AssociatedData (AAD) is mandatory for DEK wrapping.", nameof(associatedData));
        }

        var output = new byte[1 + _nonceBytes + _tagBytes + plaintextDek.Length];
        output[0] = 0x01;
        var nonce = output.AsSpan(1, _nonceBytes);
        var tag = output.AsSpan(1 + _nonceBytes, _tagBytes);
        var cipher = output.AsSpan(1 + _nonceBytes + _tagBytes, plaintextDek.Length);

        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_kek, _tagBytes);
        aes.Encrypt(nonce, plaintextDek.Span, cipher, tag, associatedData.Span);
        return ValueTask.FromResult(output);
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The protector has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> is canceled.</exception>
    /// <exception cref="ArgumentException"><paramref name="associatedData"/> is empty.</exception>
    /// <exception cref="CryptographicException"><paramref name="wrappedDek"/> is malformed, uses an unsupported version, or fails authentication tag verification.</exception>
    public ValueTask<byte[]> UnwrapKeyAsync(
        ReadOnlyMemory<byte> wrappedDek,
        ReadOnlyMemory<byte> associatedData,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (associatedData.IsEmpty)
        {
            throw new ArgumentException("Contextual AssociatedData (AAD) is mandatory for DEK unwrapping.", nameof(associatedData));
        }

        var span = wrappedDek.Span;
        if (span.Length <= 1 + _nonceBytes + _tagBytes || span[0] != 0x01)
        {
            throw new CryptographicException("Wrapped DEK envelope is malformed or uses an unsupported version.");
        }

        var plainLen = span.Length - 1 - _nonceBytes - _tagBytes;
        var plaintext = new byte[plainLen];
        var nonce = span.Slice(1, _nonceBytes);
        var tag = span.Slice(1 + _nonceBytes, _tagBytes);
        var cipher = span.Slice(1 + _nonceBytes + _tagBytes, plainLen);

        try
        {
            using var aes = new AesGcm(_kek, _tagBytes);
            aes.Decrypt(nonce, cipher, tag, plaintext, associatedData.Span);
            return ValueTask.FromResult(plaintext);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    /// <summary>
    /// Zeroizes the in-memory Key Encryption Key bytes held by this protector.
    /// </summary>
    /// <remarks>
    /// Calling this method multiple times is safe and idempotent.
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CryptographicOperations.ZeroMemory(_kek);
    }
}
