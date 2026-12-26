# Functional Architecture & SPI Map — EricksonLopez.Auditing

This document mirrors the canonical Archetype II invariant map in [docs/showcase/functional-map.md](showcase/functional-map.md).

---

## 1. Architectural Layers & Boundaries

`EricksonLopez.Auditing` enforces unidirectional Clean Architecture and Service Provider Interface (SPI) segregation across 16 core, analyzer, observability, and storage packages.

```mermaid
flowchart TD
    subgraph CoreDomain["Core & Domain (Group A AOT Compliant)"]
        ABS["EricksonLopez.Auditing.Abstractions (Contracts, AuditId, SPI, Enums)"]
        CORE["EricksonLopez.Auditing (Scope, Pipeline, Decorators, Logger)"]
        ANALYZERS["EricksonLopez.Auditing.Analyzers (Roslyn Rules AUD001, AUD004)"]
    end

    subgraph PipelineDecorators["Pipeline Decorators & Buffers"]
        SENS["SensitivityAuditStoreDecorator (Pre-HMAC Sanitization)"]
        BUF["BufferedAuditStoreDecorator (Bounded Channel & AES-GCM DLQ)"]
        RES["ResilientAuditStoreDecorator (FailOpen / Critical Codes)"]
        INT["IntegrityAuditStoreDecorator (HMAC-SHA256 Chaining)"]
        SEC["SecurityAlertAuditStoreDecorator (Genesis / BreakGlass / Impersonation)"]
    end

    subgraph CloudAndOutbox["Enterprise Integrations"]
        AKV["EricksonLopez.Auditing.AzureKeyVault (AzureKeyVaultIntegrityProvider & CryptoKey)"]
        OUT["EricksonLopez.Auditing.Outbox (OutboxAuditStore / OutboxBackgroundProcessor)"]
    end

    subgraph Relational["Relational Storage Providers (Dapper / SQL)"]
        DAPPER["EricksonLopez.Auditing.Dapper (Generic ANSI SQL)"]
        PG["EricksonLopez.Auditing.PostgreSql (FORCE RLS, UNNEST & KMS DEK)"]
        MSSQL["EricksonLopez.Auditing.SqlServer (SESSION_CONTEXT & Security Policy)"]
        SQLITE["EricksonLopez.Auditing.Sqlite (Local & In-Memory)"]
        MYSQL["EricksonLopez.Auditing.MySql (Session Variables & InnoDB)"]
        ORACLE["EricksonLopez.Auditing.Oracle (DBMS_SESSION VPD)"]
    end

    subgraph DocumentAndOrm["Document & ORM Providers"]
        EF["EricksonLopez.Auditing.EntityFrameworkCore (AuditDbContext)"]
        MONGO["EricksonLopez.Auditing.MongoDb (BSON Document Store)"]
    end

    subgraph ObservabilityAndTesting["Observability, Logging & Testing"]
        OTEL["EricksonLopez.Auditing.OpenTelemetry (ActivitySource, Metrics, Decorators)"]
        SERILOG["EricksonLopez.Auditing.Serilog (SensitiveDataDestructuringPolicy)"]
        TST["EricksonLopez.Auditing.Testing (InMemoryAuditStore, AuditRecordBuilder)"]
    end

    CORE --> ABS
    CORE -.->|"Analyzers"| ANALYZERS
    SENS --> ABS
    BUF --> ABS
    RES --> ABS
    INT --> ABS
    SEC --> ABS
    AKV --> ABS
    OUT --> ABS
    DAPPER --> ABS
    PG --> ABS
    MSSQL --> ABS
    SQLITE --> ABS
    MYSQL --> ABS
    ORACLE --> ABS
    EF --> ABS
    MONGO --> ABS
    OTEL --> ABS
    SERILOG --> CORE
    TST --> ABS
```

---

## 2. Five Formal Invariant Axes

1. **Caller Preconditions**: Non-empty `TenantId`, non-whitespace `AuditActor.Id` / `AuditAction.Code` / `AuditResource.Type` / `AuditResource.Id` / `AuditContext.Source`, single-tenant batch homogeneity for `AppendBatchAsync` / `WriteBatchAsync`, non-nested `AuditImpersonation` (`allowOverride: false`), and compile-time `AuditScope` disposal (`AUD001`) + async discipline (`AUD004`).
2. **Atomicity & Consistency Boundaries**: `ITransactionalAuditStore` and `OutboxAuditStore` commit atomically inside the caller's ADO.NET transaction; `SensitivityAuditStoreDecorator` runs strictly before `IntegrityAuditStoreDecorator` (`BC-018`); relational unique indexes on `(tenant_id, previous_hash)` prevent chain forks.
3. **Failure Model**: Argument guards throw BCL exceptions (`ArgumentNullException`, `ArgumentException`); crypto-shredded subjects throw `AuditKeyShreddedException`; operational outcomes map to `AuditOutcome` + sanitized `ErrorCode`; `ResilientAuditStoreDecorator` enforces `AuditFailureBehavior` while failing closed on `CriticalActionCodes` and delegated impersonation.
4. **Temporal Semantics**: RFC 9562 UUIDv7 (`AuditId.NewId()`), deterministic `AmbientAuditTimeProvider` / `TimeProvider`, `v2:{UtcTicks}:{Id:N}` keyset cursors (`AuditCursorToken`), bounded buffer `FlushInterval`, and bounded KMS/DEK cache TTLs.
5. **Safety & Liveness Under Concurrency**: Per-tenant `KeyedSemaphoreSlim` avoids global cross-tenant locking; bounded `Channel<AuditRecord>` backpressure with encrypted DLQ (`EncryptDeadLetterBatch`); graceful drain via `IAsyncDisposable` and `OutboxBackgroundProcessor.StopAsync`.

---

## 3. End-to-End Archetype II Transitions

| Stage | Input Type | Responsible Component | Observable Effect | Output Type |
|---|---|---|---|---|
| **1. Entry & Context** | Domain call + `AuditScope.Current` | `AuditScope`, `AuditLogger<T>`, `AuditRecordBuilder`, `EntityAuditStamper` | Resolves `TenantId`, `AuditExecutionPlane`, `AuditImpersonation`, UUIDv7 ID | `AuditRecord` / `AuditStamp` |
| **2. Sanitization & AEAD** | `AuditRecord` | `AuditSensitivityPipeline`, `SensitivityAuditStoreDecorator`, `AesGcmAuditFieldEncryptor` | Denylist removal, redaction, truncation, AES-256-GCM field encryption | Sanitized `AuditRecord` |
| **3. Buffering & Resilience** | Sanitized `AuditRecord` | `BufferedAuditStoreDecorator`, `ResilientAuditStoreDecorator`, `OutboxAuditStore` | Channel batching, `FailClosed`/`FailOpen`, or outbox staging | Batch / `OutboxAuditMessage` |
| **4. Integrity & Merkle** | Sanitized `AuditRecord` | `IntegrityAuditStoreDecorator`, `HmacAuditIntegrityService`, `AuditMerkleTree` | Computes canonical HMAC-SHA256 (`sec1#`, `key1#`) and Merkle roots | Signed `AuditRecord` |
| **5. Storage, OTel & Alerts** | Signed `AuditRecord` | Storage adapters (`PostgreSqlAuditLogWriter` UNNEST, etc.), `OpenTelemetryAuditStoreDecorator`, `SecurityAlertAuditStoreDecorator` | Sets DB RLS/session context, persists rows, emits OTel & security alerts | Completed `ValueTask` |
| **6. Verification & Erasure** | `AuditQuery` / Time window / Subject ID | `IAuditIntegrityVerifier`, `AuditCursorToken`, `PostgreSqlKmsAuditKeyProvider`, `AzureKeyVaultCryptoKeyProvider` | Keyset pagination, chain verification, or irreversible GDPR key shredding | `AuditQueryResult` / `AuditIntegrityVerificationResult` |

---

## 4. Runtime Sequence & State Lifecycle

```mermaid
sequenceDiagram
    autonumber
    participant App as "Application / Service"
    participant Scope as "AuditScope / AuditLogger"
    participant Sens as "AuditSensitivityPipeline"
    participant Buf as "BufferedAuditStoreDecorator"
    participant Res as "ResilientAuditStoreDecorator"
    participant Int as "IntegrityAuditStoreDecorator"
    participant Store as "IAuditStore (PostgreSQL / Outbox / SQLite)"
    participant OTel as "OpenTelemetry Decorator"
    participant Verifier as "IAuditIntegrityVerifier"

    App->>Scope: "LogAsync() / AuditScope.Begin()"
    Scope->>Sens: "SanitizeAsync(record)"
    Sens-->>Scope: "Sanitized AuditRecord"
    Scope->>Buf: "AppendAsync(sanitizedRecord)"
    Buf->>Res: "AppendBatchAsync(batch)"
    Res->>Int: "AppendBatchAsync(batch)"
    Int->>Store: "AppendBatchAsync(signedRecords)"
    Store->>OTel: "Record metrics & trace spans"
    Verifier->>Store: "VerifyChainAsync(tenantId, from, until)"
```

```mermaid
stateDiagram-v2
    [*] --> Constructed : "AuditRecordBuilder.Build()"
    Constructed --> Sanitized : "AuditSensitivityPipeline.SanitizeAsync()"
    Sanitized --> ChainSigned : "HmacAuditIntegrityService.ComputeHash()"
    ChainSigned --> Persisted : "IAuditStore.AppendAsync()"
    Persisted --> Verified : "VerifyChainAsync() -> IsValid"
    Persisted --> TamperDetected : "VerifyChainAsync() -> FirstFailedRecordId"
```

---

## 5. Service Provider Interface (SPI) Matrix

| SPI Interface | Primary Responsibility | Registered Implementations |
|---|---|---|
| `IAuditStore` | Append-only persistence & query composition (`IAuditRecordWriter`, `IAuditRecordReader`, `IAuditChainHeadProvider`) | `PostgreSqlAuditStore`, `SqlServerAuditStore`, `SqliteAuditStore`, `MySqlAuditStore`, `OracleAuditStore`, `MongoAuditStore`, `DapperAuditStore`, `EfCoreAuditStore`, `InMemoryAuditStore`, `OutboxAuditStore`, decorators |
| `ITransactionalAuditStore` | Enlisted ADO.NET connection + transaction append | `PostgreSqlAuditStore`, `SqlServerAuditStore`, `SqliteAuditStore`, `MySqlAuditStore`, `OracleAuditStore`, `DapperAuditStore`, core & OTel decorators |
| `IAuditIntegrityVerifier` | Cryptographic verification of historical HMAC hash chains | `PostgreSqlAuditIntegrityVerifier`, `SqlServerAuditIntegrityVerifier`, `SqliteAuditIntegrityVerifier`, `MySqlAuditIntegrityVerifier`, `OracleAuditIntegrityVerifier`, `DapperAuditIntegrityVerifier`, `EfCoreAuditIntegrityVerifier`, `MongoAuditIntegrityVerifier`, `OpenTelemetryAuditIntegrityVerifierDecorator` |
| `IAuditIntegrityProvider` | Resolves tenant & versioned cryptographic keys for HMAC signing | `AzureKeyVaultIntegrityProvider`, `PostgreSqlKmsAuditKeyProvider`, `TestAuditIntegrityProvider` |
| `IAuditCryptoKeyProvider` | Manages per-subject DEKs for GDPR Article 17 Crypto-Shredding | `InMemoryCryptoKeyProvider`, `PostgreSqlKmsAuditKeyProvider`, `AzureKeyVaultCryptoKeyProvider` |
| `IAuditFieldEncryptor` | Authenticated AES-256-GCM field-level encryption & decryption | `AesGcmAuditFieldEncryptor` |
| `IAuditHashAlgorithm` | Low-level cryptographic digest algorithm provider | `HmacSha256AuditHashAlgorithm` |
| `IAuditActorProvider` | Resolves ambient actor executing current operation | `SystemAuditActorProvider`, custom providers |
| `IAuditContextProvider` | Resolves ambient tenant, plane, correlation, and source | Custom providers |
| `IAuditSensitivityPipeline` | Sanitizes changes, applies denylists, truncation, and AEAD encryption | `AuditSensitivityPipeline` |
| `IAuditSecurityAlertSink` | Dispatches high-criticality security alerts | `InMemoryAuditSecurityAlertSink`, custom SIEM sinks |
| `IAuditTimeProvider` | Provides deterministic or ambient UTC timestamps | `AmbientAuditTimeProvider`, `SystemTimeProviderAuditAdapter` |
| `IAuditLogger` / `IAuditLogger<T>` | Simplified facade for logging audit events | `AuditLogger<TCategoryName>` |
| `IEntityAuditStamper` | Centralized entity stamping for Unit of Work / repositories | `EntityAuditStamper` |
| `IOutboxMessageService` / `IOutboxMessageStore` | Stages & drains serialized audit messages in transactional outbox | `InMemoryOutboxMessageStore`, custom DB stores |
| `IAuditBuilder` | Fluent DI registration builder | `AuditBuilder` |
