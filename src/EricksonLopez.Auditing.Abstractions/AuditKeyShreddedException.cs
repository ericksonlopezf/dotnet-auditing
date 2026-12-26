// Copyright © Erickson Lopez. MIT License.
using System.Security.Cryptography;

namespace EricksonLopez.Auditing;

/// <summary>
/// Exception thrown when an operation attempts to access a subject cryptographic key
/// that has been permanently destroyed via GDPR Art. 17 crypto-shredding.
/// </summary>
public sealed class AuditKeyShreddedException : CryptographicException
{
    /// <summary>Initializes a new instance of the <see cref="AuditKeyShreddedException"/> class.</summary>
    /// <param name="subjectId">The subject identifier whose cryptographic key was shredded.</param>
    public AuditKeyShreddedException(string subjectId)
        : base($"The encryption key for subject '{subjectId}' has been permanently shredded (GDPR Art. 17).")
    {
        SubjectId = subjectId;
    }

    /// <summary>Initializes a new instance of the <see cref="AuditKeyShreddedException"/> class with a custom message.</summary>
    /// <param name="subjectId">The subject identifier whose cryptographic key was shredded.</param>
    /// <param name="message">The exception message.</param>
    public AuditKeyShreddedException(string subjectId, string message)
        : base(message)
    {
        SubjectId = subjectId;
    }

    /// <summary>Gets the identifier of the subject whose cryptographic key was shredded.</summary>
    public string SubjectId { get; }
}
