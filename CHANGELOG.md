# Changelog

All notable changes to the `EricksonLopez.Auditing` ecosystem will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [3.0.0] - 2026-12-26

### Breaking Changes

- **BC-016: Pure `.NET 10 LTS` (`net10.0`) Target Framework Baseline (Removal of `net8.0` and `net9.0`)**
  - **Component**: `src/EricksonLopez.Auditing.Abstractions/EricksonLopez.Auditing.Abstractions.csproj` (`src/EricksonLopez.Auditing.Abstractions/EricksonLopez.Auditing.Abstractions.csproj:1-15`) and all 11 sibling runtime/testing packages (`EricksonLopez.Auditing.Analyzers` targets `netstandard2.0`)
  - **Previous State**: All 12 published `2.0.0` packages multi-targeted `net8.0;net9.0;net10.0`.
  - **Current State**: All runtime, adapter, observability, and testing packages target `net10.0` exclusively (`LangVersion=14.0`, `AnalysisLevel=10.0-recommended`, `System.Threading.Lock`, `Convert.ToHexStringLower`, BCL `Guid.CreateVersion7`); `net8.0` and `net9.0` TFMs are removed.
  - **Impact**: Consuming applications targeting `net8.0` or `net9.0` fail NuGet restore (`NU1202`) when upgrading to `3.0.0`.
  - **Migration**: Upgrade consuming projects to `<TargetFramework>net10.0</TargetFramework>` before adopting `3.0.0` (see [`docs/migration-v3.md`](docs/migration-v3.md)).
    ```xml
    <!-- Before -->
    <TargetFrameworks>net8.0;net9.0;net10.0</TargetFrameworks>

    <!-- After -->
    <TargetFramework>net10.0</TargetFramework>
    ```

- **BC-017: `IAuditStore` Segregated into `IAuditRecordWriter` and `IAuditRecordReader` (`MissingMethodException` / `CS0539`)**
  - **Component**: `IAuditStore`, `IAuditRecordWriter`, `IAuditRecordReader` (`src/EricksonLopez.Auditing.Abstractions/IAuditStore.cs:1-7`)
  - **Previous State**: `IAuditStore` declared `AppendAsync`, `AppendBatchAsync`, `QueryAsync`, and `StreamAsync` directly on the `IAuditStore` interface.
  - **Current State**: `AppendAsync` and `AppendBatchAsync` moved to `IAuditRecordWriter`, and `QueryAsync` and `StreamAsync` moved to `IAuditRecordReader`, with `public interface IAuditStore : IAuditRecordWriter, IAuditRecordReader`.
  - **Impact**: Pre-compiled `2.0.0` assemblies invoking `IAuditStore` members via `callvirt IAuditStore::*` throw `MissingMethodException`, and explicit interface implementations (`ValueTask IAuditStore.AppendAsync(...)`) fail compilation (`CS0539`).
  - **Migration**: Recompile consumers against `3.0.0`, replace explicit `IAuditStore.*` interface implementations with `IAuditRecordWriter.*` / `IAuditRecordReader.*`, and inject `IAuditRecordWriter` for write-only consumers (such as `OutboxAuditStore`).
    ```csharp
    // Before: Explicit IAuditStore interface implementation or direct v2.0.0 binary call
    using System.Threading;
    using System.Threading.Tasks;
    using EricksonLopez.Auditing;
    public sealed class CustomStore : IAuditStore
    {
        ValueTask IAuditStore.AppendAsync(AuditRecord record, CancellationToken ct) => ValueTask.CompletedTask;
    }

    // After: Implement segregated IAuditRecordWriter / IAuditRecordReader contracts
    using System.Threading;
    using System.Threading.Tasks;
    using EricksonLopez.Auditing;
    public sealed class CustomWriter(IAuditRecordWriter writer)
    {
        public ValueTask WriteAsync(AuditRecord record, CancellationToken ct) => writer.AppendAsync(record, ct);
    }
    ```

- **BC-018: `AuditQueryResult` and `AuditContext` Positional Record Expansions (`CP0002` Binary ABI & Deconstruction Break)**
  - **Component**: `AuditQueryResult` (`src/EricksonLopez.Auditing.Abstractions/AuditQueryResult.cs:12-16`) and `AuditContext` (`src/EricksonLopez.Auditing.Abstractions/AuditContext.cs:23-69`)
  - **Previous State**: `AuditQueryResult` exposed a 3-parameter positional constructor and 3-element `Deconstruct`; `AuditContext` exposed an 8-parameter `Deconstruct`.
  - **Current State**: `AuditQueryResult` replaced its 3-parameter constructor and `Deconstruct` with 4-parameter signatures adding `long? TotalCount = null`; `AuditContext` replaced its 8-parameter `Deconstruct` with a 9-parameter `Deconstruct` adding `out IReadOnlyDictionary<string, string>? Metadata`.
  - **Impact**: Pre-compiled `2.0.0` binaries calling `AuditQueryResult..ctor(3)` or `Deconstruct(3/8)` throw `MissingMethodException`, and positional deconstructions fail compilation (`CS8132`).
  - **Migration**: Recompile consumers against `3.0.0` and update 3-element `AuditQueryResult` and 8-element `AuditContext` deconstructions.
    ```csharp
    // Before
    using EricksonLopez.Auditing;
    var (records, nextToken, hasMore) = await store.QueryAsync(query, ct);

    // After
    using EricksonLopez.Auditing;
    var (records, nextToken, hasMore, totalCount) = await store.QueryAsync(query, ct);
    ```

- **BC-019: `DapperAuditStore` Binary Constructor Signature Expansion (`CP0002`)**
  - **Component**: `DapperAuditStore` (`src/EricksonLopez.Auditing.Dapper/DapperAuditStore.cs:26-33`)
  - **Previous State**: Exposed a 1-parameter constructor `DapperAuditStore(DapperAuditStoreOptions options)`.
  - **Current State**: Replaced the 1-parameter `.ctor` with `DapperAuditStore(DapperAuditStoreOptions options, IAuditSensitivityPipeline? sensitivityPipeline = null)` without preserving the 1-parameter binary `.ctor`.
  - **Impact**: Pre-compiled `2.0.0` assemblies invoking `new DapperAuditStore(options)` without recompilation throw `MissingMethodException`.
  - **Migration**: Recompile assemblies referencing `EricksonLopez.Auditing.Dapper` against `3.0.0`.
    ```csharp
    // Before: Binary bound to 2.0.0 1-parameter DapperAuditStore(options)
    using EricksonLopez.Auditing.Dapper;
    var store = new DapperAuditStore(options);

    // After: Recompile against 3.0.0 (optional IAuditSensitivityPipeline parameter supported)
    using EricksonLopez.Auditing;
    using EricksonLopez.Auditing.Dapper;
    var store = new DapperAuditStore(options, sensitivityPipeline: null);
    ```

- **BC-020: `EricksonLopez.Auditing.EntityFrameworkCore` Upgraded to `Microsoft.EntityFrameworkCore` `10.0.16`**
  - **Component**: `EricksonLopez.Auditing.EntityFrameworkCore` (`src/EricksonLopez.Auditing.EntityFrameworkCore/EricksonLopez.Auditing.EntityFrameworkCore.csproj:1-22`)
  - **Previous State**: `2.0.0` NuGet package depended on `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational` `9.0.2`.
  - **Current State**: Depends on `Microsoft.EntityFrameworkCore` and `Microsoft.EntityFrameworkCore.Relational` `10.0.16`.
  - **Impact**: Host applications pinned to EF Core `9.x` encounter NuGet downgrade errors (`NU1605`) or EF Core `10.x` breaking changes upon upgrade.
  - **Migration**: Upgrade host application EF Core packages (`Microsoft.EntityFrameworkCore*`) to `10.0.16` or later.
    ```xml
    <!-- Before -->
    <PackageReference Include="Microsoft.EntityFrameworkCore" Version="9.0.2" />

    <!-- After -->
    <PackageReference Include="Microsoft.EntityFrameworkCore" Version="10.0.16" />
    ```

- **BC-021: Extended Security Plane Columns Required by Default (`IncludeExtendedSecurityColumns = true`)**
  - **Component**: `*AuditStoreOptions` and `002_security_plane_and_impersonation.sql` (`src/EricksonLopez.Auditing.PostgreSql/Migrations/002_security_plane_and_impersonation.sql:1-40`)
  - **Previous State**: `2.0.0` relational tables and EF Core `AuditRecordEntity` did not include `execution_plane`, `organization_id`, `security_classification`, `impersonator_*`, `key_id`, or `metadata` columns.
  - **Current State**: `IncludeExtendedSecurityColumns` defaults to `true` across all 6 relational providers (`PostgreSql`, `SqlServer`, `MySql`, `Oracle`, `Sqlite`, `Dapper`), and `AuditRecordEntity` maps all 11 new columns.
  - **Impact**: Existing `2.0.0` databases fail SQL `INSERT`/`SELECT` commands (*column does not exist*) until `002_security_plane_and_impersonation.sql` is executed or `IncludeExtendedSecurityColumns = false` is set.
  - **Migration**: Apply `002_security_plane_and_impersonation.sql` per provider prior to rollout, or set `IncludeExtendedSecurityColumns = false` during rolling deployments.
    ```csharp
    // Before: Targeting unmigrated v2.0.0 table throws missing-column SQL errors by default
    using EricksonLopez.Auditing.PostgreSql;
    var options = new PostgreSqlAuditStoreOptions { ConnectionFactory = factory };

    // After: Apply 002_security_plane_and_impersonation.sql, or disable extended columns during rolling upgrades
    using EricksonLopez.Auditing.PostgreSql;
    var options = new PostgreSqlAuditStoreOptions
    {
        ConnectionFactory = factory,
        IncludeExtendedSecurityColumns = false
    };
    ```

- **BC-022: `HmacAuditIntegrityService` Canonical Framing Incorporates `KeyId` (`key1#`) and Security Plane (`sec1#`) After Pre-HMAC Sanitization**
  - **Component**: `HmacAuditIntegrityService`, `SensitivityAuditStoreDecorator` (`src/EricksonLopez.Auditing.Abstractions/HmacAuditIntegrityService.cs:237-266`)
  - **Previous State**: `KeyId`, `ExecutionPlane`, `OrganizationId`, `SecurityClassification`, and `Impersonation` were absent from HMAC canonical framing, and manual decorator ordering could sanitize fields after hash signing.
  - **Current State**: `HmacAuditIntegrityService` appends `sec1#` (when extended security fields are populated) and `key1#` (when `KeyId` is set), and `SensitivityAuditStoreDecorator` / `IntegrityAuditStoreDecorator` sanitize and encrypt sensitive fields prior to HMAC signing.
  - **Impact**: Records carrying `KeyId`, extended security plane attributes, or sanitized/encrypted fields produce digests incompatible with nodes running `2.0.0` verification logic.
  - **Migration**: Upgrade all verifier nodes to `3.0.0` and ensure `SensitivityAuditStoreDecorator` executes outside `IntegrityAuditStoreDecorator` (automatic via `AddAuditing()`).
    ```csharp
    // Before: Manual decorator stacking could sanitize after HMAC computation
    using EricksonLopez.Auditing;
    IAuditStore store = new IntegrityAuditStoreDecorator(innerStore, hmacService);

    // After: Let AddAuditing() compose pre-HMAC sanitization and integrity chaining deterministically
    using EricksonLopez.Auditing;
    using Microsoft.Extensions.DependencyInjection;
    services.AddAuditing(cfg => cfg.EnableIntegrityChain = true);
    ```

- **BC-023: Fail-Closed SQL Server Row-Level Security (RLS) Predicate (`[audit].[fn_AuditTenantSecurityPredicate]`)**
  - **Component**: `001_initial_schema.sql` (`src/EricksonLopez.Auditing.SqlServer/Migrations/001_initial_schema.sql:155-162`)
  - **Previous State**: `[audit].[fn_AuditTenantSecurityPredicate]` included `OR SESSION_CONTEXT(N'TenantId') IS NULL`, returning all tenants' rows on connections that had not set `SESSION_CONTEXT`.
  - **Current State**: Removed the `IS NULL` fallback so the RLS filter strictly requires `@TenantId = CAST(SESSION_CONTEXT(N'TenantId') AS NVARCHAR(128))`.
  - **Impact**: Direct SQL queries against `[audit].[records]` on SQL Server connections without `EXEC sp_set_session_context @key = N'TenantId', @value = ...` return zero rows instead of all tenants' rows.
  - **Migration**: Query through `SqlServerAuditStore` or explicitly invoke `sp_set_session_context` before running ad-hoc SQL queries.
    ```csharp
    // Before: Raw SQL connection without SESSION_CONTEXT returned unfiltered rows
    using EricksonLopez.Auditing;

    // After: Query through SqlServerAuditStore (which sets SESSION_CONTEXT automatically)
    using System.Threading;
    using EricksonLopez.Auditing;
    using EricksonLopez.Auditing.SqlServer;
    AuditQueryResult result = await sqlServerAuditStore.QueryAsync(
        new AuditQuery { TenantId = new TenantId("tenant-acme") },
        CancellationToken.None);
    ```

- **BC-024: Mandatory Fail-Closed Persistence for Impersonation, `Bootstrap` Plane, and `BreakGlass`/`Genesis` Records**
  - **Component**: `AuditConfiguration.FailClosedOnImpersonation`, `ResilientAuditStoreDecorator` (`src/EricksonLopez.Auditing/ResilientAuditStoreDecorator.cs:368-386`)
  - **Previous State**: `ResilientAuditStoreDecorator` suppressed or deferred persistence failures whenever `DefaultFailureBehavior` was `FailOpen` or `Deferred` unless the action matched `CriticalActionCodes`.
  - **Current State**: `AuditConfiguration.FailClosedOnImpersonation` defaults to `true`, and `ResilientAuditStoreDecorator` bypasses buffering and rethrows exceptions for any record with `Impersonation != null`, `ExecutionPlane == Bootstrap`, or `SecurityClassification` of `Genesis` or `BreakGlass`.
  - **Impact**: Callers emitting impersonated or break-glass/bootstrap audit records under `FailOpen` or `Deferred` policies now observe thrown persistence exceptions on store failure.
  - **Migration**: Handle persistence exceptions around privileged operations or explicitly set `cfg.FailClosedOnImpersonation = false` if non-blocking impersonation logging is intended.
    ```csharp
    // Before: Impersonated actions followed DefaultFailureBehavior (e.g., FailOpen) silently
    using EricksonLopez.Auditing;
    using Microsoft.Extensions.DependencyInjection;
    services.AddAuditing(cfg => cfg.DefaultFailureBehavior = AuditFailureBehavior.FailOpen);

    // After: FailClosedOnImpersonation defaults to true; override explicitly only if required
    using EricksonLopez.Auditing;
    using Microsoft.Extensions.DependencyInjection;
    services.AddAuditing(cfg =>
    {
        cfg.DefaultFailureBehavior = AuditFailureBehavior.FailOpen;
        cfg.FailClosedOnImpersonation = false;
    });
    ```

- **BC-025: Automatic `AuditContext.Metadata` Sanitization and Header CRLF Stripping (`SanitizeContextMetadata = true`)**
  - **Component**: `AuditConfiguration.SanitizeContextMetadata`, `AuditSensitivityPipeline` (`src/EricksonLopez.Auditing/AuditSensitivityPipeline.cs:76-91`)
  - **Previous State**: `AuditSensitivityPipeline` only sanitized `AuditRecord.Changes` and did not strip `\r`/`\n` from context string fields or redact sensitive keys in `AuditContext.Metadata`.
  - **Current State**: `AuditConfiguration.SanitizeContextMetadata` defaults to `true`; `SanitizeAsync` replaces sensitive `AuditContext.Metadata` values with `AuditSensitivityPipeline.RedactedLiteral` (`"[REDACTED]"`) and strips `\r`/`\n` from `UserAgent`, `CorrelationId`, `CausationId`, `RequestId`, `IpAddress`, `OrganizationId`, `ErrorCode`, and `DisplayName`.
  - **Impact**: Context metadata keys matching the denylist or credential patterns (`Password`, `Secret`, `Token`, `ApiKey`, `Totp`, `BackupCode`, `RecoveryCode`, `PrivateKey`) are redacted to `"[REDACTED]"` before persistence.
  - **Migration**: Store non-sensitive metadata under non-credential keys or configure `cfg.SanitizeContextMetadata = false` when custom metadata sanitization is applied upstream.
    ```csharp
    // Before: Context metadata keys containing "Token" were persisted verbatim
    using EricksonLopez.Auditing;
    var ctx = new AuditContext(new TenantId("t1"), "Api");

    // After: SanitizeContextMetadata defaults to true; opt out explicitly if already pre-sanitized
    using EricksonLopez.Auditing;
    using Microsoft.Extensions.DependencyInjection;
    services.AddAuditing(cfg => cfg.SanitizeContextMetadata = false);
    ```

### Added
- **Extended Security Plane & Impersonation Forensics (`EricksonLopez.Auditing.Abstractions`)**:
  - `AuditExecutionPlane` (`Control`, `Tenant`, `Service` [wire `"M2M"`], `Bootstrap`), `AuditSecurityClassification` (`Standard`, `SecuritySensitive`, `PrivilegedControl`, `BreakGlass`, `Genesis`), and `AuditImpersonation` value objects bound into HMAC canonical framing (`sec1#`) and persisted across relational/document adapters (`002_security_plane_and_impersonation.sql`).
  - `AuditRecord.KeyId` + `IAuditIntegrityProvider.GetCurrentKeyId` / `GetKey(TenantId, string? keyId)` (`key1#` canonical framing) enabling historical HMAC key-version verification across key rotations.
  - `ITransactionalAuditStore` and `ITransactionalAuditChainHeadProvider` forwarded through core and OpenTelemetry decorators for shared-transaction atomicity.
  - `AuditCursorToken` `v2:{UtcTicks}:{Id:N}` sub-millisecond cursor format preserving 100ns ordering precision while remaining backward-compatible with `v1` tokens.
  - `AuditKeyShreddedException` separating GDPR crypto-shredded keys from transient KMS outages.
  - `AuditQuery.SortDirection` & `AuditQuery.IncludeTotalCount` — configurable sort direction and optional total count calculation (`AuditQueryResult.TotalCount`).
  - `AuditMerkleTree` and `IEntityAuditStamper` / `EntityAuditStamper` (`IAuditableTarget`, `AuditStamp`) for Merkle batch proofs and automated entity audit stamping.
- **Segregated Storage & Pipeline Contracts (`EricksonLopez.Auditing.Abstractions` & `EricksonLopez.Auditing`)**:
  - `IAuditRecordWriter`, `IAuditRecordReader`, and `IAuditChainHeadProvider` — segregated interfaces composed by `IAuditStore` (`IAuditRecordWriter`, `IAuditRecordReader`).
  - `IAuditFieldEncryptor` & `AesGcmAuditFieldEncryptor` — authenticated AES-256-GCM field-level encryption for sensitive audit delta values (`AuditConfiguration.EncryptedFields`).
  - `SensitivityAuditStoreDecorator` — pre-HMAC sanitization and field encryption decorator, plus keyed pseudonymization (`AuditSensitivityPipeline.HashValueKeyed`).
  - `IAuditEnricher` — extensible pipeline hook for enriching `AuditRecord` instances prior to persistence.
  - `SecurityAlertAuditStoreDecorator` and `InMemoryAuditSecurityAlertSink` emitting post-persist security alerts for privileged, break-glass, bootstrap, and impersonation events.
  - Opt-in AES-256-GCM Dead-Letter Queue (DLQ) batch encryption (`BufferedAuditStoreOptions.EncryptDeadLetterQueue`, `EncryptDeadLetterBatch`, `DecryptDeadLetterBatch`).
- **High-Throughput PostgreSQL `UNNEST`, KMS Envelope Provider & Dapper Batch Persistence (`ADR-051`)**:
  - Added `PostgreSqlAuditLogWriter` using typed PostgreSQL `UNNEST` array parameters (`::uuid[]`, `::jsonb[]`, base and extended security plane columns) to replace row-by-row N+1 loops in `PostgreSqlAuditStore.AppendBatchAsync` while maintaining transaction-scoped RLS (`set_config(..., true)`).
  - Added `PostgreSqlKmsAuditKeyProvider` (`IKmsEnvelopeKeyProtector`, `LocalAesGcmEnvelopeKeyProtector`) for envelope-encrypted per-subject GDPR crypto-shredding keys.
  - Eliminated row-by-row command execution in `DapperAuditStore.ExecuteBatchInsertAsync` using a single parameterized multi-row Dapper `ExecuteAsync` batch command across dialect-agnostic `IDbConnection` targets (`DapperSqlDialect`).
- **New Ecosystem Packages (Initial NuGet Release in `3.0.0`)**:
  - `EricksonLopez.Auditing.Analyzers` — Roslyn diagnostic analyzers `AUD001` (`AuditScopeUsageAnalyzer`) and `AUD004` (`SyncOverAsyncAnalyzer`) targeting `netstandard2.0`.
  - `EricksonLopez.Auditing.AzureKeyVault` — Azure Key Vault KMS integrity and crypto-shredding providers (`AzureKeyVaultIntegrityProvider`, `AzureKeyVaultCryptoKeyProvider`) with TTL caching.
  - `EricksonLopez.Auditing.Outbox` — `OutboxAuditStore`, `OutboxBackgroundProcessor`, `IOutboxMessageService`, and `IOutboxMessageStore` transactional outbox pipeline.
  - `EricksonLopez.Auditing.Serilog` — `SensitiveDataDestructuringPolicy` redacting `[AuditSensitive]`, `[SensitiveData]`, `[NotLogged]`, `[Pii]`, collections, tuples, and denylist keys.
- **Integrity Verifier Parity**:
  - `DapperAuditIntegrityVerifier`, `EfCoreAuditIntegrityVerifier`, and `MongoAuditIntegrityVerifier` bringing `IAuditIntegrityVerifier` parity to all 8 persistence adapters.

### Changed
- Enforced RSA-2048 `<PublicKey>` (`PublicKeyToken=e883f1b2f994ca89`) in `Directory.Build.props` for consistent `InternalsVisibleTo` and strong-name signing compatibility across all 16 packages.
- Preserved binary-compatible forwarding constructors on `AuditLogger<T>`, `AuditSensitivityPipeline`, `BufferedAuditStoreDecorator`, `IntegrityAuditStoreDecorator`, `PostgreSqlAuditStore`, `MongoAuditStore`, `OpenTelemetryAuditStoreDecorator`, and `OpenTelemetryAuditIntegrityVerifierDecorator`.
- Standardized `<Copyright>Copyright © Erickson Lopez. MIT License.</Copyright>`, `<LangVersion>14.0</LangVersion>`, `<AnalysisLevel>10.0-recommended</AnalysisLevel>`, `global.json`, and `IDE1006` private constant naming across `src/`.

## [2.0.0] - 2026-09-25

### Breaking Changes

- **BC-001: Strongly-Typed `TenantId` in `AuditContext` and `AuditQuery`**
  - **Component**: `AuditContext`, `AuditQuery` (`src/EricksonLopez.Auditing.Abstractions/AuditContext.cs:23`, `AuditQuery.cs:10`)
  - **Previous State**: `public sealed record AuditContext(string TenantId, string Source, ...)` and `public required string TenantId { get; init; }`.
  - **Current State**: `public sealed record AuditContext(TenantId TenantId, string Source, ...)` and `public required TenantId TenantId { get; init; }`.
  - **Impact**: Compilation error `CS1503` / `CS0029` on type assignments and positional deconstructions expecting `string`.
  - **Migration**: Update calls to instantiate `new TenantId("id")` or leverage the implicit conversion operator from `string`.
    ```csharp
    // Before
    using EricksonLopez.Auditing;
    string tenant = context.TenantId;

    // After
    using EricksonLopez.Auditing;
    TenantId tenant = context.TenantId; // or new TenantId("tenant-key")
    ```

- **BC-002: `AuditContext.SystemTenantId` Changed from `const string` to `static readonly TenantId`**
  - **Component**: `AuditContext.SystemTenantId` (`src/EricksonLopez.Auditing.Abstractions/AuditContext.cs:121`)
  - **Previous State**: `public const string SystemTenantId = "system";`.
  - **Current State**: `public static readonly TenantId SystemTenantId = new TenantId("system");`.
  - **Impact**: Runtime `MissingFieldException` for assemblies compiled against v1.0.0 and compilation error `CS0150` in `case AuditContext.SystemTenantId:` statements.
  - **Migration**: Replace constant `case` statements with conditional guards `if (context.TenantId == AuditContext.SystemTenantId)` or pattern matching with `when`, or access `AuditContext.SystemTenantId.Value`.
    ```csharp
    // Before
    using EricksonLopez.Auditing;
    switch (context.TenantId) { case AuditContext.SystemTenantId: break; }

    // After
    using EricksonLopez.Auditing;
    if (context.TenantId == AuditContext.SystemTenantId) { /* system event */ }
    ```

- **BC-003: Removal of `AuditQuery.AfterRecordId` in Favor of `ContinuationToken`**
  - **Component**: `AuditQuery` (`src/EricksonLopez.Auditing.Abstractions/AuditQuery.cs:51`)
  - **Previous State**: `public Guid? AfterRecordId { get; init; }`.
  - **Current State**: Property removed and replaced by `public string? ContinuationToken { get; init; }`.
  - **Impact**: Compilation error `CS0117: 'AuditQuery' does not contain a definition for 'AfterRecordId'`.
  - **Migration**: Supply the opaque base64 cursor token received from `AuditQueryResult.NextPageToken` into `AuditQuery.ContinuationToken`.
    ```csharp
    // Before
    using EricksonLopez.Auditing;
    var nextQuery = new AuditQuery { TenantId = tenantId, AfterRecordId = lastId };

    // After
    using EricksonLopez.Auditing;
    var nextQuery = new AuditQuery { TenantId = tenantId, ContinuationToken = result.NextPageToken };
    ```

- **BC-004: Removal of `AuditQueryResult.NextCursorId` in Favor of `NextPageToken`**
  - **Component**: `AuditQueryResult` (`src/EricksonLopez.Auditing.Abstractions/AuditQueryResult.cs:14`)
  - **Previous State**: `public sealed record AuditQueryResult(IReadOnlyList<AuditRecord> Records, Guid? NextCursorId, bool HasMore)`.
  - **Current State**: Replaced `Guid? NextCursorId` with `string? NextPageToken`.
  - **Impact**: Compilation error `CS1061: 'AuditQueryResult' does not contain a definition for 'NextCursorId'`.
  - **Migration**: Access `result.NextPageToken` (`string?`) to retrieve the continuation token for the subsequent page.
    ```csharp
    // Before
    using System;
    Guid? cursor = result.NextCursorId;

    // After
    string? cursor = result.NextPageToken;
    ```

- **BC-005: Strongly-Typed `TenantId` Required on `AuditQuery.TenantId`**
  - **Component**: `AuditQuery.TenantId` (`src/EricksonLopez.Auditing.Abstractions/AuditQuery.cs:10`)
  - **Previous State**: `public required string TenantId { get; init; }`.
  - **Current State**: `public required TenantId TenantId { get; init; }`.
  - **Impact**: Type incompatibility in object initializers and reflection APIs expecting `string`.
  - **Migration**: Initialize with `TenantId = new TenantId("tenant-key")` or directly assign an existing `TenantId` instance.
    ```csharp
    // Before
    using EricksonLopez.Auditing;
    string tenantFilter = query.TenantId;

    // After
    using EricksonLopez.Auditing;
    var query = new AuditQuery { TenantId = new TenantId("tenant-key") };
    TenantId tenantFilter = query.TenantId;
    ```

- **BC-006: `IAuditIntegrityProvider.GetCurrentKey` Parameter Changed from `string` to `TenantId`**
  - **Component**: `IAuditIntegrityProvider` (`src/EricksonLopez.Auditing.Abstractions/IAuditIntegrityProvider.cs:12`)
  - **Previous State**: `ReadOnlyMemory<byte> GetCurrentKey(string tenantId);`.
  - **Current State**: `ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId);`.
  - **Impact**: Compilation error `CS0535: does not implement interface member 'IAuditIntegrityProvider.GetCurrentKey(TenantId)'`.
  - **Migration**: Update method signature in custom implementations to `public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId)`.
    ```csharp
    // Before
    using System;
    using EricksonLopez.Auditing;
    public ReadOnlyMemory<byte> GetCurrentKey(string tenantId) => _key;

    // After
    using System;
    using EricksonLopez.Auditing;
    public ReadOnlyMemory<byte> GetCurrentKey(TenantId tenantId) => _key;
    ```

- **BC-007: Removal of Synchronous `AuditSensitivityPipeline.Apply` Method**
  - **Component**: `AuditSensitivityPipeline` (`src/EricksonLopez.Auditing/AuditSensitivityPipeline.cs:165`)
  - **Previous State**: `public IReadOnlyList<AuditChange>? Apply(IReadOnlyList<AuditChange>? changes)`.
  - **Current State**: Removed synchronous `Apply`; replaced by `ApplyAsync(IReadOnlyList<AuditChange>? changes, string tenantId, CancellationToken cancellationToken = default)` and `SanitizeAsync(AuditRecord record, CancellationToken cancellationToken = default)`.
  - **Impact**: Compilation error `CS1061: 'AuditSensitivityPipeline' does not contain a definition for 'Apply'`.
  - **Migration**: Replace invocations with `await pipeline.ApplyAsync(changes, tenantId)` or `await pipeline.SanitizeAsync(record)`.
    ```csharp
    // Before
    var sanitized = pipeline.Apply(changes);

    // After
    using System.Threading;
    var sanitized = await pipeline.ApplyAsync(changes, "tenant-key", CancellationToken.None);
    ```

- **BC-008: Cryptographic Restructuring of Canonical Hash in `HmacAuditIntegrityService`**
  - **Component**: `HmacAuditIntegrityService` (`src/EricksonLopez.Auditing.Abstractions/HmacAuditIntegrityService.cs:183`)
  - **Previous State**: Basic pipe-delimited hash over 9 header metadata fields excluding change deltas and extended context metadata.
  - **Current State**: Length-prefixed binary format (`length~value|`) spanning 20+ fields including alphabetically sorted `Changes`, `Source`, `DisplayName`, `AggregateType`, `AggregateId`, `ErrorCode`, `CorrelationId`, `CausationId`, `RequestId`, `IpAddress`, `UserAgent`, and `IdempotencyKey`.
  - **Impact**: Historical records generated in v1.0.0 will fail verification under the v2.0.0 canonical hash format (`IsValid = false`).
  - **Migration**: Implement a dual-verification strategy validating against the canonical v1 format for records persisted prior to v2.0.0 migration.
    ```csharp
    // Before: v1.0.0 9-field pipe-delimited verification
    using EricksonLopez.Auditing;
    bool validV1 = legacyVerifier.Verify(v1Record);

    // After: v2.0.0+ length-prefixed canonical verification (re-seal or verify legacy cutoff)
    using EricksonLopez.Auditing;
    bool validV2 = hmacAuditIntegrityService.Verify(record);
    ```

- **BC-009: Automatic Truncation of Oversized Text Values in `MaxStringLength`**
  - **Component**: `AuditSensitivityPipeline`, `AuditConfiguration` (`src/EricksonLopez.Auditing/AuditSensitivityPipeline.cs:184`)
  - **Previous State**: `OldValue` and `NewValue` strings were stored unconstrained regardless of payload size.
  - **Current State**: Values exceeding `AuditConfiguration.MaxStringLength` (default: 4000 characters) are truncated to 4000 characters with suffix `"[TRUNCATED]"`.
  - **Impact**: Trailing content in oversized change delta strings is truncated at `MaxStringLength`.
  - **Migration**: Configure `AuditConfiguration.MaxStringLength` (up to 8192) in DI registration, or store large payloads externally auditing only their content hash or URI.
    ```csharp
    // Before
    using EricksonLopez.Auditing;
    var cfg = new AuditConfiguration(); // Unconstrained string length in v1.0.0

    // After
    using EricksonLopez.Auditing;
    var cfg = new AuditConfiguration { MaxStringLength = 8192 };
    ```

- **BC-010: Strict Non-Whitespace Validation Invariants on Domain Models**
  - **Component**: `AuditActor`, `AuditResource`, `AuditContext` (`src/EricksonLopez.Auditing.Abstractions/AuditActor.cs:20`)
  - **Previous State**: No whitespace validation was performed on constructor parameters or init properties.
  - **Current State**: `ArgumentException.ThrowIfNullOrWhiteSpace` enforced on `AuditActor.Id`, `AuditResource.Type`, `AuditResource.Id`, and `AuditContext.Source`.
  - **Impact**: Passing null, empty, or whitespace strings throws `ArgumentException` at runtime.
  - **Migration**: Ensure resource, actor, and source identifiers contain valid non-empty strings, or leverage `AuditActor.Anonymous`.
    ```csharp
    // Before
    using EricksonLopez.Auditing;
    var actor = new AuditActor(AuditActorType.User, "");

    // After
    using EricksonLopez.Auditing;
    var actor = AuditActor.Anonymous;
    ```

- **BC-011: Required `idempotency_key` Column in SQL Persistence Adapters**
  - **Component**: `PostgreSqlAuditStore`, `SqlServerAuditStore`, `MySqlAuditStore`, `OracleAuditStore`, `SqliteAuditStore`, `DapperAuditStore` (`src/EricksonLopez.Auditing.PostgreSql/PostgreSqlAuditStore.cs:472`)
  - **Previous State**: Database schema did not include or query `idempotency_key`.
  - **Current State**: All SQL `INSERT` and `SELECT` statements reference and populate `idempotency_key`.
  - **Impact**: Immediate SQL error during `AppendAsync` and `QueryAsync` on unmigrated v1.0.0 databases (*column "idempotency_key" does not exist*).
  - **Migration**: Execute schema migration DDL `ALTER TABLE audit_records ADD idempotency_key VARCHAR(128) NULL;` on existing databases prior to upgrading to v2.0.0.
    ```sql
    -- Before: v1.0.0 audit_records table lacked idempotency_key column
    -- SELECT id, occurred_at, tenant_id FROM audit.records;

    -- After: Add idempotency_key column to existing v1.0.0 tables
    ALTER TABLE audit.records ADD COLUMN IF NOT EXISTS idempotency_key VARCHAR(128) NULL;
    ```

- **BC-012: Unique Constraint on `(tenant_id, previous_hash)` for Forensic Hash Chain Fork Prevention**
  - **Component**: Relational database migrations (`PostgreSql`, `SqlServer`, `MySql`, `Oracle`, `Sqlite`) (`src/EricksonLopez.Auditing.PostgreSql/Migrations/001_initial_schema.sql:136`)
  - **Previous State**: No uniqueness constraint existed for `previous_hash` pointers.
  - **Current State**: Migrations apply a filtered unique index on `(tenant_id, previous_hash) WHERE previous_hash IS NOT NULL`.
  - **Impact**: Migration script failure if duplicate previous hashes exist; concurrent uncoordinated writers attempting to commit the same predecessor receive unique constraint violations.
  - **Migration**: Deduplicate historical collisions before applying the unique index constraint and use `BufferedAuditStoreDecorator` or `OutboxAuditStore` for serialized chain appends.
    ```sql
    -- Before: Unindexed previous_hash allowed concurrent chain forks
    -- CREATE INDEX idx_audit_prev_hash ON audit.records (tenant_id, previous_hash);

    -- After: Filtered unique index prevents chain forks
    CREATE UNIQUE INDEX IX_audit_records_chain ON audit.records (tenant_id, previous_hash) WHERE previous_hash IS NOT NULL;
    ```

- **BC-013: SQL Identifier Validation in Storage Provider Options**
  - **Component**: `DapperAuditStoreOptions`, `PostgreSqlAuditStoreOptions`, `SqlServerAuditStoreOptions`, `MySqlAuditStoreOptions`, `OracleAuditStoreOptions`, `SqliteAuditStoreOptions` (`src/EricksonLopez.Auditing.Dapper/DapperAuditStoreOptions.cs:45`)
  - **Previous State**: Any string was accepted for `Table` and `Schema` without validation.
  - **Current State**: Validates `Table` and `Schema` against regex `^[a-zA-Z_][a-zA-Z0-9_]*$`, rejecting dots, brackets, spaces, or special characters with `ArgumentException`.
  - **Impact**: Compound identifiers such as `options.Table = "custom.audit_records"` throw `ArgumentException` during options initialization.
  - **Migration**: Specify schema in `options.Schema` and table name in `options.Table` independently.
    ```csharp
    // Before
    using EricksonLopez.Auditing.PostgreSql;
    var options = new PostgreSqlAuditStoreOptions { Table = "custom.audit_records" };

    // After
    using EricksonLopez.Auditing.PostgreSql;
    var options = new PostgreSqlAuditStoreOptions { Schema = "custom", Table = "audit_records" };
    ```

- **BC-014: Major Dependency Upgrades for Infrastructure & Data Connectors**
  - **Component**: `Directory.Packages.props` (`Directory.Packages.props:23-32`)
  - **Previous State**: Compiled against .NET 8 / .NET 9 connector versions (`Microsoft.Data.SqlClient` 5.2.2, `Npgsql` 9.0.4).
  - **Current State**: Upgraded to .NET 10 connector majors (`SqlClient` 7.x, `Npgsql` 10.x, `Sqlite` 10.x).
  - **Impact**: Dependency resolution conflicts or stricter connection defaults (such as strict TLS encryption in `SqlClient` v7) in host applications.
  - **Migration**: Upgrade host application package references and review connection strings against driver requirements.
    ```xml
    <!-- Before -->
    <PackageVersion Include="Npgsql" Version="9.0.4" />

    <!-- After -->
    <PackageVersion Include="Npgsql" Version="10.0.3" />
    ```

- **BC-015: Scoped Native AOT and Trimming Compatibility Boundaries**
  - **Component**: `Directory.Build.props`, `EricksonLopez.Auditing.EntityFrameworkCore`, `EricksonLopez.Auditing.MongoDb` (`Directory.Build.props:39-40`)
  - **Previous State**: `<IsAotCompatible>` was enabled globally across all packages.
  - **Current State**: Native AOT is certified for `Abstractions`, `Core`, `Sqlite`, and `PostgreSql` (core); `EntityFrameworkCore` and `MongoDb` are explicitly excluded due to upstream driver reflection constraints.
  - **Impact**: Applications compiled with `PublishAot=true` cannot consume the `EntityFrameworkCore` or `MongoDb` audit adapters without trimmer warnings.
  - **Migration**: Use AOT-certified storage adapters (`PostgreSql` or `Sqlite`) for Native AOT deployments.
    ```csharp
    // Before: EF Core adapter referenced in PublishAot=true host
    using EricksonLopez.Auditing;
    services.AddAuditing().UseEntityFrameworkCore<AppAuditDbContext>();

    // After: Use AOT-compatible core abstractions or native drivers
    using EricksonLopez.Auditing;
    using EricksonLopez.Auditing.PostgreSql;
    services.AddAuditing().UsePostgreSql(opts => opts.ConnectionFactory = factory);
    ```

### Added
- **Core Pipeline Decorators & Buffers (`EricksonLopez.Auditing`)**:
  - `BufferedAuditStoreDecorator` — high-throughput channel-buffered store with `BufferedAuditStoreOptions` utilizing `System.Threading.Channels` for asynchronous batch draining without blocking request threads.
  - `ResilientAuditStoreDecorator` — resilience interceptor enforcing `AuditFailureBehavior` (`FailClosed`, `FailOpen`, `Deferred`) and rethrowing exceptions on `CriticalActionCodes`.
  - `IntegrityAuditStoreDecorator` — automated HMAC-SHA256 predecessor hash chaining decorator wrapping any `IAuditStore`.
  - `AuditLogger<T>` — generic application-level audit logging facade implementing `IAuditLogger<T>`.
  - `AuditRecordBuilder` — fluent builder for `AuditRecord` creation.
- **Observability Decorators (`EricksonLopez.Auditing.OpenTelemetry`)**:
  - `OpenTelemetryAuditStoreDecorator` — transparent decorator capturing spans and telemetry metrics for all `IAuditStore` operations.
  - `OpenTelemetryAuditIntegrityVerifierDecorator` — decorator tracing cryptographic chain verification operations.
- **Domain Abstractions & SPIs (`EricksonLopez.Auditing.Abstractions`)**:
  - `TenantId` — strongly-typed readonly record struct value object with implicit string conversions and validation.
  - `AuditCursorToken` — opaque base64 keyset pagination cursor token encoding and parsing (`Create`, `TryParse`).
  - `IAuditLogger` & `IAuditLogger<T>` — standardized facade interface for application audit event dispatch.
  - `IAuditTimeProvider` & `AmbientAuditTimeProvider` — ambient and injectable abstraction for deterministic timestamp generation.
  - `IAuditCryptoKeyProvider` — cryptographic key provider interface with support for GDPR Article 17 Crypto-Shredding (`ShredKeyAsync`).
  - `IAuditHashAlgorithm` & `HmacSha256AuditHashAlgorithm` — pluggable cryptographic hash algorithm SPI.
  - `StreamAsync` — default interface method (DIM) on `IAuditStore` enabling reactive asynchronous streaming of audit records via `IAsyncEnumerable<AuditRecord>`.
- **Showcase & Quality Enforcement**:
  - Interactive Showcase Level 11 (`Level11_ComprehensiveApiCoverage.cs`) for comprehensive 100% public API verification.
  - Benchmark Regression Gate workflow (`benchmark-regression-gate.yml`) with automated assertion script (`scripts/verify-benchmark-gate.ps1`) enforcing 0-byte allocations on hot paths and maximum 5% latency regression.
  - Architecture Decision Records: [ADR-0011](docs/decisions/adr-0011-transactional-outbox-and-channel-buffering.md) and [ADR-0012](docs/decisions/adr-0012-cloud-kms-and-gdpr-crypto-shredding.md).

## [1.0.0] - 2026-08-26

### Added
- **Core Domain & Model Primitives (`EricksonLopez.Auditing.Abstractions`)**:
  - `AuditRecord` — immutable, canonical evidence record capturing `Actor`, `Action`, `Resource`, `Context`, `Outcome`, `Changes`, and cryptographic hashes.
  - `AuditActor` — typed, immutable actor representation with `AuditActorType` discriminator (`User`, `SystemProcess`, `Service`, `ScheduledJob`, `Integration`, `Anonymous`) and predefined singletons (`AuditActor.Anonymous`, `AuditActor.System`).
  - `AuditAction` — extensible readonly record struct for action codes with standard predefined operations (`Create`, `Update`, `Delete`, `Read`, `Approve`, `Reject`, `Login`, `Logout`, `Export`, `Download`, `Send`, `Cancel`, `Restore`).
  - `AuditResource` — target entity representation with `Type`, `Id`, and optional `DisplayName`.
  - `AuditContext` — execution context metadata including `TenantId`, `Source`, `CorrelationId`, `CausationId`, `RequestId`, `IpAddress`, `UserAgent`, and reserved `SystemTenantId`.
  - `AuditOutcome` — operational result enumeration (`Success`, `Failure`, `Denied`, `Cancelled`, `Partial`).
  - `AuditChange` — field-level delta tracking with `Field`, `OldValue`, `NewValue`, and `IsRedacted` flag.
  - `IAuditStore` — primary asynchronous append-only persistence SPI (`AppendAsync`, `AppendBatchAsync`, `QueryAsync`).
  - `AuditQuery` & `AuditQueryResult` — query filter specification featuring $O(1)$ Keyset cursor seek pagination (`ContinuationToken`, `PageSize`, `HasMore`, `NextPageToken`).
  - `IAuditIntegrityProvider` & `IAuditIntegrityVerifier` — cryptographic key retrieval and audit chain verification abstractions.

- **Core Engine & Middleware Pipeline (`EricksonLopez.Auditing`)**:
  - `AuditId.NewId()` — monotonic, timestamp-ordered UUID generation according to RFC 9562 (UUIDv7).
  - `AuditScope` — ambient execution context manager with `AsyncLocal<T>` propagation, hierarchical metadata enrichment (`WithMetadata`), and parent scope restoration on disposal.
  - `AuditConfiguration` — centralized runtime configuration supporting `DefaultFailureBehavior` (`FailClosed`, `FailOpen`, `Deferred`), `CriticalActionCodes`, `GlobalFieldDenylist`, and batch queue settings.
  - `AuditSensitivityPipeline` — sensitive field sanitizer with global denylist enforcement, PII redaction (`AuditChange.Redacted`), and SHA-256 one-way hashing helper (`HashValue`).
  - `HmacAuditIntegrityService` — HMAC-SHA256 cryptographic chain builder and record verifier.
  - `AuditJsonContext` — source-generated Native AOT-safe JSON serialization metadata.
  - `AddAuditing()` — dependency injection extensions for service registration.

- **Enterprise Database Storage Adapters**:
  - `EricksonLopez.Auditing.PostgreSql` — PostgreSQL 14+ adapter with Row-Level Security (RLS) tenant isolation, monthly partitioning support, Dapper, and HMAC chain verification.
  - `EricksonLopez.Auditing.SqlServer` — SQL Server / Azure SQL adapter with `SESSION_CONTEXT` and Security Policy RLS tenant isolation, Dapper, and HMAC chain verification.
  - `EricksonLopez.Auditing.Sqlite` — SQLite adapter with WAL mode, parameterized SQL, and Dapper for edge and local testing.
  - `EricksonLopez.Auditing.MySql` — MySQL 8.0+ and MariaDB adapter with `MySqlConnector` and Dapper.
  - `EricksonLopez.Auditing.Oracle` — Oracle Database 19c/21c/23ai adapter with Virtual Private Database (VPD) multi-tenancy and Dapper.
  - `EricksonLopez.Auditing.MongoDb` — MongoDB 6.0+ document-oriented append-only store with tenant indexing.
  - `EricksonLopez.Auditing.EntityFrameworkCore` — Relational EF Core store with `AuditDbContext` and shadow property mapping.
  - `EricksonLopez.Auditing.Dapper` — Database-agnostic ANSI SQL adapter for any ADO.NET `DbConnection`.

- **Observability & Testing Packages**:
  - `EricksonLopez.Auditing.OpenTelemetry` — distributed tracing with `AuditActivitySource` (`audit.append`, `audit.batch`, `audit.query`) and OpenTelemetry meter metrics.
  - `EricksonLopez.Auditing.Testing` — testing harness with `InMemoryAuditStore`, `AuditRecordBuilder`, and `TestAuditIntegrityProvider` for unit testing consumers.

- **Architecture, Documentation & Quality Gates**:
  - Complete English documentation across `/docs/`: Quickstart, Getting Started, Cookbook, API Reference, Architecture, Best Practices, FAQ, Migration Guide, Performance Guide, Troubleshooting, and CI/CD Quality Gates.
  - 10 Architecture Decision Records (ADRs) under `docs/decisions/` capturing foundational design invariants.
  - Interactive multi-level showcase sample application in `samples/EricksonLopez.Auditing.Showcase/`.
  - Multi-target framework compilation across `net8.0`, `net9.0`, and `net10.0` with full Native AOT and trim analyzers enabled.
  - Open-source community health standards: `LICENSE`, `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md`, `SECURITY.md`, `SUPPORT.md`, `.github/CODEOWNERS`, issue templates, and PR templates.

[Unreleased]: https://github.com/ericksonlopezf/dotnet-auditing/compare/v3.0.0...HEAD
[3.0.0]: https://github.com/ericksonlopezf/dotnet-auditing/compare/v2.0.0...v3.0.0
[2.0.0]: https://github.com/ericksonlopezf/dotnet-auditing/compare/v1.0.0...v2.0.0
[1.0.0]: https://github.com/ericksonlopezf/dotnet-auditing/releases/tag/v1.0.0
