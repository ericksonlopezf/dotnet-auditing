// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using EricksonLopez.Auditing;

namespace EricksonLopez.Auditing.Tests.Common;

[ExcludeFromCodeCoverage]
internal static class FakeDbDataReaderFactory
{
    public static readonly string[] StandardColumns = new[]
    {
        "Id", "OccurredAt", "TenantId", "Source", "ActorType", "ActorId", "ActorName",
        "ActionCode", "ResourceType", "ResourceId", "AggregateType", "AggregateId",
        "Outcome", "ErrorCode", "CorrelationId", "CausationId", "RequestId", "IpAddress", "UserAgent",
        "ChangesJson", "IntegrityHash", "PreviousHash"
    };

    public static readonly string[] OracleColumns = new[]
    {
        "ID", "OCCURRED_AT", "TENANT_ID", "SOURCE", "ACTOR_TYPE", "ACTOR_ID", "ACTOR_NAME",
        "ACTION_CODE", "RESOURCE_TYPE", "RESOURCE_ID", "AGGREGATE_TYPE", "AGGREGATE_ID",
        "OUTCOME", "ERROR_CODE", "CORRELATION_ID", "CAUSATION_ID", "REQUEST_ID", "IP_ADDRESS", "USER_AGENT",
        "CHANGES_JSON", "INTEGRITY_HASH", "PREVIOUS_HASH"
    };

    public static readonly string[] ExtendedStandardColumns = new[]
    {
        "Id", "OccurredAt", "TenantId", "Source", "ActorType", "ActorId", "ActorName",
        "ActionCode", "ResourceType", "ResourceId", "AggregateType", "AggregateId",
        "Outcome", "ErrorCode", "CorrelationId", "CausationId", "RequestId", "IpAddress", "UserAgent",
        "IdempotencyKey", "KeyId",
        "ExecutionPlane", "OrganizationId", "SecurityClassification",
        "ImpersonatorType", "ImpersonatorId", "ImpersonatorName",
        "ImpersonationJustification", "ImpersonationTicket", "ImpersonationSessionId",
        "MetadataJson", "ChangesJson", "IntegrityHash", "PreviousHash"
    };

    public static readonly string[] ExtendedOracleColumns = new[]
    {
        "ID", "OCCURRED_AT", "TENANT_ID", "SOURCE", "ACTOR_TYPE", "ACTOR_ID", "ACTOR_NAME",
        "ACTION_CODE", "RESOURCE_TYPE", "RESOURCE_ID", "AGGREGATE_TYPE", "AGGREGATE_ID",
        "OUTCOME", "ERROR_CODE", "CORRELATION_ID", "CAUSATION_ID", "REQUEST_ID", "IP_ADDRESS", "USER_AGENT",
        "IDEMPOTENCY_KEY", "KEY_ID",
        "EXECUTION_PLANE", "ORGANIZATION_ID", "SECURITY_CLASSIFICATION",
        "IMPERSONATOR_TYPE", "IMPERSONATOR_ID", "IMPERSONATOR_NAME",
        "IMPERSONATION_JUSTIFICATION", "IMPERSONATION_TICKET", "IMPERSONATION_SESSION_ID",
        "METADATA_JSON", "CHANGES_JSON", "INTEGRITY_HASH", "PREVIOUS_HASH"
    };

    public static FakeDbDataReader Create(params AuditRecord[] records) => Create((IEnumerable<AuditRecord>)records);

    public static FakeDbDataReader Create(IEnumerable<AuditRecord> records, bool isStringId = false, bool isStringDate = false)
    {
        var rows = new List<object?[]>();
        foreach (var r in records)
        {
            object idVal = isStringId ? r.Id.ToString("D") : r.Id;
            object dateVal = isStringDate ? r.OccurredAt.ToUniversalTime().ToString("O") : r.OccurredAt.UtcDateTime;
            string? changesJson = SerializeChanges(r.Changes);
            string? metadataJson = SerializeMetadata(r.Context.Metadata);

            rows.Add(new object?[]
            {
                idVal,
                dateVal,
                r.Context.TenantId.Value,
                r.Context.Source,
                (byte)r.Actor.Type,
                r.Actor.Id,
                r.Actor.DisplayName,
                r.Action.Code,
                r.Resource.Type,
                r.Resource.Id,
                r.Resource.AggregateType,
                r.Resource.AggregateId,
                (byte)r.Outcome,
                r.ErrorCode,
                r.Context.CorrelationId,
                r.Context.CausationId,
                r.Context.RequestId,
                r.Context.IpAddress,
                r.Context.UserAgent,
                r.Context.IdempotencyKey,
                r.KeyId,
                (byte)r.Context.ExecutionPlane,
                r.Context.OrganizationId,
                (byte)r.SecurityClassification,
                r.Impersonation is { } imp ? (byte?)imp.ImpersonatorType : null,
                r.Impersonation?.ImpersonatorId,
                r.Impersonation?.ImpersonatorDisplayName,
                r.Impersonation?.Justification,
                r.Impersonation?.TicketReference,
                r.Impersonation?.SessionId,
                metadataJson,
                changesJson,
                r.IntegrityHash,
                r.PreviousHash
            });
        }
        return new FakeDbDataReader(ExtendedStandardColumns, rows);
    }

    public static FakeDbDataReader CreateOracle(params AuditRecord[] records) => CreateOracle((IEnumerable<AuditRecord>)records);

    public static FakeDbDataReader CreateOracle(IEnumerable<AuditRecord> records)
    {
        var rows = new List<object?[]>();
        foreach (var r in records)
        {
            string? changesJson = SerializeChanges(r.Changes);
            string? metadataJson = SerializeMetadata(r.Context.Metadata);

            rows.Add(new object?[]
            {
                r.Id.ToString("D"),
                r.OccurredAt.UtcDateTime,
                r.Context.TenantId.Value,
                r.Context.Source,
                (byte)r.Actor.Type,
                r.Actor.Id,
                r.Actor.DisplayName,
                r.Action.Code,
                r.Resource.Type,
                r.Resource.Id,
                r.Resource.AggregateType,
                r.Resource.AggregateId,
                (byte)r.Outcome,
                r.ErrorCode,
                r.Context.CorrelationId,
                r.Context.CausationId,
                r.Context.RequestId,
                r.Context.IpAddress,
                r.Context.UserAgent,
                r.Context.IdempotencyKey,
                r.KeyId,
                (byte)r.Context.ExecutionPlane,
                r.Context.OrganizationId,
                (byte)r.SecurityClassification,
                r.Impersonation is { } imp ? (byte?)imp.ImpersonatorType : null,
                r.Impersonation?.ImpersonatorId,
                r.Impersonation?.ImpersonatorDisplayName,
                r.Impersonation?.Justification,
                r.Impersonation?.TicketReference,
                r.Impersonation?.SessionId,
                metadataJson,
                changesJson,
                r.IntegrityHash,
                r.PreviousHash
            });
        }
        return new FakeDbDataReader(ExtendedOracleColumns, rows);
    }

    public static FakeDbDataReader CreateRaw(string[] columns, List<object?[]> rows)
    {
        return new FakeDbDataReader(columns, rows);
    }

    public static FakeDbDataReader CreateWithRawChanges(AuditRecord record, string? rawChangesJson, bool isStringId = false, bool isStringDate = false, bool isOracle = false)
    {
        object idVal = isStringId ? record.Id.ToString("D") : record.Id;
        object dateVal = isStringDate ? record.OccurredAt.ToString("O") : (isOracle ? (object)record.OccurredAt : record.OccurredAt.UtcDateTime);
        var row = new object?[]
        {
            idVal,
            dateVal,
            record.Context.TenantId,
            record.Context.Source,
            (byte)record.Actor.Type,
            record.Actor.Id,
            record.Actor.DisplayName,
            record.Action.Code,
            record.Resource.Type,
            record.Resource.Id,
            record.Resource.AggregateType,
            record.Resource.AggregateId,
            (byte)record.Outcome,
            record.ErrorCode,
            record.Context.CorrelationId,
            record.Context.CausationId,
            record.Context.RequestId,
            record.Context.IpAddress,
            record.Context.UserAgent,
            rawChangesJson,
            record.IntegrityHash,
            record.PreviousHash
        };
        return new FakeDbDataReader(isOracle ? OracleColumns : StandardColumns, new List<object?[]> { row });
    }

    private static string? SerializeChanges(IReadOnlyList<AuditChange>? changes)
    {
        if (changes == null || changes.Count == 0) return null;

        var dtos = new List<FakeChangeDto>(changes.Count);
        foreach (var c in changes)
        {
            dtos.Add(new FakeChangeDto(c.Field, c.OldValue, c.NewValue, c.IsRedacted));
        }
        return JsonSerializer.Serialize(dtos, FakeDbJsonContext.Default.ListFakeChangeDto);
    }

    private static string? SerializeMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata == null || metadata.Count == 0) return null;

        var dict = new Dictionary<string, string>(metadata.Count, StringComparer.Ordinal);
        foreach (var kvp in metadata)
        {
            dict[kvp.Key] = kvp.Value;
        }
        return JsonSerializer.Serialize(dict, FakeDbJsonContext.Default.DictionaryStringString);
    }
}



