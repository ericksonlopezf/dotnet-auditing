// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides a pipeline that filters change tracking records and context metadata to suppress, redact, or hash sensitive field values according to configured policies.
/// </summary>
public sealed class AuditSensitivityPipeline : IAuditSensitivityPipeline
{
    /// <summary>Gets the canonical redaction placeholder literal substituted for sensitive metadata entries.</summary>
    public const string RedactedLiteral = "[REDACTED]";

    private const string _truncatedSuffix = "[TRUNCATED]";
    private readonly AuditConfiguration _config;
    private readonly IAuditCryptoKeyProvider? _keyProvider;
    private readonly IAuditFieldEncryptor? _fieldEncryptor;

    /// <summary>
    /// Initializes a new instance of the <see cref="AuditSensitivityPipeline"/> class without a custom field encryptor,
    /// preserving binary compatibility with 3.0.x compiled callers.
    /// </summary>
    /// <param name="config">The audit configuration containing sensitivity policies.</param>
    /// <param name="keyProvider">The optional crypto key provider for GDPR crypto-shredding.</param>
    /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
    public AuditSensitivityPipeline(
        AuditConfiguration config,
        IAuditCryptoKeyProvider? keyProvider)
        : this(config, keyProvider, fieldEncryptor: null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="AuditSensitivityPipeline"/> class.</summary>
    /// <param name="config">The audit configuration containing sensitivity policies.</param>
    /// <param name="keyProvider">The optional crypto key provider for GDPR crypto-shredding.</param>
    /// <param name="fieldEncryptor">The optional field encryptor for GDPR crypto-shredding.</param>
    /// <exception cref="ArgumentNullException"><paramref name="config"/> is <see langword="null"/>.</exception>
    public AuditSensitivityPipeline(
        AuditConfiguration config,
        IAuditCryptoKeyProvider? keyProvider = null,
        IAuditFieldEncryptor? fieldEncryptor = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _keyProvider = keyProvider;
        _fieldEncryptor = fieldEncryptor ?? (keyProvider is not null ? new AesGcmAuditFieldEncryptor(keyProvider) : null);
    }

    /// <summary>Gets the optional crypto key provider configured for GDPR crypto-shredding.</summary>
    public IAuditCryptoKeyProvider? KeyProvider => _keyProvider;

    /// <summary>Gets the optional field encryptor configured for GDPR crypto-shredding.</summary>
    public IAuditFieldEncryptor? FieldEncryptor => _fieldEncryptor;

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="record"/> is <see langword="null"/>.</exception>
    public async ValueTask<AuditRecord> SanitizeAsync(AuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        var tenantId = record.Context.TenantId.Value;
        var subjectId = record.Actor.Id;

        var sanitizedChanges = await ApplyChangesInternalAsync(
            record.Changes,
            tenantId,
            subjectId,
            record.Id,
            cancellationToken).ConfigureAwait(false);

        var sanitizedMetadata = _config.SanitizeContextMetadata
            ? SanitizeMetadata(record.Context.Metadata)
            : BoundMetadata(record.Context.Metadata);

        var sanitizedUserAgent = SanitizeAndBoundString(record.Context.UserAgent, _config.MaxStringLength, stripCrLf: true);
        var sanitizedCorrelationId = SanitizeAndBoundString(record.Context.CorrelationId, _config.MaxStringLength, stripCrLf: true);
        var sanitizedCausationId = SanitizeAndBoundString(record.Context.CausationId, _config.MaxStringLength, stripCrLf: true);
        var sanitizedRequestId = SanitizeAndBoundString(record.Context.RequestId, _config.MaxStringLength, stripCrLf: true);
        var sanitizedIpAddress = SanitizeAndBoundString(record.Context.IpAddress, _config.MaxStringLength, stripCrLf: true);
        var sanitizedOrgId = SanitizeAndBoundString(record.Context.OrganizationId, _config.MaxStringLength, stripCrLf: true);

        var sanitizedErrorCode = SanitizeAndBoundString(record.ErrorCode, _config.MaxStringLength, stripCrLf: true);
        var sanitizedDisplayName = SanitizeAndBoundString(record.Actor.DisplayName, _config.MaxStringLength, stripCrLf: true);

        var sanitizedImpersonation = SanitizeImpersonation(record.Impersonation);

        var contextChanged = !ReferenceEquals(sanitizedMetadata, record.Context.Metadata)
            || !ReferenceEquals(sanitizedUserAgent, record.Context.UserAgent)
            || !ReferenceEquals(sanitizedCorrelationId, record.Context.CorrelationId)
            || !ReferenceEquals(sanitizedCausationId, record.Context.CausationId)
            || !ReferenceEquals(sanitizedRequestId, record.Context.RequestId)
            || !ReferenceEquals(sanitizedIpAddress, record.Context.IpAddress)
            || !ReferenceEquals(sanitizedOrgId, record.Context.OrganizationId);

        var changesChanged = !ReferenceEquals(sanitizedChanges, record.Changes);
        var errorCodeChanged = !ReferenceEquals(sanitizedErrorCode, record.ErrorCode);
        var actorChanged = !ReferenceEquals(sanitizedDisplayName, record.Actor.DisplayName);
        var impChanged = !ReferenceEquals(sanitizedImpersonation, record.Impersonation);

        if (!contextChanged && !changesChanged && !errorCodeChanged && !actorChanged && !impChanged)
        {
            return record;
        }

        var nextContext = contextChanged
            ? record.Context with
            {
                Metadata = sanitizedMetadata,
                UserAgent = sanitizedUserAgent,
                CorrelationId = sanitizedCorrelationId,
                CausationId = sanitizedCausationId,
                RequestId = sanitizedRequestId,
                IpAddress = sanitizedIpAddress,
                OrganizationId = sanitizedOrgId
            }
            : record.Context;

        var nextActor = actorChanged
            ? record.Actor with { DisplayName = sanitizedDisplayName }
            : record.Actor;

        return record with
        {
            Changes = sanitizedChanges,
            Context = nextContext,
            ErrorCode = sanitizedErrorCode,
            Actor = nextActor,
            Impersonation = sanitizedImpersonation
        };
    }

    /// <summary>
    /// Determines whether the specified field or metadata key matches the configured denylist or canonical credential/secret naming patterns.
    /// </summary>
    /// <param name="fieldName">The property, field, or metadata key name to evaluate.</param>
    /// <returns><see langword="true"/> if the key is classified as sensitive; otherwise, <see langword="false"/>.</returns>
    public bool IsSensitiveFieldName(string? fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            return false;
        }

        if (_config.GlobalFieldDenylist.Contains(fieldName))
        {
            return true;
        }

        return fieldName.Contains("Password", StringComparison.OrdinalIgnoreCase)
            || fieldName.Contains("Secret", StringComparison.OrdinalIgnoreCase)
            || fieldName.Contains("Token", StringComparison.OrdinalIgnoreCase)
            || fieldName.Contains("ApiKey", StringComparison.OrdinalIgnoreCase)
            || fieldName.Contains("Totp", StringComparison.OrdinalIgnoreCase)
            || fieldName.Contains("BackupCode", StringComparison.OrdinalIgnoreCase)
            || fieldName.Contains("RecoveryCode", StringComparison.OrdinalIgnoreCase)
            || fieldName.Contains("PrivateKey", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<AuditChange>?> ApplyAsync(IReadOnlyList<AuditChange>? changes, string tenantId, CancellationToken cancellationToken = default)
    {
        var effectiveSubject = string.IsNullOrWhiteSpace(tenantId) ? "default" : tenantId;
        return ApplyChangesInternalAsync(changes, tenantId: null, effectiveSubject, recordId: Guid.Empty, cancellationToken);
    }

    private async ValueTask<IReadOnlyList<AuditChange>?> ApplyChangesInternalAsync(
        IReadOnlyList<AuditChange>? changes,
        string? tenantId,
        string subjectId,
        Guid recordId,
        CancellationToken cancellationToken)
    {
        if (changes is null || changes.Count == 0)
        {
            return changes;
        }

        List<AuditChange>? result = null;
        var maxLen = _config.MaxStringLength;

        for (int i = 0; i < changes.Count; i++)
        {
            var change = changes[i];

            if (IsSensitiveFieldName(change.Field))
            {
                result ??= InitializeResult(changes, i);
                continue;
            }

            if (change.IsRedacted)
            {
                if (change.OldValue is null && change.NewValue is null)
                {
                    result?.Add(change);
                    continue;
                }

                result ??= InitializeResult(changes, i);
                result.Add(AuditChange.Redacted(change.Field));
                continue;
            }

            var modified = false;
            var newOld = change.OldValue;
            var newNew = change.NewValue;

            if (newOld is not null && !newOld.StartsWith(AesGcmAuditFieldEncryptor.EnvelopePrefix, StringComparison.Ordinal))
            {
                var cleanedOld = SanitizeAndBoundString(newOld, maxLen, stripCrLf: false);
                if (!ReferenceEquals(cleanedOld, newOld))
                {
                    newOld = cleanedOld;
                    modified = true;
                }
            }

            if (newNew is not null && !newNew.StartsWith(AesGcmAuditFieldEncryptor.EnvelopePrefix, StringComparison.Ordinal))
            {
                var cleanedNew = SanitizeAndBoundString(newNew, maxLen, stripCrLf: false);
                if (!ReferenceEquals(cleanedNew, newNew))
                {
                    newNew = cleanedNew;
                    modified = true;
                }
            }

            // Encrypt fields configured in EncryptedFields using GDPR crypto-shredding key provider
            if (_fieldEncryptor is not null && _config.EncryptedFields.Contains(change.Field))
            {
                if (newOld is not null && !newOld.StartsWith(AesGcmAuditFieldEncryptor.EnvelopePrefix, StringComparison.Ordinal))
                {
                    newOld = await EncryptFieldAsync(newOld, tenantId, subjectId, recordId, change.Field, cancellationToken).ConfigureAwait(false);
                    modified = true;
                }

                if (newNew is not null && !newNew.StartsWith(AesGcmAuditFieldEncryptor.EnvelopePrefix, StringComparison.Ordinal))
                {
                    newNew = await EncryptFieldAsync(newNew, tenantId, subjectId, recordId, change.Field, cancellationToken).ConfigureAwait(false);
                    modified = true;
                }
            }

            if (modified)
            {
                result ??= InitializeResult(changes, i);
                result.Add(new AuditChange(change.Field, newOld, newNew, change.IsRedacted));
                continue;
            }

            result?.Add(change);
        }

        if (result is null)
        {
            return changes;
        }

        return result.Count == 0 ? null : result;
    }

    private ValueTask<string> EncryptFieldAsync(
        string plaintext,
        string? tenantId,
        string subjectId,
        Guid recordId,
        string fieldName,
        CancellationToken cancellationToken)
    {
        if (tenantId is not null && _fieldEncryptor is AesGcmAuditFieldEncryptor aesEncryptor)
        {
            return aesEncryptor.EncryptAsync(plaintext, tenantId, subjectId, recordId, fieldName, cancellationToken);
        }

        var lookupId = tenantId is not null
            ? AesGcmAuditFieldEncryptor.FormatScopedSubjectId(tenantId, subjectId)
            : subjectId;
        return _fieldEncryptor!.EncryptAsync(plaintext, lookupId, cancellationToken);
    }

    private IReadOnlyDictionary<string, string>? SanitizeMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return metadata;
        }

        ImmutableDictionary<string, string>.Builder? builder = null;
        var maxLen = _config.MaxStringLength;

        foreach (var kvp in metadata)
        {
            string targetValue;
            if (IsSensitiveFieldName(kvp.Key))
            {
                targetValue = RedactedLiteral;
            }
            else
            {
                targetValue = SanitizeAndBoundString(kvp.Value, maxLen, stripCrLf: true) ?? string.Empty;
            }

            if (!string.Equals(kvp.Value, targetValue, StringComparison.Ordinal))
            {
                if (builder is null)
                {
                    builder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
                    foreach (var existing in metadata)
                    {
                        builder[existing.Key] = existing.Value;
                    }
                }

                builder[kvp.Key] = targetValue;
            }
        }

        return builder is null ? metadata : builder.ToImmutable();
    }

    private IReadOnlyDictionary<string, string>? BoundMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return metadata;
        }

        ImmutableDictionary<string, string>.Builder? builder = null;
        var maxLen = _config.MaxStringLength;

        foreach (var kvp in metadata)
        {
            var bounded = SanitizeAndBoundString(kvp.Value, maxLen, stripCrLf: true) ?? string.Empty;
            if (!ReferenceEquals(bounded, kvp.Value))
            {
                if (builder is null)
                {
                    builder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
                    foreach (var existing in metadata)
                    {
                        builder[existing.Key] = existing.Value;
                    }
                }

                builder[kvp.Key] = bounded;
            }
        }

        return builder is null ? metadata : builder.ToImmutable();
    }

    private AuditImpersonation? SanitizeImpersonation(AuditImpersonation? impersonation)
    {
        if (impersonation is null)
        {
            return null;
        }

        var maxLen = _config.MaxStringLength;
        var sanitizedJustification = SanitizeAndBoundString(impersonation.Justification, maxLen, stripCrLf: true);
        var sanitizedDisplay = SanitizeAndBoundString(impersonation.ImpersonatorDisplayName, maxLen, stripCrLf: true);

        if (ReferenceEquals(sanitizedJustification, impersonation.Justification)
            && ReferenceEquals(sanitizedDisplay, impersonation.ImpersonatorDisplayName))
        {
            return impersonation;
        }

        return impersonation with
        {
            Justification = sanitizedJustification!,
            ImpersonatorDisplayName = sanitizedDisplay
        };
    }

    private static string? SanitizeAndBoundString(string? value, int maxStringLength, bool stripCrLf)
    {
        if (value is null)
        {
            return null;
        }

        var cleaned = StripDisallowedControlChars(value, stripCrLf);

        if (cleaned.Length <= maxStringLength || IsAlreadyTruncated(cleaned, maxStringLength))
        {
            return cleaned;
        }

        var cut = maxStringLength;
        if (char.IsHighSurrogate(cleaned[cut - 1]))
        {
            cut--;
        }

        return string.Concat(cleaned.AsSpan(0, cut), _truncatedSuffix);
    }

    private static string StripDisallowedControlChars(string value, bool stripCrLf)
    {
        var firstBad = -1;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\0' || (stripCrLf && (c == '\r' || c == '\n')))
            {
                firstBad = i;
                break;
            }
        }

        if (firstBad < 0)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        sb.Append(value, 0, firstBad);
        for (int i = firstBad + 1; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\0' || (stripCrLf && (c == '\r' || c == '\n')))
            {
                continue;
            }
            sb.Append(c);
        }

        return sb.ToString();
    }

    private static bool IsAlreadyTruncated(string value, int maxStringLength)
    {
        return value.Length <= maxStringLength + _truncatedSuffix.Length
            && value.EndsWith(_truncatedSuffix, StringComparison.Ordinal);
    }

    private static List<AuditChange> InitializeResult(IReadOnlyList<AuditChange> changes, int upToIndex)
    {
        var list = new List<AuditChange>(changes.Count);
        for (int j = 0; j < upToIndex; j++)
        {
            list.Add(changes[j]);
        }
        return list;
    }

    /// <summary>
    /// Calculates the lowercase hexadecimal SHA-256 digest of the specified string value, with optional cryptographic salt.
    /// </summary>
    /// <remarks>
    /// Security notice: Calling this method with <paramref name="salt"/> set to <see langword="null"/> or empty produces
    /// an unsalted SHA-256 digest that is vulnerable to rainbow-table inversion and cross-tenant correlation for low-entropy PII.
    /// Prefer supplying a high-entropy per-tenant salt or calling <see cref="HashValueKeyed"/> with a secret HMAC key.
    /// </remarks>
    /// <param name="value">The plaintext string value to hash.</param>
    /// <param name="salt">The optional salt to prevent rainbow table attacks on low-entropy values.</param>
    /// <returns>The lowercase hexadecimal SHA-256 digest of the input string.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static string HashValue(string value, string? salt = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (string.IsNullOrEmpty(salt))
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        var combined = $"{salt}:{value}";
        var saltedBytes = SHA256.HashData(Encoding.UTF8.GetBytes(combined));
        return Convert.ToHexString(saltedBytes).ToLowerInvariant();
    }

    /// <summary>
    /// Calculates the lowercase hexadecimal keyed HMAC-SHA256 pseudonymization digest of the specified string value.
    /// </summary>
    /// <param name="value">The plaintext string value to pseudonymize.</param>
    /// <param name="key">The non-empty secret HMAC key bytes.</param>
    /// <returns>The lowercase 64-character hexadecimal HMAC-SHA256 digest.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> is empty.</exception>
    public static string HashValueKeyed(string value, ReadOnlySpan<byte> key)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (key.IsEmpty)
        {
            throw new ArgumentException("HMAC pseudonymization key cannot be empty.", nameof(key));
        }

        var valueBytes = Encoding.UTF8.GetBytes(value);
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, valueBytes, mac);
        return Convert.ToHexStringLower(mac);
    }
}
