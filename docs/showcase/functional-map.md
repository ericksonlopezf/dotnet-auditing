# Functional Map & Formal Invariants — EricksonLopez.Auditing

Archetype II (Mediation, Cross-Cutting State, Security, Resilience & Data) end-to-end architectural flow derived strictly from the public AST in `docs/showcase/api-inventory.md`.

---

## 1. Five Formal Invariant Axes

### (a) Caller Preconditions
1. **Valid Tenant Boundary**: Every `AuditRecord.Context.TenantId` and `AuditQuery.TenantId` must hold a valid non-whitespace `TenantId` (or reserved platform constants `AuditContext.SystemTenantId`, `ControlPlaneTenantId`, `BootstrapTenantId`).
2. **Non-Whitespace Evidence Identity**: `AuditActor.Id`, `AuditAction.Code`, `AuditResource.Type`, `AuditResource.Id`, and `AuditContext.Source` reject `null`, empty, or whitespace inputs at construction.
3. **Homogeneous Multi-Tenant Batches**: Every batch passed to `AppendBatchAsync` or `PostgreSqlAuditLogWriter.WriteBatchAsync` must contain records belonging to a single `TenantId` so database-level RLS (`set_config`, `SESSION_CONTEXT`, `DBMS_SESSION`) executes deterministically per transaction.
4. **Anti-Nested & Privilege-Ceiling Impersonation**: `AuditScope.WithImpersonation(..., allowOverride: false)` forbids nested impersonation overrides, and `AuditImpersonation.ValidateTarget` rejects impersonation of `AuditSecurityClassification.BreakGlass` or `Genesis` principals and self-impersonation.
5. **Compile-Time Scope & Async Hygiene**: `EricksonLopez.Auditing.Analyzers` enforces deterministic `AuditScope.Begin()` disposal (`AUD001`) and prohibits sync-over-async blocking on auditing `Task`/`ValueTask` calls (`AUD004`).

### (b) Atomicity & Consistency Boundaries
1. **Local Business + Audit Atomicity**: `ITransactionalAuditStore.AppendAsync(..., IDbConnection, IDbTransaction?)` and `OutboxAuditStore` enlist audit writes in the caller's active ADO.NET transaction so business mutations and audit evidence commit or roll back atomically.
2. **Pre-HMAC Sanitization Ordering**: `AuditBuilderHelper.ApplyDecorators` enforces canonical decorator composition: `SensitivityAuditStoreDecorator` executes *before* `IntegrityAuditStoreDecorator` so HMAC-SHA256 digests are computed over final redacted/encrypted payloads (`BC-018`).
3. **Append-Only Immutability**: `IAuditStore` (`IAuditRecordWriter` + `IAuditRecordReader` + `IAuditChainHeadProvider`) exposes zero update or delete operations.
4. **Hash-Chain Fork Prevention**: Relational schemas enforce unique filtered indexes on `(tenant_id, previous_hash) WHERE previous_hash IS NOT NULL`, serialized in-process per tenant via `KeyedSemaphoreSlim`.

### (c) Failure Model
1. **Guard Exceptions vs Domain Outcomes**: Invalid arguments throw standard BCL guards (`ArgumentNullException`, `ArgumentException`, `ArgumentOutOfRangeException`); shredded GDPR keys throw `AuditKeyShreddedException` (separating irreversible erasure from transient KMS failures). Operational failures inside audited business flows are captured via `AuditOutcome` (`Success`, `Failure`, `Denied`, `Cancelled`, `Partial`) and sanitized `AuditRecord.ErrorCode`.
2. **Configurable Store Resilience**: `ResilientAuditStoreDecorator` applies `AuditConfiguration.DefaultFailureBehavior` (`FailClosed`, `FailOpen`, `Deferred`), while always failing closed for `AuditConfiguration.CriticalActionCodes` and delegated impersonation records (`FailClosedOnImpersonation = true`).
3. **Fault-Isolated Telemetry & Alerting**: `OpenTelemetryAuditStoreDecorator` and `SecurityAlertAuditStoreDecorator` isolate exporter/sink failures after persistence so telemetry or SIEM hiccups never abort or lose committed audit records.

### (d) Temporal Semantics
1. **Monotonic Ordering**: `AuditId.NewId()` produces strictly monotonic RFC 9562 Section 6.2 UUIDv7 identifiers embedding millisecond UTC timestamps to eliminate B-Tree page fragmentation.
2. **Deterministic Test Clocks**: `AmbientAuditTimeProvider` (`BeginScope`, `TryGetAmbientTime`) and `TimeProvider` injection allow frozen deterministic timestamps across `EntityAuditStamper`, `AuditRecordBuilder`, and `AuditLogger<T>`.
3. **Sub-Millisecond Keyset Cursors**: `AuditCursorToken` encodes `v2` base64 cursors with 100-nanosecond `UtcTicks` and `Guid` tie-breakers (backward compatible with legacy `v1` millisecond cursors) for $O(1)$ seek pagination.
4. **Bounded Buffers & Key Caches**: `BufferedAuditStoreOptions.FlushInterval` bounds batch flush latency, while `AzureKeyVaultIntegrityProvider`, `AzureKeyVaultCryptoKeyProvider`, and `PostgreSqlKmsAuditKeyOptions.DekCacheTtl` enforce bounded TTLs with explicit invalidation (`InvalidateCache`) and cross-instance shred checks (`VerifyShredOnCacheHit`).

### (e) Safety & Liveness Guarantees Under Concurrency
1. **Per-Tenant Serialization Without Global Contention**: `KeyedSemaphoreSlim` serializes integrity chain head updates per `TenantId` while allowing independent tenants to proceed concurrently.
2. **Bounded Backpressure & Encrypted DLQ**: `BufferedAuditStoreDecorator` uses bounded `Channel<AuditRecord>` (`Capacity`, `FullMode`) with multi-worker draining and AES-256-GCM encrypted Dead-Letter Queue files (`EncryptDeadLetterBatch` / `DecryptDeadLetterBatch`).
3. **Graceful Drain**: `IAsyncDisposable` on `BufferedAuditStoreDecorator` and `OutboxBackgroundProcessor.StopAsync` drain in-flight batches cleanly on shutdown.

---

## 2. Archetype II End-to-End Stage Transitions & Contracts

| Stage | Input Type | Responsible Component | Observable Mutation / Effect | Output Type |
|---|---|---|---|---|
| **1. Entry & Ambient Context Resolution** | Caller operation + `AuditScope.Current` + `IAuditActorProvider` + `IAuditContextProvider` | `AuditScope`, `AuditLogger<T>`, `AuditRecordBuilder`, `EntityAuditStamper` | Resolves effective `TenantId`, `AuditExecutionPlane`, `OrganizationId`, `AuditImpersonation`, `AuditStamp`, and monotonic UUIDv7 `AuditId` | Immutable `AuditRecord` (or `AuditStamp`) |
| **2. Sensitivity Sanitization & Encryption** | `AuditRecord` / `IReadOnlyList<AuditChange>` | `AuditSensitivityPipeline`, `SensitivityAuditStoreDecorator`, `AesGcmAuditFieldEncryptor`, `SensitiveDataDestructuringPolicy` | Strips `GlobalFieldDenylist` and credential keys, redacts `[AuditSensitive]` / `AuditChange.Redacted`, truncates to `MaxStringLength`, and AES-256-GCM encrypts `EncryptedFields` with canonical AAD | Sanitized `AuditRecord` |
| **3. Buffering, Resilience & Outbox Staging** | Sanitized `AuditRecord` or batch | `BufferedAuditStoreDecorator`, `ResilientAuditStoreDecorator`, `OutboxAuditStore`, `OutboxBackgroundProcessor` | Enqueues into bounded channel, enforces `FailClosed`/`FailOpen` & `CriticalActionCodes`, or stages JSON in `IOutboxMessageService` within active DB transaction | `IReadOnlyList<AuditRecord>` batch or `OutboxAuditMessage` |
| **4. Cryptographic Integrity & Merkle Sealing** | Sanitized `AuditRecord` + `PreviousHash` | `IntegrityAuditStoreDecorator`, `HmacAuditIntegrityService`, `AuditMerkleTree`, `IAuditIntegrityProvider` | Resolves tenant/versioned HMAC key (`KeyId`), computes length-prefixed canonical digest (`sec1#`, `key1#`), chains `PreviousHash`, and optionally computes RFC 6962 `AuditMerkleTree` root | Signed `AuditRecord` (`IntegrityHash`, `PreviousHash`, `KeyId`) |
| **5. Multi-Tenant Storage, Telemetry & Alerts** | Signed `AuditRecord` / batch | `PostgreSqlAuditStore` (`PostgreSqlAuditLogWriter` UNNEST), `SqlServerAuditStore`, `SqliteAuditStore`, `MySqlAuditStore`, `OracleAuditStore`, `MongoAuditStore`, `EfCoreAuditStore`, `DapperAuditStore`, `OpenTelemetryAuditStoreDecorator`, `SecurityAlertAuditStoreDecorator` | Sets DB-engine tenant isolation (`set_config`, `SESSION_CONTEXT`, `DBMS_SESSION`), executes parameterized/UNNEST append, emits `AuditActivitySource` spans & `AuditMetrics`, and dispatches `AuditSecurityAlert` to `IAuditSecurityAlertSink` | Completed `ValueTask` + persisted rows/documents |
| **6. Verification, Keyset Query & Shredding** | `AuditQuery` / `(tenantId, from, until)` / `(tenantId, subjectId)` | `IAuditIntegrityVerifier`, `IAuditRecordReader`, `AuditCursorToken`, `PostgreSqlKmsAuditKeyProvider`, `AzureKeyVaultCryptoKeyProvider` | Seeks $O(1)$ keyset pages via `ContinuationToken`, recomputes and constant-time verifies HMAC chains, or zeroizes & physically erases subject DEKs (`ShredSubjectKeyAsync` / `ShredKeyAsync`) | `AuditQueryResult`, `AuditIntegrityVerificationResult`, or `AuditKeyShreddedException` on post-shred decrypt |

---

## 3. Mermaid 12 Architectural Diagrams

### 3.1 Package Topology & Dependency Direction
```mermaid
flowchart TD
    ABS["EricksonLopez.Auditing.Abstractions"]
    CORE["EricksonLopez.Auditing"]
    ANLZ["EricksonLopez.Auditing.Analyzers (netstandard2.0)"]
    AKV["EricksonLopez.Auditing.AzureKeyVault"]
    OUT["EricksonLopez.Auditing.Outbox"]
    OTEL["EricksonLopez.Auditing.OpenTelemetry"]
    SER["EricksonLopez.Auditing.Serilog"]
    TST["EricksonLopez.Auditing.Testing"]

    PG["EricksonLopez.Auditing.PostgreSql"]
    MS["EricksonLopez.Auditing.SqlServer"]
    SQ["EricksonLopez.Auditing.Sqlite"]
    MY["EricksonLopez.Auditing.MySql"]
    ORA["EricksonLopez.Auditing.Oracle"]
    DAP["EricksonLopez.Auditing.Dapper"]
    EF["EricksonLopez.Auditing.EntityFrameworkCore"]
    MON["EricksonLopez.Auditing.MongoDb"]

    CORE --> ABS
    CORE -.->|"Compile-time AUD001 / AUD004"| ANLZ
    SER --> CORE
    AKV --> ABS
    OUT --> ABS
    OTEL --> ABS
    TST --> ABS
    PG --> ABS
    MS --> ABS
    SQ --> ABS
    MY --> ABS
    ORA --> ABS
    DAP --> ABS
    EF --> ABS
    MON --> ABS
```

### 3.2 End-to-End Archetype II Pipeline Flow
```mermaid
flowchart LR
    S1["1. Entry & Context (AuditScope / AuditRecordBuilder)"] --> S2["2. Sanitization & AES-GCM (AuditSensitivityPipeline)"]
    S2 --> S3["3. Buffering / Outbox / Resilience"]
    S3 --> S4["4. HMAC-SHA256 & Merkle Sealing"]
    S4 --> S5["5. Multi-Tenant Store & Security Alerts"]
    S5 --> S6["6. OTel Telemetry, Keyset Query & VerifyChainAsync"]
```

### 3.3 Runtime Interaction Sequence
```mermaid
sequenceDiagram
    autonumber
    participant App as "Application Service"
    participant Scope as "AuditScope / AuditLogger"
    participant Sens as "SensitivityAuditStoreDecorator"
    participant Res as "ResilientAuditStoreDecorator"
    participant Int as "IntegrityAuditStoreDecorator"
    participant Store as "IAuditStore (PostgreSQL / Outbox / SQLite)"
    participant Alert as "SecurityAlertAuditStoreDecorator"
    participant OTel as "OpenTelemetryAuditStoreDecorator"

    App->>Scope: "AuditScope.Begin() / LogAsync()"
    App->>OTel: "AppendAsync(record)"
    OTel->>Sens: "AppendAsync(record)"
    Sens->>Sens: "SanitizeAsync() + AesGcmAuditFieldEncryptor"
    Sens->>Res: "AppendAsync(sanitizedRecord)"
    Res->>Int: "AppendAsync(sanitizedRecord)"
    Int->>Int: "KeyedSemaphoreSlim + HmacAuditIntegrityService.ComputeHash()"
    Int->>Alert: "AppendAsync(signedRecord)"
    Alert->>Store: "AppendAsync(signedRecord) with Tenant RLS"
    Store-->>Alert: "Persisted"
    Alert->>Alert: "TryBuildAlert() -> IAuditSecurityAlertSink"
    Alert-->>OTel: "ValueTask completed"
    OTel->>OTel: "Record Activity & AuditMetrics"
```

### 3.4 Cryptographic Chain & Crypto-Shredding Lifecycle
```mermaid
stateDiagram-v2
    [*] --> Constructed : "AuditRecordBuilder.Build()"
    Constructed --> Sanitized : "AuditSensitivityPipeline.SanitizeAsync()"
    Sanitized --> Encrypted : "AesGcmAuditFieldEncryptor.EncryptAsync()"
    Sanitized --> ChainSigned : "HmacAuditIntegrityService.ComputeHash()"
    Encrypted --> ChainSigned : "Canonical pre-HMAC AAD & digest"
    ChainSigned --> Persisted : "IAuditStore.AppendAsync() / Outbox"
    Persisted --> Verified : "IAuditIntegrityVerifier.VerifyChainAsync() -> IsValid"
    Persisted --> TamperDetected : "VerifyChainAsync() -> FirstFailedRecordId"
    Encrypted --> KeyShredded : "ShredSubjectKeyAsync() / ShredKeyAsync()"
    KeyShredded --> [*] : "DecryptAsync() returns [SHREDDED]"
```

### 3.5 Core Contract Relationships
```mermaid
classDiagram
    class IAuditStore {
        <<interface>>
    }
    class IAuditRecordWriter {
        <<interface>>
        +AppendAsync(record, ct)
        +AppendBatchAsync(records, ct)
    }
    class IAuditRecordReader {
        <<interface>>
        +QueryAsync(query, ct)
        +StreamAsync(query, ct)
    }
    class IAuditChainHeadProvider {
        <<interface>>
        +GetLatestIntegrityHashAsync(tenantId, ct)
    }
    class ITransactionalAuditStore {
        <<interface>>
        +AppendAsync(record, conn, tx, ct)
        +AppendBatchAsync(records, conn, tx, ct)
    }
    IAuditStore --|> IAuditRecordWriter
    IAuditStore --|> IAuditRecordReader
    IAuditStore --|> IAuditChainHeadProvider
    ITransactionalAuditStore --|> IAuditStore
```

### 3.6 Resilience & Security Alert Decision Tree
```mermaid
flowchart TD
    Write["AppendAsync(record)"] --> Persist{"Store Append Succeeded?"}
    Persist -->|"Yes"| AlertCheck{"Genesis / BreakGlass / Bootstrap / Impersonation / Denied?"}
    AlertCheck -->|"Yes"| EmitAlert["Dispatch AuditSecurityAlert to IAuditSecurityAlertSink"]
    AlertCheck -->|"No"| Done["Return Completed ValueTask"]
    EmitAlert --> Done
    Persist -->|"No (Exception)"| CriticalCheck{"CriticalActionCode or Impersonation?"}
    CriticalCheck -->|"Yes"| Rethrow["Rethrow Exception (Fail-Closed Invariant)"]
    CriticalCheck -->|"No"| PolicyCheck{"DefaultFailureBehavior?"}
    PolicyCheck -->|"FailClosed"| Rethrow
    PolicyCheck -->|"FailOpen"| LogAndSwallow["Log Warning & Swallow"]
    PolicyCheck -->|"Deferred"| Dlq["Encrypt & Write AES-256-GCM DLQ Batch"]
```
