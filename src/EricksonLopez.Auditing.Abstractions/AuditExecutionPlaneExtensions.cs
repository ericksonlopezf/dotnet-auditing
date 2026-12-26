// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides wire-format serialization and parsing helpers for <see cref="AuditExecutionPlane"/>.
/// </summary>
public static class AuditExecutionPlaneExtensions
{
    /// <summary>
    /// Converts the specified <see cref="AuditExecutionPlane"/> to its canonical uppercase wire code.
    /// </summary>
    /// <param name="plane">The execution plane value to convert.</param>
    /// <returns>The canonical wire code (<c>UNSPECIFIED</c>, <c>TENANT</c>, <c>CONTROL</c>, <c>M2M</c>, or <c>BOOTSTRAP</c>).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="plane"/> is not a defined <see cref="AuditExecutionPlane"/> value.</exception>
    public static string ToWireCode(this AuditExecutionPlane plane) => plane switch
    {
        AuditExecutionPlane.Unspecified => "UNSPECIFIED",
        AuditExecutionPlane.Tenant => "TENANT",
        AuditExecutionPlane.Control => "CONTROL",
        AuditExecutionPlane.Service => "M2M",
        AuditExecutionPlane.Bootstrap => "BOOTSTRAP",
        _ => throw new ArgumentOutOfRangeException(nameof(plane), plane, "Unsupported audit execution plane.")
    };

    /// <summary>
    /// Attempts to parse a wire code string into an <see cref="AuditExecutionPlane"/> value.
    /// </summary>
    /// <param name="raw">The raw wire code string to parse.</param>
    /// <param name="plane">When this method returns, contains the parsed <see cref="AuditExecutionPlane"/> if parsing succeeded; otherwise, <see cref="AuditExecutionPlane.Unspecified"/>.</param>
    /// <returns><see langword="true"/> if <paramref name="raw"/> was successfully parsed; otherwise, <see langword="false"/>.</returns>
    public static bool TryParseWireCode(string? raw, out AuditExecutionPlane plane)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            plane = AuditExecutionPlane.Unspecified;
            return false;
        }

        if (string.Equals(raw, "TENANT", StringComparison.OrdinalIgnoreCase))
        {
            plane = AuditExecutionPlane.Tenant;
            return true;
        }

        if (string.Equals(raw, "CONTROL", StringComparison.OrdinalIgnoreCase))
        {
            plane = AuditExecutionPlane.Control;
            return true;
        }

        if (string.Equals(raw, "M2M", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "SERVICE", StringComparison.OrdinalIgnoreCase))
        {
            plane = AuditExecutionPlane.Service;
            return true;
        }

        if (string.Equals(raw, "BOOTSTRAP", StringComparison.OrdinalIgnoreCase))
        {
            plane = AuditExecutionPlane.Bootstrap;
            return true;
        }

        if (string.Equals(raw, "UNSPECIFIED", StringComparison.OrdinalIgnoreCase))
        {
            plane = AuditExecutionPlane.Unspecified;
            return true;
        }

        plane = AuditExecutionPlane.Unspecified;
        return false;
    }
}
