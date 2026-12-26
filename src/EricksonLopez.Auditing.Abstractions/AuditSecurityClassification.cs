// Copyright © Erickson Lopez. MIT License.

namespace EricksonLopez.Auditing;

/// <summary>
/// Specifies the security criticality and privilege tier of an audited event or principal.
/// </summary>
public enum AuditSecurityClassification : byte
{
    /// <summary>Specifies a routine operational business or data mutation event.</summary>
    Standard = 0,

    /// <summary>Specifies a security-sensitive operation such as authentication, MFA, credential lifecycle, or permission change.</summary>
    SecuritySensitive = 1,

    /// <summary>Specifies a privileged platform control-plane or delegated support administration event.</summary>
    PrivilegedControl = 2,

    /// <summary>Specifies an emergency break-glass access event requiring non-droppable persistence and immediate security review.</summary>
    BreakGlass = 3,

    /// <summary>Specifies an operation involving the root <c>GENESIS</c> identity requiring mandatory fail-closed persistence and critical security alerting.</summary>
    Genesis = 4
}
