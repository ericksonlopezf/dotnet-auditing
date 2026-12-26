// Copyright © Erickson Lopez. MIT License.

namespace EricksonLopez.Auditing;

/// <summary>
/// Specifies the operational severity level of an emitted <see cref="AuditSecurityAlert"/>.
/// </summary>
public enum AuditSecuritySeverity : byte
{
    /// <summary>Specifies an informational security notification.</summary>
    Informational = 0,

    /// <summary>Specifies an elevated security warning such as a denied sensitive action or delegated support session.</summary>
    Warning = 1,

    /// <summary>Specifies a high-severity security alert such as bootstrap plane modification or emergency access.</summary>
    High = 2,

    /// <summary>Specifies a critical security alert such as root <c>GENESIS</c> or <c>BreakGlass</c> principal activity.</summary>
    Critical = 3
}
