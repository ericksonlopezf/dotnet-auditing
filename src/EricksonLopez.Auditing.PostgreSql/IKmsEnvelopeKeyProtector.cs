// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing.PostgreSql;

/// <summary>
/// Defines a contract for wrapping and unwrapping 256-bit per-subject Data Encryption Keys (DEKs) using a Key Encryption Key (KEK) managed by KMS or local AEAD.
/// </summary>
public interface IKmsEnvelopeKeyProtector
{
    /// <summary>
    /// Wraps a plaintext 32-byte DEK bound to <paramref name="associatedData"/>.
    /// </summary>
    /// <param name="plaintextDek">The 32-byte DEK to wrap.</param>
    /// <param name="associatedData">Mandatory contextual AAD binding the DEK to its subject identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the wrapped ciphertext envelope bytes.
    /// </returns>
    ValueTask<byte[]> WrapKeyAsync(
        ReadOnlyMemory<byte> plaintextDek,
        ReadOnlyMemory<byte> associatedData,
        CancellationToken ct = default);

    /// <summary>
    /// Unwraps a wrapped DEK ciphertext bound to <paramref name="associatedData"/>.
    /// </summary>
    /// <param name="wrappedDek">The wrapped ciphertext envelope bytes.</param>
    /// <param name="associatedData">Mandatory contextual AAD binding the DEK to its subject identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the unwrapped 32-byte DEK.
    /// </returns>
    ValueTask<byte[]> UnwrapKeyAsync(
        ReadOnlyMemory<byte> wrappedDek,
        ReadOnlyMemory<byte> associatedData,
        CancellationToken ct = default);
}
