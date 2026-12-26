// Copyright © Erickson Lopez. MIT License.
namespace EricksonLopez.Auditing;

/// <summary>
/// Provides deterministic comparison of original and current property values to detect auditable mutations.
/// </summary>
public static class AuditFieldComparer
{
    /// <summary>
    /// Determines whether the original and current values of an audited field differ.
    /// </summary>
    /// <param name="originalValue">The value prior to mutation.</param>
    /// <param name="currentValue">The value after mutation.</param>
    /// <returns><see langword="true"/> if the values differ and should be recorded in the audit trail; otherwise, <see langword="false"/>.</returns>
    public static bool AreDifferent(object? originalValue, object? currentValue)
    {
        if (originalValue is null && currentValue is null)
        {
            return false;
        }

        if (originalValue is null || currentValue is null)
        {
            return true;
        }

        return !originalValue.Equals(currentValue);
    }
}
