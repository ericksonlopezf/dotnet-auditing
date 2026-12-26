// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Implements authenticated AES-256-GCM field-level encryption and GDPR Art. 17 crypto-shredding using an <see cref="IAuditCryptoKeyProvider"/>.
/// </summary>
public sealed class AesGcmAuditFieldEncryptor : IAuditFieldEncryptor
{
    /// <summary>Specifies the prefix prepended to all encrypted field payloads.</summary>
    public const string EnvelopePrefix = "ENC:v1:";

    /// <summary>Specifies the placeholder returned when attempting to decrypt a field whose subject key has been shredded.</summary>
    public const string ShreddedPlaceholder = "[SHREDDED]";

    private const int _nonceSize = 12;
    private const int _tagSize = 16;
    private const int _keySize = 32;

    private readonly IAuditCryptoKeyProvider _keyProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="AesGcmAuditFieldEncryptor"/> class.
    /// </summary>
    /// <param name="keyProvider">The cryptographic key provider managing per-subject AES-256 keys.</param>
    /// <exception cref="ArgumentNullException"><paramref name="keyProvider"/> is <see langword="null"/>.</exception>
    public AesGcmAuditFieldEncryptor(IAuditCryptoKeyProvider keyProvider)
    {
        _keyProvider = keyProvider ?? throw new ArgumentNullException(nameof(keyProvider));
    }

    /// <summary>
    /// Formats a collision-free, tenant-scoped subject key identifier for GDPR Art. 17 crypto-shredding isolation.
    /// </summary>
    /// <param name="tenantId">The tenant identifier scoping the subject.</param>
    /// <param name="subjectId">The data subject (actor) identifier within the tenant.</param>
    /// <returns>A canonical length-prefixed scoped subject identifier.</returns>
    /// <exception cref="ArgumentException"><paramref name="subjectId"/> is <see langword="null"/> or white-space.</exception>
    public static string FormatScopedSubjectId(string tenantId, string subjectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);
        var normalizedTenant = tenantId ?? string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"t:{normalizedTenant.Length}:{normalizedTenant}|s:{subjectId.Length}:{subjectId}");
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="plaintext"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="subjectId"/> is <see langword="null"/> or white-space.</exception>
    /// <exception cref="CryptographicException">The key returned by the provider is not 32 bytes (256 bits).</exception>
    public ValueTask<string> EncryptAsync(string plaintext, string subjectId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);

        return EncryptCoreAsync(plaintext, subjectId, subjectId, cancellationToken);
    }

    /// <summary>
    /// Encrypts a plaintext field value using a tenant-scoped subject DEK and binds canonical Additional Authenticated Data (AAD)
    /// over <paramref name="tenantId"/>, <paramref name="subjectId"/>, <paramref name="recordId"/>, and <paramref name="fieldName"/>
    /// to prevent cross-field or cross-record ciphertext splicing.
    /// </summary>
    /// <param name="plaintext">The plaintext field value to encrypt.</param>
    /// <param name="tenantId">The tenant identifier scoping the record.</param>
    /// <param name="subjectId">The data subject (actor) identifier within the tenant.</param>
    /// <param name="recordId">The unique audit record identifier.</param>
    /// <param name="fieldName">The field name being encrypted.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the authenticated ciphertext payload formatted with the <c>ENC:v1:</c> envelope prefix.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="plaintext"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="subjectId"/> or <paramref name="fieldName"/> is <see langword="null"/> or white-space.</exception>
    /// <exception cref="CryptographicException">The key returned by the provider is not 32 bytes (256 bits).</exception>
    public ValueTask<string> EncryptAsync(
        string plaintext,
        string tenantId,
        string subjectId,
        Guid recordId,
        string fieldName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var scopedSubject = FormatScopedSubjectId(tenantId, subjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);

        var aad = BuildCanonicalAad(tenantId, subjectId, recordId, fieldName);
        return EncryptCoreAsync(plaintext, scopedSubject, aad, cancellationToken);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="ciphertext"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="subjectId"/> is <see langword="null"/> or white-space.</exception>
    /// <exception cref="CryptographicException">The envelope is malformed/truncated, authentication fails, or the key length is not 32 bytes.</exception>
    public ValueTask<string> DecryptAsync(string ciphertext, string subjectId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectId);

        return DecryptCoreAsync(ciphertext, subjectId, subjectId, cancellationToken);
    }

    /// <summary>
    /// Decrypts an <c>ENC:v1:</c> ciphertext field value using the tenant-scoped subject DEK and verifies canonical AAD
    /// bound to <paramref name="tenantId"/>, <paramref name="subjectId"/>, <paramref name="recordId"/>, and <paramref name="fieldName"/>.
    /// </summary>
    /// <param name="ciphertext">The <c>ENC:v1:</c> ciphertext value to decrypt.</param>
    /// <param name="tenantId">The tenant identifier scoping the record.</param>
    /// <param name="subjectId">The data subject (actor) identifier within the tenant.</param>
    /// <param name="recordId">The unique audit record identifier.</param>
    /// <param name="fieldName">The field name being decrypted.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>
    /// A <see cref="ValueTask{TResult}"/> representing the asynchronous (or synchronously completed) operation.
    /// The result contains the decrypted plaintext value, or <c>[SHREDDED]</c> if the subject's key was permanently shredded.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="ciphertext"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="subjectId"/> or <paramref name="fieldName"/> is <see langword="null"/> or white-space.</exception>
    /// <exception cref="CryptographicException">The envelope is malformed/truncated, authentication fails, or the key length is not 32 bytes.</exception>
    public ValueTask<string> DecryptAsync(
        string ciphertext,
        string tenantId,
        string subjectId,
        Guid recordId,
        string fieldName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        var scopedSubject = FormatScopedSubjectId(tenantId, subjectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);

        var aad = BuildCanonicalAad(tenantId, subjectId, recordId, fieldName);
        return DecryptCoreAsync(ciphertext, scopedSubject, aad, cancellationToken);
    }

    private async ValueTask<string> EncryptCoreAsync(
        string plaintext,
        string keyLookupId,
        string aadString,
        CancellationToken cancellationToken)
    {
        if (plaintext.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
        {
            return plaintext;
        }

        var key = await _keyProvider.GetEncryptionKeyAsync(keyLookupId, cancellationToken).ConfigureAwait(false);
        byte[]? plaintextBytes = null;
        try
        {
            if (key is null || key.Length != _keySize)
            {
                throw new CryptographicException($"Encryption key for subject '{keyLookupId}' must be exactly {_keySize} bytes (256 bits).");
            }

            plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
            var aadBytes = Encoding.UTF8.GetBytes(aadString);
            var envelope = new byte[_nonceSize + _tagSize + plaintextBytes.Length];

            var nonce = envelope.AsSpan(0, _nonceSize);
            var tag = envelope.AsSpan(_nonceSize, _tagSize);
            var ciphertext = envelope.AsSpan(_nonceSize + _tagSize, plaintextBytes.Length);

            RandomNumberGenerator.Fill(nonce);

            using var aesGcm = new AesGcm(key, _tagSize);
            aesGcm.Encrypt(nonce, plaintextBytes, ciphertext, tag, aadBytes);

            return string.Concat(EnvelopePrefix, Convert.ToBase64String(envelope));
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
            // Stryker disable once Statement : Equivalent mutation - scrubbing ephemeral local plaintext buffer does not alter output
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    private async ValueTask<string> DecryptCoreAsync(
        string ciphertext,
        string keyLookupId,
        string aadString,
        CancellationToken cancellationToken)
    {
        if (!ciphertext.StartsWith(EnvelopePrefix, StringComparison.Ordinal))
        {
            return ciphertext;
        }

        byte[]? key = null;
        byte[]? plaintextBytes = null;
        try
        {
            try
            {
                key = await _keyProvider.GetEncryptionKeyAsync(keyLookupId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is AuditKeyShreddedException or KeyNotFoundException)
            {
            }

            if (key is null || key.Length == 0)
            {
                return ShreddedPlaceholder;
            }

            if (key.Length != _keySize)
            {
                throw new CryptographicException($"Encryption key for subject '{keyLookupId}' must be exactly {_keySize} bytes (256 bits).");
            }

            var base64Payload = ciphertext.Substring(EnvelopePrefix.Length);
            var envelope = Convert.FromBase64String(base64Payload);
            if (envelope.Length < _nonceSize + _tagSize)
            {
                throw new CryptographicException("Encrypted field envelope is truncated or invalid.");
            }

            var nonce = envelope.AsSpan(0, _nonceSize);
            var tag = envelope.AsSpan(_nonceSize, _tagSize);
            var encryptedBytes = envelope.AsSpan(_nonceSize + _tagSize);
            plaintextBytes = new byte[encryptedBytes.Length];
            var aadBytes = Encoding.UTF8.GetBytes(aadString);

            using var aesGcm = new AesGcm(key, _tagSize);
            aesGcm.Decrypt(nonce, encryptedBytes, tag, plaintextBytes, aadBytes);

            return Encoding.UTF8.GetString(plaintextBytes);
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }
            // Stryker disable once Statement : Equivalent mutation - scrubbing ephemeral local plaintext buffer does not alter output
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    private static string BuildCanonicalAad(string tenantId, string subjectId, Guid recordId, string fieldName)
    {
        var t = tenantId ?? string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"aad:v1|{t.Length}:{t}|{subjectId.Length}:{subjectId}|{recordId:N}|{fieldName.Length}:{fieldName}");
    }
}
