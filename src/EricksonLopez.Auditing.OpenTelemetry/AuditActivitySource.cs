// Copyright © Erickson Lopez. MIT License.
using System.Diagnostics;

namespace EricksonLopez.Auditing.OpenTelemetry;

/// <summary>Provides the OpenTelemetry activity source and semantic tag conventions for auditing operations.</summary>
public static class AuditActivitySource
{
    /// <summary>Gets the canonical activity source name for auditing telemetry.</summary>
    public const string ActivitySourceName = "EricksonLopez.Auditing";

    /// <summary>Gets the <see cref="ActivitySource"/> instance for creating audit telemetry spans.</summary>
    public static readonly ActivitySource Source = new(ActivitySourceName, "3.1.0");

    /// <summary>Defines semantic attribute names following OpenTelemetry conventions for audit spans.</summary>
    public static class Tags
    {
        /// <summary>Specifies the semantic attribute name for tenant identifiers.</summary>
        public const string TenantId = "audit.tenant_id";

        /// <summary>Specifies the semantic attribute name for action codes.</summary>
        public const string ActionCode = "audit.action_code";

        /// <summary>Specifies the semantic attribute name for resource types.</summary>
        public const string ResourceType = "audit.resource_type";

        /// <summary>Specifies the semantic attribute name for resource identifiers.</summary>
        public const string ResourceId = "audit.resource_id";

        /// <summary>Specifies the semantic attribute name for actor identifiers.</summary>
        public const string ActorId = "audit.actor_id";

        /// <summary>Specifies the semantic attribute name for actor type classifications.</summary>
        public const string ActorType = "audit.actor_type";

        /// <summary>Specifies the semantic attribute name for audit outcome statuses.</summary>
        public const string Outcome = "audit.outcome";

        /// <summary>Specifies the semantic attribute name for unique audit record identifiers.</summary>
        public const string RecordId = "audit.record_id";

        /// <summary>Specifies the semantic attribute name for security execution planes (<c>CONTROL</c>, <c>TENANT</c>, <c>M2M</c>, <c>BOOTSTRAP</c>).</summary>
        public const string ExecutionPlane = "audit.execution_plane";

        /// <summary>Specifies the semantic attribute name for sub-tenant organization or company identifiers.</summary>
        public const string OrganizationId = "audit.organization_id";

        /// <summary>Specifies the semantic attribute name for security criticality classifications (<c>Genesis</c>, <c>BreakGlass</c>, etc.).</summary>
        public const string SecurityClassification = "audit.security_classification";

        /// <summary>Specifies the semantic attribute name for delegated support or impersonating operator identifiers.</summary>
        public const string ImpersonatorId = "audit.impersonator_id";

        /// <summary>Specifies the semantic attribute name for verified support ticket references during impersonation.</summary>
        public const string ImpersonationTicket = "audit.impersonation.ticket";

        /// <summary>Specifies the semantic attribute name for bounded impersonation session identifiers.</summary>
        public const string ImpersonationSessionId = "audit.impersonation.session_id";
    }
}
