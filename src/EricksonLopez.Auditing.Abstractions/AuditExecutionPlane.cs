// Copyright © Erickson Lopez. MIT License.

namespace EricksonLopez.Auditing;

/// <summary>
/// Specifies the isolated security execution plane in which an audited operation occurred.
/// </summary>
public enum AuditExecutionPlane : byte
{
    /// <summary>Specifies that no explicit execution plane classification was assigned.</summary>
    Unspecified = 0,

    /// <summary>Specifies the customer or tenant operational execution plane (<c>TENANT</c>).</summary>
    Tenant = 1,

    /// <summary>Specifies the SaaS platform operator and cross-tenant administration plane (<c>CONTROL</c>).</summary>
    Control = 2,

    /// <summary>Specifies the machine-to-machine or non-human service principal execution plane (<c>M2M</c>).</summary>
    Service = 3,

    /// <summary>Specifies the deterministic system initialization, migration, or root genesis seeding plane (<c>BOOTSTRAP</c>).</summary>
    Bootstrap = 4
}
