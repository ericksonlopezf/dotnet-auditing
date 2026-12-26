# Migration Guide: v2.0.0 to v3.0.0

Comprehensive upgrade instructions, breaking-change remediation, and database schema migration steps from **EricksonLopez.Auditing v2.0.0** (published NuGet baseline `50eca29`) to **v3.0.0** (`2026-12-26`).

---

## 1. Summary of Breaking Changes (`ApiCompat`, Schema & Behavioral)

| ID | Component | Change | Action Required |
| :--- | :--- | :--- | :--- |
| **BC-016** | Target Framework Baseline | All 12 published runtime and testing packages now target pure `.NET 10 LTS` (`net10.0`), retiring `net8.0` and `net9.0`; `EricksonLopez.Auditing.Analyzers` targets `netstandard2.0`. | Upgrade consuming projects to `net10.0` before adopting `3.0.0`. |
| **BC-017** | `IAuditStore`, `IAuditRecordWriter`, `IAuditRecordReader` | Segregated `IAuditStore` methods (`AppendAsync`, `AppendBatchAsync`, `QueryAsync`, `StreamAsync`) onto `IAuditRecordWriter` and `IAuditRecordReader` (`IAuditStore : IAuditRecordWriter, IAuditRecordReader`). | Recompile callers against `3.0.0` and inject `IAuditRecordWriter` or `IAuditRecordReader` for segregated consumers. |
| **BC-018** | `AuditQueryResult`, `AuditContext` | `ApiCompat CP0002`: `AuditQueryResult` positional record expanded to 4 parameters (`long? TotalCount = null`); `AuditContext` 9-parameter `Deconstruct` adds `out Metadata`. | Recompile consumers against `3.0.0` and update 3-element `AuditQueryResult` / 8-element `AuditContext` deconstructions. |
| **BC-019** | `DapperAuditStore` | `ApiCompat CP0002`: 1-parameter `.ctor(DapperAuditStoreOptions)` replaced by `.ctor(DapperAuditStoreOptions, IAuditSensitivityPipeline? = null)`. | Recompile pre-compiled assemblies referencing `DapperAuditStore` against `3.0.0`. |
| **BC-020** | `EricksonLopez.Auditing.EntityFrameworkCore` | Upgraded `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational` dependencies from `9.0.2` to `10.0.16`. | Upgrade host EF Core packages to `10.0.16+` before adopting `3.0.0`. |
| **BC-021** | Relational & EF Core Schema (`IncludeExtendedSecurityColumns`) | `IncludeExtendedSecurityColumns` defaults to `true` across all 6 relational providers (`PostgreSql`, `SqlServer`, `MySql`, `Oracle`, `Sqlite`, `Dapper`), and `AuditRecordEntity` maps 11 new security-plane columns. | Apply `002_security_plane_and_impersonation.sql` on existing `2.0.0` databases or set `IncludeExtendedSecurityColumns = false` during rolling upgrades. |
| **BC-022** | `HmacAuditIntegrityService`, `SensitivityAuditStoreDecorator` | Canonical HMAC-SHA256 payload appends `sec1#` (for extended security plane/impersonation) and `key1#` (for `KeyId`) after pre-HMAC sanitization. | Ensure all nodes run `3.0.0` and run `SensitivityAuditStoreDecorator` before `IntegrityAuditStoreDecorator` (automatic with `AddAuditing()`). |
| **BC-023** | `EricksonLopez.Auditing.SqlServer` (`001_initial_schema.sql`) | Fail-closed RLS predicate `[audit].[fn_AuditTenantSecurityPredicate]` removes `OR SESSION_CONTEXT(N'TenantId') IS NULL` fallback. | Query via `SqlServerAuditStore` or call `EXEC sp_set_session_context @key = N'TenantId', @value = ...` on direct SQL connections. |
| **BC-024** | `AuditConfiguration.FailClosedOnImpersonation`, `ResilientAuditStoreDecorator` | `FailClosedOnImpersonation` defaults to `true`; impersonation, `Bootstrap` plane, `BreakGlass`, and `Genesis` records bypass buffering and always propagate exceptions. | Handle exceptions around privileged/impersonated operations or set `FailClosedOnImpersonation = false` explicitly if deferred fallback is desired. |
| **BC-025** | `AuditConfiguration.SanitizeContextMetadata`, `AuditSensitivityPipeline` | `SanitizeContextMetadata` defaults to `true`, redacting sensitive keys in `AuditContext.Metadata` with `"[REDACTED]"` and stripping `\r`/`\n` in context headers. | Disable `SanitizeContextMetadata = false` only if raw unredacted context metadata keys are explicitly required. |

---

## 2. Code Migration Examples

### 2.1 Segregated Write vs Read Contracts (`BC-017`)

```csharp
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;

// Before (v2.0.0)
public sealed class LegacyAuditWriter(IAuditStore store)
{
    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct) => store.AppendAsync(record, ct);
}

// After (v3.0.0) — depend on IAuditRecordWriter for write-only flows (e.g., OutboxAuditStore)
public sealed class SegregatedAuditWriter(IAuditRecordWriter writer)
{
    public ValueTask WriteAsync(AuditRecord record, CancellationToken ct) => writer.AppendAsync(record, ct);
}
```

### 2.2 `AuditQueryResult` 4-Element Deconstruction (`BC-018`)

```csharp
using System.Threading;
using EricksonLopez.Auditing;

// Before (v2.0.0)
var (records, nextToken, hasMore) = await store.QueryAsync(query, ct);

// After (v3.0.0)
var (records, nextToken, hasMore, totalCount) = await store.QueryAsync(query, ct);
```

### 2.3 Rolling Database Upgrade Compatibility (`BC-021`)

```csharp
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.PostgreSql;
using Microsoft.Extensions.DependencyInjection;

services.AddAuditing()
    .UsePostgreSql(opts =>
    {
        opts.ConnectionFactory = () => new Npgsql.NpgsqlConnection(connectionString);
        // Set to false temporarily if deploying v3.0.0 binaries before running 002_security_plane_and_impersonation.sql
        opts.IncludeExtendedSecurityColumns = false;
    });
```

### 2.4 High-Throughput PostgreSQL `UNNEST` Batching (`ADR-051`)

`PostgreSqlAuditStore.AppendBatchAsync` delegates to `PostgreSqlAuditLogWriter` (registered via `UsePostgreSql(...)`), sending a single typed PostgreSQL `UNNEST` statement (`@ChangesJsons::jsonb[]`, `@MetadataJsons::jsonb[]`) instead of row-by-row commands while preserving transaction-scoped RLS (`set_config(..., true)`).

---

## 3. Database Schema Migration (`v2.0.0` to `v3.0.0`)

1. **Fresh deployments**: Execute only `001_initial_schema.sql` for your database provider (`PostgreSql`, `SqlServer`, `Sqlite`, `MySql`, `Oracle`).
2. **Existing `v2.0.0` deployments**: Execute `002_security_plane_and_impersonation.sql` once per database schema before persisting `ExecutionPlane`, `SecurityClassification`, `Impersonation`, `OrganizationId`, `KeyId`, or `Metadata`. If deploying application binaries ahead of DDL migrations, set `IncludeExtendedSecurityColumns = false` on `*AuditStoreOptions` until the migration completes.

---

## 4. Adoption Checklist

```text
[ ] Target net10.0 in all consuming projects (and EF Core 10.0.x if using EntityFrameworkCore adapter)
[ ] Upgrade published EricksonLopez.Auditing* NuGet packages to 3.0.0
[ ] Adopt debuting 3.0.0 packages if needed: Analyzers, AzureKeyVault, Outbox, Serilog
[ ] Recompile all referencing assemblies and update AuditQueryResult / AuditContext deconstructions
[ ] Apply 002_security_plane_and_impersonation.sql on existing v2.0.0 relational databases
[ ] Verify SQL Server direct queries set SESSION_CONTEXT(N'TenantId') via sp_set_session_context
[ ] Execute full test suite: dotnet test -c Release
```
