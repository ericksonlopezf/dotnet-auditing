// Copyright © Erickson Lopez. MIT License.
namespace EricksonLopez.Auditing.Tests;

/// <summary>
/// Sample record mixing public operational fields with <see cref="AuditSensitiveAttribute"/>, <see cref="NotLoggedAttribute"/>, and credential field names.
/// </summary>
public sealed record SampleSensitiveLogRecord(
    string OrderNumber,
    [property: AuditSensitive] string ApprovalSecretPin,
    [property: NotLogged] string RecoveryCode,
    string PasswordHash);
