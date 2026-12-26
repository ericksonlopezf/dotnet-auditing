// Copyright © Erickson Lopez. MIT License.
using System;
using System.Text.Json.Serialization;

namespace EricksonLopez.Auditing;

/// <summary>Represents an operation executed by an actor on a resource.</summary>
/// <remarks>
/// Using <see langword="default"/>(<see cref="AuditAction"/>) leaves <see cref="IsValid"/> as <see langword="false"/>
/// and <see cref="ToString"/> returning an empty string; construct instances using <see cref="AuditAction(string)"/>
/// or one of the predefined static fields.
/// </remarks>
/// <param name="Code">A short code identifying the action.</param>
/// <exception cref="ArgumentException"><paramref name="Code"/> is <see langword="null"/> or white-space.</exception>
[method: JsonConstructor]
public readonly record struct AuditAction(string Code)
{
    private readonly string _code = !string.IsNullOrWhiteSpace(Code)
        ? Code
        : throw new ArgumentException("Action Code cannot be null or whitespace.", nameof(Code));

    /// <summary>Gets a short code identifying the action.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/> or white-space.</exception>
    public string Code
    {
        get => _code;
        init
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value, nameof(Code));
            _code = value;
        }
    }

    /// <summary>Gets a value indicating whether this <see cref="AuditAction"/> has a valid non-empty action code.</summary>
    public bool IsValid => !string.IsNullOrWhiteSpace(_code);

    /// <summary>Represents an action where a new resource was created.</summary>
    public static readonly AuditAction Create = new("Create");

    /// <summary>Represents an action where an existing resource was updated.</summary>
    public static readonly AuditAction Update = new("Update");

    /// <summary>Represents an action where an existing resource was deleted or soft-deleted.</summary>
    public static readonly AuditAction Delete = new("Delete");

    /// <summary>Represents an action where a resource was accessed or read.</summary>
    public static readonly AuditAction Read = new("Read");

    /// <summary>Represents an action where a resource or request was approved.</summary>
    public static readonly AuditAction Approve = new("Approve");

    /// <summary>Represents an action where a resource or request was rejected.</summary>
    public static readonly AuditAction Reject = new("Reject");

    /// <summary>Represents an action where a user authenticated into the system.</summary>
    public static readonly AuditAction Login = new("Login");

    /// <summary>Represents an action where a user explicitly ended their session.</summary>
    public static readonly AuditAction Logout = new("Logout");

    /// <summary>Represents an action where data was exported outside the system boundary.</summary>
    public static readonly AuditAction Export = new("Export");

    /// <summary>Represents an action where a file or resource was downloaded.</summary>
    public static readonly AuditAction Download = new("Download");

    /// <summary>Represents an action where a resource was sent or dispatched.</summary>
    public static readonly AuditAction Send = new("Send");

    /// <summary>Represents an action where a pending operation was cancelled.</summary>
    public static readonly AuditAction Cancel = new("Cancel");

    /// <summary>Represents an action where a resource was restored after soft-deletion.</summary>
    public static readonly AuditAction Restore = new("Restore");

    /// <summary>Represents an action where a permission or role was assigned.</summary>
    public static readonly AuditAction GrantPermission = new("GrantPermission");

    /// <summary>Represents an action where a permission or role was revoked.</summary>
    public static readonly AuditAction RevokePermission = new("RevokePermission");

    /// <summary>Represents an action where a delegated support or impersonation session started.</summary>
    public static readonly AuditAction ImpersonationStarted = new("ImpersonationStarted");

    /// <summary>Represents an action where a delegated support or impersonation session ended.</summary>
    public static readonly AuditAction ImpersonationEnded = new("ImpersonationEnded");

    /// <summary>Represents an action where emergency break-glass access was activated.</summary>
    public static readonly AuditAction BreakGlassActivated = new("BreakGlassActivated");

    /// <summary>Represents an action where root <c>GENESIS</c> system bootstrap seeding occurred.</summary>
    public static readonly AuditAction GenesisBootstrap = new("GenesisBootstrap");

    /// <summary>Represents an action where multi-factor authentication was enrolled.</summary>
    public static readonly AuditAction MfaEnrolled = new("MfaEnrolled");

    /// <summary>Represents an action where multi-factor authentication was disabled.</summary>
    public static readonly AuditAction MfaDisabled = new("MfaDisabled");

    /// <summary>Represents an action where a multi-factor authentication challenge was verified.</summary>
    public static readonly AuditAction MfaVerified = new("MfaVerified");

    /// <summary>Represents an action where an account was locked out due to security policy enforcement.</summary>
    public static readonly AuditAction AccountLockedOut = new("AccountLockedOut");

    /// <summary>Represents an action where a cryptographic key, credential, or secret was rotated.</summary>
    public static readonly AuditAction SecretRotated = new("SecretRotated");

    /// <summary>Represents an action where an authentication token, API key, or session was revoked.</summary>
    public static readonly AuditAction TokenRevoked = new("TokenRevoked");

    /// <summary>Represents an action where a principal switched active security execution planes or organizational scopes.</summary>
    public static readonly AuditAction PlaneSwitched = new("PlaneSwitched");

    /// <inheritdoc/>
    public override string ToString() => _code ?? string.Empty;
}
