// Copyright © Erickson Lopez. MIT License.

namespace EricksonLopez.Auditing;

/// <summary>
/// Specifies which principal identifier is stamped onto entity audit columns (<c>CreatedBy</c>, <c>UpdatedBy</c>, <c>DeletedBy</c>) during delegated impersonation.
/// </summary>
public enum EntityAuditActorResolution : byte
{
    /// <summary>
    /// Stamps the real physical operator identifier (<c>ImpersonatorId ?? ActorId</c>) for non-repudiable attribution.
    /// </summary>
    EffectiveOperator = 0,

    /// <summary>
    /// Stamps the subject or impersonated target principal identifier (<c>ActorId</c>).
    /// </summary>
    SubjectActor = 1
}
