// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing.PostgreSql;

internal sealed class SubjectEncryptionKeyRow
{
    public string TenantId { get; init; } = string.Empty;

    public string SubjectId { get; init; } = string.Empty;

    public byte[]? WrappedDek { get; init; }

    public string KmsKeyUri { get; init; } = string.Empty;

    public int KeyVersion { get; init; }

    public bool IsShredded { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? ShreddedAt { get; init; }
}
