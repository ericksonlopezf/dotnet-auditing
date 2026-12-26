// Copyright © Erickson Lopez. MIT License.
using System.Collections.Generic;
using System.Text.Json.Serialization;
using EricksonLopez.Auditing;

namespace EricksonLopez.Auditing.Outbox;

/// <summary>Source-generated JSON context for AOT compliance in Outbox serialization.</summary>
[JsonSerializable(typeof(AuditRecord))]
[JsonSerializable(typeof(IReadOnlyList<AuditRecord>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(System.Collections.Immutable.ImmutableDictionary<string, string>))]
internal sealed partial class OutboxJsonContext : JsonSerializerContext
{
}
