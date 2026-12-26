// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;

namespace EricksonLopez.Auditing;

/// <summary>Represents runtime configuration options for the auditing pipeline.</summary>
public sealed class AuditConfiguration
{
    private int _maxStringLength = 4000;

    /// <summary>
    /// Gets or sets the default failure handling behavior when the audit store fails.
    /// </summary>
    /// <value>The default failure behavior policy. The default value is <see cref="AuditFailureBehavior.FailClosed"/>.</value>
    public AuditFailureBehavior DefaultFailureBehavior { get; set; } = AuditFailureBehavior.FailClosed;

    /// <summary>
    /// Gets the set of action codes for which store failures must always propagate regardless of <see cref="DefaultFailureBehavior"/>.
    /// </summary>
    public HashSet<string> CriticalActionCodes { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        AuditAction.Login.Code,
        AuditAction.Delete.Code,
        AuditAction.GrantPermission.Code,
        AuditAction.RevokePermission.Code,
        AuditAction.ImpersonationStarted.Code,
        AuditAction.ImpersonationEnded.Code,
        AuditAction.BreakGlassActivated.Code,
        AuditAction.GenesisBootstrap.Code,
        AuditAction.MfaDisabled.Code,
        AuditAction.AccountLockedOut.Code,
        AuditAction.SecretRotated.Code,
        AuditAction.TokenRevoked.Code
    };

    /// <summary>
    /// Gets the global set of field names always excluded from change tracking records across all types.
    /// </summary>
    public HashSet<string> GlobalFieldDenylist { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "Password",
        "PasswordHash",
        "PasswordSalt",
        "Token",
        "AccessToken",
        "RefreshToken",
        "Secret",
        "ApiKey",
        "ApiSecret",
        "ClientSecret",
        "PrivateKey",
        "Certificate",
        "CreditCardNumber",
        "CardNumber",
        "Cvv",
        "Ssn",
        "Pin",
        "SecurityAnswer",
        "TotpSecret",
        "TotpCode",
        "OtpAuthUri",
        "ManualEntryKey",
        "BackupCode",
        "BackupCodes",
        "RecoveryCode",
        "RecoveryCodes",
        "AuthorizationHeader",
        "ConnectionString",
        "SigningKey",
        "HmacKey",
        "EncryptionKey"
    };

    /// <summary>
    /// Gets the set of field names whose change values must be encrypted using authenticated AES-256-GCM
    /// via <see cref="IAuditCryptoKeyProvider"/> to support GDPR Art. 17 Crypto-Shredding.
    /// </summary>
    public HashSet<string> EncryptedFields { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets a value indicating whether HMAC chain integrity verification is enabled globally.
    /// </summary>
    public bool EnableIntegrityChain { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether sensitive secret keys inside <see cref="AuditContext.Metadata"/> are automatically redacted to <c>[REDACTED]</c>.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to redact sensitive metadata keys automatically; otherwise, <see langword="false"/>.
    /// The default value is <see langword="true"/>.
    /// </value>
    public bool SanitizeContextMetadata { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether delegated support impersonation records always enforce fail-closed persistence regardless of <see cref="DefaultFailureBehavior"/>.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to enforce fail-closed persistence on impersonated records; otherwise, <see langword="false"/>.
    /// The default value is <see langword="true"/>.
    /// </value>
    public bool FailClosedOnImpersonation { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether real-time security alerting via <see cref="SecurityAlertAuditStoreDecorator"/> is enabled.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to emit security alerts for high-criticality records; otherwise, <see langword="false"/>.
    /// The default value is <see langword="false"/>.
    /// </value>
    public bool EnableSecurityAlerts { get; set; }

    /// <summary>
    /// Gets or sets how <see cref="IEntityAuditStamper"/> resolves the stamped actor identifier during active delegated impersonation.
    /// </summary>
    /// <value>
    /// The actor resolution strategy (<c>ImpersonatorId ?? ActorId</c> when <see cref="EntityAuditActorResolution.EffectiveOperator"/>).
    /// The default value is <see cref="EntityAuditActorResolution.EffectiveOperator"/>.
    /// </value>
    public EntityAuditActorResolution EntityActorResolution { get; set; } = EntityAuditActorResolution.EffectiveOperator;

    /// <summary>
    /// Gets or sets the maximum number of records buffered in the batch channel before applying backpressure.
    /// </summary>
    /// <value>A positive integer specifying the channel capacity in records. The default value is <c>1000</c>.</value>
    public int BatchChannelCapacity { get; set; } = 1000;

    /// <summary>Gets or sets the maximum number of records persisted per batch flush operation.</summary>
    /// <value>A positive integer specifying the batch size in records. The default value is <c>100</c>.</value>
    public int BatchSize { get; set; } = 100;

    /// <summary>Gets or sets the maximum duration to wait before flushing a partially filled batch.</summary>
    /// <value>The flush interval duration. The default value is <c>5</c> seconds.</value>
    public TimeSpan BatchFlushInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets the maximum allowed string length for change values and unbounded audit context fields.
    /// </summary>
    /// <value>
    /// A positive integer specifying the maximum UTF-16 character length, clamped to a maximum of <c>8192</c>.
    /// The default value is <c>4000</c> characters.
    /// </value>
    /// <remarks>
    /// Strings exceeding this length are truncated safely at UTF-16 character boundaries to prevent Large Object Heap (LOH) allocations and database column overflows.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is less than or equal to 0.</exception>
    public int MaxStringLength
    {
        get => _maxStringLength;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            _maxStringLength = Math.Min(value, 8192);
        }
    }
}
