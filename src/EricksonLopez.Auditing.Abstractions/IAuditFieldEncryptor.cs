// Copyright © Erickson Lopez. MIT License.
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Defines an authenticated field-level encryption and decryption service for GDPR Art. 17 Crypto-Shredding.
/// </summary>
public interface IAuditFieldEncryptor
{
    /// <summary>
    /// Encrypts a plaintext field value using the cryptographic key associated with <paramref name="subjectId"/>.
    /// </summary>
    /// <param name="plaintext">The plaintext field value to encrypt.</param>
    /// <param name="subjectId">The tenant or subject identifier whose encryption key is used.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the authenticated ciphertext payload formatted with the <c>ENC:v1:</c> envelope prefix.
    /// </returns>
    ValueTask<string> EncryptAsync(string plaintext, string subjectId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Decrypts an <c>ENC:v1:</c> ciphertext field value using the cryptographic key associated with <paramref name="subjectId"/>,
    /// or returns <c>[SHREDDED]</c> if the subject's key has been permanently destroyed.
    /// </summary>
    /// <param name="ciphertext">The <c>ENC:v1:</c> ciphertext value to decrypt.</param>
    /// <param name="subjectId">The tenant or subject identifier whose encryption key is used.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the decrypted plaintext value, or <c>[SHREDDED]</c> if the key was destroyed.
    /// </returns>
    ValueTask<string> DecryptAsync(string ciphertext, string subjectId, CancellationToken cancellationToken = default);
}
