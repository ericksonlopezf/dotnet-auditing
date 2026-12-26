// Copyright © Erickson Lopez. MIT License.
using System;
using System.Text.Json.Serialization;

namespace EricksonLopez.Auditing;

/// <summary>
/// Represents non-repudiable delegated execution or support impersonation metadata attached to an <see cref="AuditRecord"/>.
/// </summary>
/// <param name="ImpersonatorId">The stable identifier of the real operator executing the action on behalf of the target <see cref="AuditActor"/>.</param>
/// <param name="Justification">The mandatory human-readable reason justifying the delegated or impersonated access.</param>
/// <param name="TicketReference">The optional verified support ticket or change-management reference authorizing the session.</param>
/// <param name="SessionId">The optional bounded impersonation session identifier.</param>
/// <param name="ImpersonatorType">The actor classification of the impersonating operator. Defaults to <see cref="AuditActorType.User"/>.</param>
/// <param name="ImpersonatorDisplayName">The optional human-readable display name of the impersonating operator.</param>
/// <exception cref="ArgumentException">
/// <paramref name="ImpersonatorId"/> or <paramref name="Justification"/> is <see langword="null"/> or white-space,
/// or <paramref name="TicketReference"/> or <paramref name="SessionId"/> is empty or white-space when provided.
/// </exception>
/// <exception cref="ArgumentOutOfRangeException">
/// <paramref name="ImpersonatorType"/> is not a defined <see cref="AuditActorType"/> member.
/// </exception>
[method: JsonConstructor]
public sealed record AuditImpersonation(
    string ImpersonatorId,
    string Justification,
    string? TicketReference = null,
    string? SessionId = null,
    AuditActorType ImpersonatorType = AuditActorType.User,
    string? ImpersonatorDisplayName = null)
{
    private readonly string _impersonatorId = ValidateRequired(ImpersonatorId, nameof(ImpersonatorId));
    private readonly string _justification = ValidateRequired(Justification, nameof(Justification));
    private readonly string? _ticketReference = ValidateOptional(TicketReference, nameof(TicketReference));
    private readonly string? _sessionId = ValidateOptional(SessionId, nameof(SessionId));
    private readonly AuditActorType _impersonatorType = Enum.IsDefined(ImpersonatorType)
        ? ImpersonatorType
        : throw new ArgumentOutOfRangeException(nameof(ImpersonatorType), ImpersonatorType, "ImpersonatorType must be a defined AuditActorType value.");

    /// <summary>Gets the stable identifier of the real operator executing the action on behalf of the target actor.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/> or white-space.</exception>
    public string ImpersonatorId
    {
        get => _impersonatorId;
        init => _impersonatorId = ValidateRequired(value, nameof(ImpersonatorId));
    }

    /// <summary>Gets the mandatory human-readable reason justifying the delegated or impersonated access.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/> or white-space.</exception>
    public string Justification
    {
        get => _justification;
        init => _justification = ValidateRequired(value, nameof(Justification));
    }

    /// <summary>Gets the optional verified support ticket or change-management reference authorizing the session.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is empty or white-space when non-null.</exception>
    public string? TicketReference
    {
        get => _ticketReference;
        init => _ticketReference = ValidateOptional(value, nameof(TicketReference));
    }

    /// <summary>Gets the optional bounded impersonation session identifier.</summary>
    /// <exception cref="ArgumentException"><paramref name="value"/> is empty or white-space when non-null.</exception>
    public string? SessionId
    {
        get => _sessionId;
        init => _sessionId = ValidateOptional(value, nameof(SessionId));
    }

    /// <summary>Gets the actor classification of the impersonating operator.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="value"/> is not a defined <see cref="AuditActorType"/> member.</exception>
    public AuditActorType ImpersonatorType
    {
        get => _impersonatorType;
        init
        {
            if (!Enum.IsDefined(value))
            {
                throw new ArgumentOutOfRangeException(nameof(ImpersonatorType), value, "ImpersonatorType must be a defined AuditActorType value.");
            }
            _impersonatorType = value;
        }
    }

    /// <summary>
    /// Creates a delegated support impersonation context requiring both a verified support ticket reference and an explicit justification.
    /// </summary>
    /// <param name="impersonatorId">The identifier of the platform support operator.</param>
    /// <param name="ticketReference">The verified support ticket reference authorizing access.</param>
    /// <param name="justification">The explicit operational justification for the session.</param>
    /// <param name="sessionId">The optional bounded impersonation session identifier.</param>
    /// <param name="impersonatorDisplayName">The optional display name of the support operator.</param>
    /// <returns>A validated <see cref="AuditImpersonation"/> instance.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="impersonatorId"/>, <paramref name="ticketReference"/>, or <paramref name="justification"/> is <see langword="null"/> or white-space.
    /// </exception>
    public static AuditImpersonation ForSupportSession(
        string impersonatorId,
        string ticketReference,
        string justification,
        string? sessionId = null,
        string? impersonatorDisplayName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ticketReference);
        return new AuditImpersonation(
            ImpersonatorId: impersonatorId,
            Justification: justification,
            TicketReference: ticketReference,
            SessionId: sessionId,
            ImpersonatorType: AuditActorType.User,
            ImpersonatorDisplayName: impersonatorDisplayName);
    }

    /// <summary>
    /// Validates that the impersonation context satisfies security ceiling and anti-self-impersonation invariants for the target actor.
    /// </summary>
    /// <param name="targetActor">The impersonated target actor.</param>
    /// <param name="targetClassification">The security classification of the target account or operation.</param>
    /// <exception cref="ArgumentNullException"><paramref name="targetActor"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Self-impersonation is attempted, the target is an unauthenticated/system actor, or the target holds <see cref="AuditSecurityClassification.BreakGlass"/> or <see cref="AuditSecurityClassification.Genesis"/> classification.
    /// </exception>
    public void ValidateTarget(
        AuditActor targetActor,
        AuditSecurityClassification targetClassification = AuditSecurityClassification.Standard)
    {
        ArgumentNullException.ThrowIfNull(targetActor);

        if (string.Equals(targetActor.Id.Trim(), _impersonatorId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Self-impersonation is prohibited: ImpersonatorId cannot equal the target Actor.Id.");
        }

        if (targetActor.Type is AuditActorType.Anonymous or AuditActorType.SystemProcess)
        {
            throw new InvalidOperationException($"Delegated impersonation cannot target an actor of type '{targetActor.Type}'.");
        }

        if (targetClassification is AuditSecurityClassification.BreakGlass or AuditSecurityClassification.Genesis)
        {
            throw new InvalidOperationException($"Privileged target ceiling violation: accounts classified as '{targetClassification}' cannot be impersonated.");
        }
    }

    private static string ValidateRequired(string value, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        return value.Trim();
    }

    private static string? ValidateOptional(string? value, string paramName)
    {
        if (value is null)
        {
            return null;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(value, paramName);
        return value.Trim();
    }
}
