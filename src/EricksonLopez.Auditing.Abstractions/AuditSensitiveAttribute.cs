// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing;

/// <summary>
/// Indicates that a property, field, or parameter contains sensitive credentials, tokens, or PII that must be redacted from audit change values and diagnostic payloads.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter, AllowMultiple = false, Inherited = true)]
public sealed class AuditSensitiveAttribute : Attribute
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AuditSensitiveAttribute"/> class.
    /// </summary>
    /// <param name="classification">An optional non-sensitive label classifying the protected datum (for example, <c>Credential</c>, <c>MfaSecret</c>, or <c>Pii</c>).</param>
    public AuditSensitiveAttribute(string? classification = null)
    {
        Classification = classification;
    }

    /// <summary>
    /// Gets the optional classification label describing the category of sensitive data.
    /// </summary>
    public string? Classification { get; }
}
