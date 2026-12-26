// Copyright © Erickson Lopez. MIT License.

namespace EricksonLopez.Auditing;

/// <summary>Specifies the chronological sorting direction for audit record queries.</summary>
public enum AuditSortDirection : byte
{
    /// <summary>Sorts records chronologically ascending (oldest first).</summary>
    Ascending = 1,

    /// <summary>Sorts records chronologically descending (newest first).</summary>
    Descending = 2
}
