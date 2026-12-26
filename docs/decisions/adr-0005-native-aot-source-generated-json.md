# ADR-0005: Zero-Reflection Native AOT & Trimming Serialization

## Status
Accepted (Updated 2026-12-23)

## Date
2026-09-04

## Context

Cloud-native containerized applications and edge computing runtimes increasingly require fast cold start times and minimal memory footprints via .NET Native AOT compilation. Traditional JSON serializers relying on runtime reflection (`System.Reflection.Emit`) produce compiler trimming warnings and fail during Native AOT execution.

## Decision

All JSON serialization for `AuditChange` lists and metadata across core and storage adapters (PostgreSQL JSONB, SQL Server JSON, MySQL JSON, Oracle CLOB, SQLite TEXT) utilizes source-generated `JsonSerializerContext` (`AuditJsonContext`, `OutboxJsonContext`). Dynamic runtime reflection is strictly forbidden across all public and internal paths in Group A core packages.

**Scope of AOT Compatibility:**

| Package | AOT Status | Reason |
|---|:---:|---|
| `EricksonLopez.Auditing.Abstractions` | ✅ Full | Zero reflection; BCL + `M.E.DI.Abstractions` (`IsAotCompatible=true`) |
| `EricksonLopez.Auditing` (Core) | ✅ Full | Uses only AOT-safe Polly.Core and MS.Ext abstractions (`IsAotCompatible=true`) |
| `EricksonLopez.Auditing.Testing` | ✅ Full | In-memory only, no reflection (`IsAotCompatible=true`) |
| `EricksonLopez.Auditing.Outbox` | ✅ Full | Depends only on AOT-compatible Abstractions (`OutboxJsonContext`, `IsAotCompatible=true`) |
| `EricksonLopez.Auditing.OpenTelemetry` | ✅ Full | OTEL SDK is AOT-compatible (`IsAotCompatible=true`) |
| `EricksonLopez.Auditing.Analyzers` | N/A | Compile-time Roslyn analyzer, targets `netstandard2.0` |
| `EricksonLopez.Auditing.PostgreSql` | ⚠️ Partial (`EX-AOT-PARTIAL`) | Inherits `IsAotCompatible=true` from `Directory.Build.props`, but depends on `Dapper` `2.1.89` (`System.Reflection.Emit`); do **not** target `<PublishAot>true</PublishAot>` without reflection-free mapping |
| `EricksonLopez.Auditing.SqlServer` | ⚠️ Partial (`EX-AOT-PARTIAL`) | Inherits `IsAotCompatible=true` from `Directory.Build.props`, but depends on `Dapper` `2.1.89` (`System.Reflection.Emit`); do **not** target `<PublishAot>true</PublishAot>` |
| `EricksonLopez.Auditing.MySql` | ⚠️ Partial (`EX-AOT-PARTIAL`) | Inherits `IsAotCompatible=true` from `Directory.Build.props`, but depends on `Dapper` `2.1.89` (`System.Reflection.Emit`); do **not** target `<PublishAot>true</PublishAot>` |
| `EricksonLopez.Auditing.Oracle` | ⚠️ Partial (`EX-AOT-PARTIAL`) | Inherits `IsAotCompatible=true` from `Directory.Build.props`, but depends on `Dapper` `2.1.89` (`System.Reflection.Emit`); do **not** target `<PublishAot>true</PublishAot>` |
| `EricksonLopez.Auditing.Sqlite` | ⚠️ Partial (`EX-AOT-PARTIAL`) | Inherits `IsAotCompatible=true` from `Directory.Build.props`, but depends on `Dapper` `2.1.89` (`System.Reflection.Emit`); do **not** target `<PublishAot>true</PublishAot>` |
| `EricksonLopez.Auditing.Dapper` | ⚠️ Partial (`EX-AOT-PARTIAL`) | Inherits `IsAotCompatible=true` from `Directory.Build.props`, but depends on `Dapper` `2.1.89` (`System.Reflection.Emit`); do **not** target `<PublishAot>true</PublishAot>` |
| `EricksonLopez.Auditing.MongoDb` | ❌ Incompatible | MongoDB driver uses runtime reflection (`IsAotCompatible=false`, `EnableTrimAnalyzer=false`) |
| `EricksonLopez.Auditing.EntityFrameworkCore` | ❌ Incompatible | EF Core dynamic query/store setup (`IsAotCompatible=false`, `EnableTrimAnalyzer=false`) |
| `EricksonLopez.Auditing.AzureKeyVault` | ⚠️ Partial (`EX-AOT-PARTIAL`) | Inherits `IsAotCompatible=true` from `Directory.Build.props`; Azure SDK uses reflection paths |
| `EricksonLopez.Auditing.Serilog` | ⚠️ Partial (`EX-AOT-PARTIAL`) | Inherits `IsAotCompatible=true` from `Directory.Build.props`; Serilog destructuring policy inspects runtime type members |

**Note on `IsAotCompatible`:** `Directory.Build.props` sets `IsAotCompatible=true` and `EnableTrimAnalyzer=true` globally for non-Analyzer `src/` projects, while `EntityFrameworkCore` and `MongoDb` explicitly override `IsAotCompatible=false` and `EnableTrimAnalyzer=false`. The six Dapper `2.1.89` SQL stores (`PostgreSql`, `SqlServer`, `MySql`, `Oracle`, `Sqlite`, `Dapper`), `AzureKeyVault`, and `Serilog` are classified as `Partial` (`EX-AOT-PARTIAL`) because `Dapper` `2.1.89` relies on `System.Reflection.Emit` at runtime — Group A packages (`Abstractions`, `Core`, `Outbox`, `OpenTelemetry`, `Testing`) are the only packages verified for `<PublishAot>true</PublishAot>` execution. Removing `IsAotCompatible=true` from those partial packages is tracked as an explicit ADR-governed ABI/MSBuild decision (`SPEC.md` §2.D).

## Consequences

### Positive
* Group A packages (`Abstractions`, `Core`, `Outbox`, `OpenTelemetry`, `Testing`) achieve 100% Native AOT and IL trimming compatibility with zero compiler warnings (`EnableTrimAnalyzer=true`), verified by `AotSmokeTest`.
* Substantially lower cold-start latency and reduced working set memory consumption for deployments using Group A packages.
* Serialization via source-generated `AuditJsonContext` and `OutboxJsonContext` eliminates reflection at serialization boundaries.

### Negative / Trade-offs
* Dapper-based database adapter packages cannot claim `IsAotCompatible=true` until Dapper v3.x or an alternative mapping layer without `Reflection.Emit` is adopted.
* All serializable models and DTOs must be explicitly registered with source generator attributes at compile time.
* The repository badge "NativeAOT: Compatible" applies to Group A packages only, not Group B database/KMS/logging adapters.
