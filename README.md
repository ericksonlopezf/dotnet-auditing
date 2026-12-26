# EricksonLopez.Auditing

High-performance, Native AOT-ready, cryptographically verifiable, multi-tenant forensic audit trail and change-tracking ecosystem for modern .NET.

[![CI](https://img.shields.io/github/actions/workflow/status/ericksonlopezf/dotnet-auditing/ci.yml?branch=main&style=for-the-badge&logo=githubactions&logoColor=white&label=CI)](https://github.com/ericksonlopezf/dotnet-auditing/actions)
[![Coverage](https://img.shields.io/codecov/c/github/ericksonlopezf/dotnet-auditing?style=for-the-badge&logo=codecov&logoColor=white)](https://codecov.io/gh/ericksonlopezf/dotnet-auditing)
[![Quality Gate](https://img.shields.io/sonar/quality_gate/ericksonlopezf_dotnet-auditing?server=https%3A%2F%2Fsonarcloud.io&style=for-the-badge&logo=sonarcloud&logoColor=white)](https://sonarcloud.io/summary/new_code?id=ericksonlopezf_dotnet-auditing)
[![Mutation Score](https://img.shields.io/badge/Mutation_Score-%E2%89%A599%25-brightgreen?style=for-the-badge&logo=stryker&logoColor=white)](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/mutation-score.md)
[![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing?style=for-the-badge&logo=nuget&logoColor=white&color=512BD4)](https://www.nuget.org/packages/EricksonLopez.Auditing)
[![NuGet Downloads](https://img.shields.io/nuget/dt/EricksonLopez.Auditing?style=for-the-badge&logo=nuget&logoColor=white&color=004880)](https://www.nuget.org/packages/EricksonLopez.Auditing)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg?style=for-the-badge)](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/LICENSE)
[![.NET](https://img.shields.io/badge/.NET_10_LTS-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com)
[![NativeAOT](https://img.shields.io/badge/NativeAOT-Compatible-brightgreen?style=for-the-badge)](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot)

---

`EricksonLopez.Auditing` is a forensic audit trail library designed for `.NET 10 LTS` (`net10.0`), with Roslyn compile-time analyzers targeting `.NET Standard 2.0` (`netstandard2.0`). It provides a canonical **Actor / Action / Resource / Outcome / Context** domain model, configurable **HMAC-SHA256 cryptographic tamper-evidence**, **database-level multi-tenant isolation** (PostgreSQL RLS, SQL Server `SESSION_CONTEXT`, Oracle VPD), and **zero-leakage sensitive data protection** by default. Core abstractions and pipeline packages (`Abstractions`, `Core`, `Outbox`, `OpenTelemetry`, `Testing`) achieve compile-time source generation and **Native AOT** / trimming compatibility.

---

## Table of Contents

- [What Problem It Solves](#-what-problem-it-solves)
- [Key Features](#-key-features)
- [Ecosystem](#-ecosystem)
- [Documentation](#-documentation)
  - [Executable C# Showcase (Samples: Levels 00 to 11)](#-executable-c-showcase-samples-levels-00-to-11)
  - [Technical Reference & Architecture Guides](#-technical-reference--architecture-guides)
- [Installation](#-installation)
  - [1. Core Package (Required)](#1-core-package-required)
  - [2. Database Storage Adapters (Choose target database)](#2-database-storage-adapters-choose-target-database)
  - [3. Resilience, Security & Observability Extensions](#3-resilience-security--observability-extensions)
- [Quick Start](#-quick-start)
- [Core Use Cases](#-core-use-cases)
- [Configuration & Integrations](#-configuration--integrations)
- [Testing & Quality](#-testing--quality)
- [Performance Benchmarks](#-performance-benchmarks)
- [Compatibility & Technical Matrix](#-compatibility--technical-matrix)
- [Architecture & Design Principles](#-architecture--design-principles)
- [Best Practices & Anti-Patterns](#-best-practices--anti-patterns)
- [Troubleshooting & Common Pitfalls](#-troubleshooting--common-pitfalls)
- [Part of the EricksonLopez Ecosystem](#-part-of-the-ericksonlopez-ecosystem)
- [Contributing](#-contributing)
- [License](#-license)

---

## 🎯 What Problem It Solves

Enterprise applications subject to regulatory compliance mandates (**SOC2**, **PCI-DSS**, **GDPR**, **HIPAA**, **ISO 27001**) require immutable, non-repudiable proof of critical state modifications. Traditional logging approaches suffer from fundamental structural deficiencies:

### The Hidden Gaps in Traditional Logging and Diagnostics

1. **Conflation of Diagnostic Logs with Forensic Evidence**: Using `ILogger` for auditing yields unstructured text mixed with debug output, subject to truncation, log rotation purge, and lack of canonical schema.
2. **Tampering & Repudiation Vulnerabilities**: Standard log files and database tables can be silently altered, updated, or deleted by database administrators or compromised credentials without detection.
3. **Sensitive Data & Credential Leakage**: Ad-hoc change tracking frequently serializes passwords, credit card numbers, auth tokens, and PII in plain text into unencrypted stores.
4. **B-Tree Database Index Fragmentation**: Storing random `Guid.NewGuid()` (UUIDv4) primary keys causes severe database index page splits, random disk writes, and high memory churn.
5. **Slow $O(N)$ Offset Queries**: Traditional audit dashboards rely on SQL `OFFSET/LIMIT`, scanning millions of dead rows and degrading database throughput over time.
6. **Cross-Tenant Data Contamination**: Application-level tenant filtering (`WHERE tenant_id = @id`) is vulnerable to developer omission and SQL injection bugs.

### How `EricksonLopez.Auditing` Solves This

* **Canonical Non-Repudiable Evidence Model**: Encapsulates structured evidence answering *Who (Actor) · Performed what (Action) · On what (Resource) · When (OccurredAt) · From what context (Context) · With what outcome (Outcome)*.
* **Append-Only Immutability Invariant**: The `IAuditStore` SPI exposes only `AppendAsync` and `QueryAsync`. No update or delete operations exist in the API or database schema.
* **Cryptographic HMAC-SHA256 Hash Chaining**: Computes a deterministic cryptographic digest linking each record to its predecessor, guaranteeing instant mathematical detection of altered, inserted, or deleted rows.
* **Monotonic RFC 9562 UUIDv7 Identifiers**: Generates sequentially ordered `AuditId.NewId()` values with embedded Unix millisecond timestamps, eliminating B-Tree fragmentation and ensuring sequential disk writes.
* **Zero-Leakage Sensitive Data Pipeline**: Intercepts property changes through `AuditSensitivityPipeline`, enforcing global field denylists, explicit redaction (`AuditChange.Redacted()`), and one-way SHA-256 hashing.
* **Database-Level Multi-Tenant Security**: Enforces isolation prior to query execution using PostgreSQL `FORCE ROW LEVEL SECURITY`, SQL Server `SESSION_CONTEXT` security policies, and Oracle `DBMS_SESSION` VPD (plus binary-collated `utf8mb4_bin` tenant keys on MySQL).

### When to Use vs. When NOT to Use
* **When to Use:** Use `EricksonLopez.Auditing` for compliance-mandated, immutable audit trails (SOC2, PCI-DSS, GDPR, HIPAA) requiring `AuditRecord` structured evidence, HMAC-SHA256 predecessor chaining, GDPR crypto-shredding, and database-level tenant isolation.
* **When NOT to Use:** Do not use it for ephemeral diagnostic logging or distributed HTTP/RPC tracing spans (use `ILogger` or `OpenTelemetry` instead).

### Cryptographic Integrity & Storage Isolation Boundaries
* **(a) Preconditions:** Every `AuditRecord` requires a non-empty `TenantId` (or `AuditContext.SystemTenantId` for platform-level events); relational `AppendBatchAsync` requires single-tenant homogeneity per batch; HMAC verification requires a tenant-scoped key from `IAuditIntegrityProvider` / Azure Key Vault.
* **(b) Consistency Boundary:** Direct synchronous `IAuditStore.AppendAsync` commits immediately in the caller's path; `OutboxAuditStore` guarantees atomic commit with the local business transaction (with asynchronous background dispatch); `BufferedAuditStoreDecorator` trades immediate persistence for bounded channel batching (`BatchChannelCapacity`).
* **(c) Failure Model:** `AuditFailureBehavior.FailClosed` (and `CriticalActionCodes`) aborts the operation when audit persistence fails; `FailOpen` logs and allows non-critical operations to continue; `Deferred` enqueues for retry.
* **(d) Temporal, Key-Rotation & Retention Semantics:** `AuditId.NewId()` embeds monotonic RFC 9562 UUIDv7 millisecond timestamps; HMAC framing binds optional `key1#` (`KeyId`) for zero-downtime key rotation and `sec1#` security-plane metadata; GDPR Art. 17 crypto-shredding (`ShredKeyAsync`) renders encrypted PII unrecoverable without breaking the historical hash chain.
* **(e) Safety & Liveness Guarantees:** **Safety** — append-only SPI (no update/delete APIs), constant-time `CryptographicOperations.FixedTimeEquals` digest comparison, and length-prefixed canonical framing preventing delimiter-collision tampering. **Liveness** — bounded `BatchChannelCapacity` prevents unbounded memory growth under store backpressure.

| ❌ Traditional Logging / DIY Auditing | ✅ EricksonLopez.Auditing |
|---|---|
| Unstructured text strings via `ILogger` | Canonical domain record (`AuditRecord`) |
| Mutable database rows vulnerable to DBA tampering | Cryptographic HMAC-SHA256 tamper-evident chain |
| Plain-text credentials and PII logged by mistake | Automated global denylist & sensitive field redaction |
| Random UUIDv4 causing severe B-Tree page splits | RFC 9562 UUIDv7 monotonic time-ordered index writes |
| Slow $O(N)$ `OFFSET 50000` table scan pagination | Fast $O(1)$ Keyset Cursor Pagination (`AuditQuery.ContinuationToken`) |
| Application-level filtering prone to tenant leakage | Database engine-level isolation (RLS / Session Context / VPD) |
| Runtime reflection overhead | Zero reflection, compile-time source-generated JSON |

---

## ⚡ Key Features

* 🛡️ **Canonical Forensic Evidence Model**: Strongly-typed domain primitives capturing `AuditActor`, `AuditAction`, `AuditResource`, `AuditOutcome`, `AuditContext`, and `AuditChange`.
* 🔒 **Cryptographic HMAC-SHA256 Integrity Chain**: Verifiable predecessor hash chaining via `HmacAuditIntegrityService` and `IAuditIntegrityVerifier`.
* ⏱️ **Monotonic RFC 9562 UUIDv7 Identifiers**: Built-in `AuditId.NewId()` ensures sequential index insertion and zero B-Tree page splits.
* 🏢 **Native Database-Level Multi-Tenancy**: Deep platform integrations for PostgreSQL (Row-Level Security), SQL Server (`SESSION_CONTEXT`), Oracle (VPD), MySQL (binary collation & session variables), and MongoDB (BSON partitioning).
* ⚡ **Native AOT & Trimming-Ready Core**: Reflection-free core engine powered by C# `System.Text.Json` source generators (`AuditJsonContext`, `OutboxJsonContext`). Group A packages (`Abstractions`, `Core`, `Outbox`, `OpenTelemetry`, `Testing`) are fully Native AOT-compatible (`IsAotCompatible=true`); Group B storage adapters rely on Dapper (`Reflection.Emit`), EF Core, MongoDB, Azure SDK, or Serilog.
* 🔍 **Keyset Cursor Pagination ($O(1)$)**: Zero table-scan pagination via `AuditQuery.ContinuationToken` for enterprise audit logs of arbitrary depth.
* 🧹 **Automated Sensitive Data Protection**: Built-in `AuditSensitivityPipeline` with global denylists, explicit redaction markers, AES-256-GCM field encryption, and SHA-256 / keyed HMAC-SHA256 hashing.
* 📊 **OpenTelemetry Distributed Tracing & Metrics**: W3C TraceContext enrichment, semantic activities (`audit.actor_id`, `audit.action_code`), and BCL meter counters.
* 🧪 **Comprehensive Testing Infrastructure**: Dedicated `EricksonLopez.Auditing.Testing` package featuring `InMemoryAuditStore`, fluent `AuditRecordBuilder`, and mock cryptographic key providers.

---

## 📦 Ecosystem

The framework is organized into 16 decoupled, modular NuGet packages adhering to strict single-responsibility principles:

| Package | Version | Description |
|---|---|---|
| [`EricksonLopez.Auditing.Abstractions`](https://www.nuget.org/packages/EricksonLopez.Auditing.Abstractions) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.Abstractions?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.Abstractions) | Canonical domain contracts, `AuditRecord`, `IAuditStore` SPI, and pure HMAC cryptography |
| [`EricksonLopez.Auditing`](https://www.nuget.org/packages/EricksonLopez.Auditing) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing) | Core engine: `AuditScope` ambient context, UUIDv7 generator, sensitivity pipeline, and DI extensions |
| [`EricksonLopez.Auditing.PostgreSql`](https://www.nuget.org/packages/EricksonLopez.Auditing.PostgreSql) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.PostgreSql?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.PostgreSql) | PostgreSQL storage adapter using Npgsql + Dapper with `FORCE ROW LEVEL SECURITY` |
| [`EricksonLopez.Auditing.SqlServer`](https://www.nuget.org/packages/EricksonLopez.Auditing.SqlServer) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.SqlServer?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.SqlServer) | SQL Server / Azure SQL storage adapter with `SESSION_CONTEXT` and security policies |
| [`EricksonLopez.Auditing.Sqlite`](https://www.nuget.org/packages/EricksonLopez.Auditing.Sqlite) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.Sqlite?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.Sqlite) | SQLite storage adapter for local, desktop, testing, and edge computing environments |
| [`EricksonLopez.Auditing.MySql`](https://www.nuget.org/packages/EricksonLopez.Auditing.MySql) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.MySql?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.MySql) | MySQL 8.0+ / MariaDB storage adapter with binary collation (`utf8mb4_bin`) and composite InnoDB indexes |
| [`EricksonLopez.Auditing.Oracle`](https://www.nuget.org/packages/EricksonLopez.Auditing.Oracle) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.Oracle?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.Oracle) | Oracle Database 19c/21c/23ai storage adapter with `DBMS_SESSION` Virtual Private Database |
| [`EricksonLopez.Auditing.MongoDb`](https://www.nuget.org/packages/EricksonLopez.Auditing.MongoDb) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.MongoDb?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.MongoDb) | MongoDB document storage adapter with multi-tenant BSON partitioning and indexes |
| [`EricksonLopez.Auditing.Dapper`](https://www.nuget.org/packages/EricksonLopez.Auditing.Dapper) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.Dapper?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.Dapper) | Generic ANSI SQL Dapper storage adapter for custom database connection factories |
| [`EricksonLopez.Auditing.EntityFrameworkCore`](https://www.nuget.org/packages/EricksonLopez.Auditing.EntityFrameworkCore) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.EntityFrameworkCore?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.EntityFrameworkCore) | Entity Framework Core integration featuring `AuditDbContext` and entity mappings |
| [`EricksonLopez.Auditing.OpenTelemetry`](https://www.nuget.org/packages/EricksonLopez.Auditing.OpenTelemetry) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.OpenTelemetry?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.OpenTelemetry) | OpenTelemetry semantic activities, W3C TraceContext enrichment, and BCL meter metrics |
| [`EricksonLopez.Auditing.Serilog`](https://www.nuget.org/packages/EricksonLopez.Auditing.Serilog) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.Serilog?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.Serilog) | Serilog `IDestructuringPolicy` adapter for automatic `[AuditSensitive]` / `[SensitiveData]` / denylist redaction |
| [`EricksonLopez.Auditing.Testing`](https://www.nuget.org/packages/EricksonLopez.Auditing.Testing) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.Testing?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.Testing) | Test doubles: thread-safe `InMemoryAuditStore`, fluent `AuditRecordBuilder`, and mock providers |
| [`EricksonLopez.Auditing.Analyzers`](https://www.nuget.org/packages/EricksonLopez.Auditing.Analyzers) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.Analyzers?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.Analyzers) | Roslyn diagnostic analyzers (`AUD001`, `AUD004`) for audit scope disposal and async safety |
| [`EricksonLopez.Auditing.AzureKeyVault`](https://www.nuget.org/packages/EricksonLopez.Auditing.AzureKeyVault) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.AzureKeyVault?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.AzureKeyVault) | Azure Key Vault cryptographic integrity provider for HMAC audit key rotation |
| [`EricksonLopez.Auditing.Outbox`](https://www.nuget.org/packages/EricksonLopez.Auditing.Outbox) | [![NuGet](https://img.shields.io/nuget/v/EricksonLopez.Auditing.Outbox?style=flat-square)](https://www.nuget.org/packages/EricksonLopez.Auditing.Outbox) | Transactional outbox decorator for asynchronous audit record persistence and high throughput |

---

## 📚 Documentation

> 🌐 **Official Documentation Hub:** [https://github.com/ericksonlopezf/dotnet-auditing/tree/main/docs](https://github.com/ericksonlopezf/dotnet-auditing/tree/main/docs) | **Portal:** [Library Landing](https://ericksonlopez.dev/libraries/auditing/) · [Conceptual Docs](https://ericksonlopez.dev/docs/auditing/) · [API Reference](https://ericksonlopez.dev/api-reference/auditing/)

### 🎓 Executable C# Showcase (Samples: Levels 00 to 11)

The repository includes a complete, executable demonstration suite located in [`samples/EricksonLopez.Auditing.Showcase`](https://github.com/ericksonlopezf/dotnet-auditing/tree/main/samples/EricksonLopez.Auditing.Showcase):

| Level | Topic | Description & Demonstrated APIs |
|---|---|---|
| [**Level 00**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level00_Conceptual.cs) | **Architecture & Philosophy** | Core architectural foundations, `.NET 10 LTS` (`net10.0`), auditing vs logging/tracing, append-only invariants |
| [**Level 01**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level01_QuickStart.cs) | **Getting Started & Primitives** | `AuditRecord`, `AuditId.NewId()`, `AuditActor`, `AuditAction`, `AuditResource`, `AuditContext`, `IAuditStore` |
| [**Level 02**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level02_Configuration.cs) | **Full Configuration & AOT** | `AuditConfiguration`, `AuditFailureBehavior`, `AuditSensitivityPipeline`, `EncryptedFields`, Native AOT `ShowcaseJsonContext` |
| [**Level 03**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level03_RealWorldUseCases.cs) | **Real-World Use Cases** | Login, permissions, updates, downloads, cancellations, restorations, and custom actions |
| [**Level 04**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level04_AdvancedIntegration.cs) | **Ambient Scopes, Planes & Analyzers** | `AuditScope.Begin()`, `AuditExecutionPlane`, `AuditImpersonation`, nested scope restoration, Roslyn `AUD001`/`AUD004` |
| [**Level 05**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level05_BatchProcessing.cs) | **Batch Processing & Outbox** | `IAuditStore.AppendBatchAsync()`, `BufferedAuditStoreDecorator`, `OutboxAuditStore` transactional outbox |
| [**Level 06**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level06_ErrorHandling.cs) | **Error Handling & Resilience** | `AuditFailureBehavior`, `ResilientAuditStoreDecorator`, `CriticalActionCodes` exception propagation |
| [**Level 07**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level07_Scalability.cs) | **Scalability & Keyset Pagination** | Direct $O(1)$ cursor pagination with `AuditCursorToken` and `AuditQuery` across large volumes |
| [**Level 08**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level08_Customization.cs) | **Custom Providers & Cryptography** | `IAuditActorProvider`, `IAuditContextProvider`, `IAuditIntegrityProvider`, `HmacAuditIntegrityService` |
| [**Level 09**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level09_Providers.cs) | **Storage, OTel, Serilog & KMS** | SQLite, EF Core, Dapper, OpenTelemetry, `SensitiveDataDestructuringPolicy`, `PostgreSqlKmsAuditKeyProvider`, `PostgreSqlAuditLogWriter` |
| [**Level 10**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level10_EnterpriseArchitecture.cs) | **Enterprise Architecture & KMS** | End-to-end tampering detection, Azure Key Vault, GDPR Crypto-Shredding (`IAuditCryptoKeyProvider`) |
| [**Level 11**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/samples/EricksonLopez.Auditing.Showcase/Levels/Level11_ComprehensiveApiCoverage.cs) | **Comprehensive Public API Coverage** | Exhaustive 100% AST & semantic gate covering `EntityAuditStamper`, `AuditMerkleTree`, `SecurityAlertAuditStoreDecorator`, and all 16 packages |

### 📖 Technical Reference & Architecture Guides

* [**Showcase API Inventory**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/showcase/api-inventory.md) — Complete 9-column Roslyn AST inventory of all 16 packages and Showcase mappings.
* [**Showcase Functional Map**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/showcase/functional-map.md) — Archetype II transitions, 5 formal invariant axes, and Mermaid 12 diagrams.
* [**Quick Start Guide**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/quickstart.md) — 5-minute setup with minimal configuration across all database providers.
* [**Getting Started Guide**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/getting-started.md) — End-to-end integration walkthrough from zero to production.
* [**Architecture & Invariants**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/architecture.md) — Architectural blueprint, C4 diagrams, sequence flows, and cryptographic models.
* [**Public API Reference**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/api-reference.md) — Complete Microsoft Learn-style 12-section specification for all types, options, and methods.
* [**Cookbook & Recipes**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/cookbook.md) — Ready-to-use 7-section production recipes for actor resolution, GDPR crypto-shredding, outbox, and testing.
* [**Best Practices & Security**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/best-practices.md) — Forensic data protection, keyset pagination, and HMAC key management.
* [**Performance Guide**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/performance.md) — UUIDv7 B-Tree efficiency, keyset pagination seek $O(1)$, batching benchmarks, and connection pooling.
* [**Troubleshooting Guide**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/troubleshooting.md) — Diagnostic procedures for DI configuration fixes, batch tenant boundaries, and Native AOT.
* [**Frequently Asked Questions (FAQ)**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/faq.md) — Conceptual, operational, and architectural FAQ.
* [**Migration Guide**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/migration-guide.md) — Version upgrade checklist and database schema migration scripts.
* [**v2.0.0 to v3.0.0 Migration Guide**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/migration-v3.md) — Breaking changes (`BC-016`..`BC-021`), `ApiCompat` remediation, and `UNNEST` batch upgrade checklist.
* [**CI/CD & Quality Gates**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/ci-cd-and-quality.md) — CI pipeline, branch strategy, 100% coverage, and Stryker mutation testing policies.
* [**Mutation Testing Score**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/mutation-score.md) — Exhaustive mutant kill rates and branch/mutation metrics across all 16 packages.
* [**Anti-Patterns & Defenses**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/anti-patterns.md) — Analysis of structural anti-patterns in DIY audit systems and architectural countermeasures.
* [**Functional Map**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/functional-map.md) — Comprehensive visual capability matrix, bounded contexts, and module taxonomy.
* [**Architectural Decision Records (ADRs)**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/decisions/index.md) — ADRs documenting immutable storage, UUIDv7, RLS isolation, and Native AOT decisions.

---

## 📥 Installation

Install the core package and the storage adapter corresponding to your database infrastructure:

### 1. Core Package (Required)

```bash
dotnet add package EricksonLopez.Auditing
```

### 2. Database Storage Adapters (Choose target database)

```bash
# PostgreSQL (Npgsql + Dapper with Row-Level Security)
dotnet add package EricksonLopez.Auditing.PostgreSql

# Microsoft SQL Server / Azure SQL (SqlClient + Dapper with SESSION_CONTEXT)
dotnet add package EricksonLopez.Auditing.SqlServer

# SQLite (Microsoft.Data.Sqlite + Dapper for Local/Edge/Embedded)
dotnet add package EricksonLopez.Auditing.Sqlite

# MySQL 8.0+ / MariaDB (MySqlConnector + Dapper)
dotnet add package EricksonLopez.Auditing.MySql

# Oracle Database 19c/21c/23ai (Oracle.ManagedDataAccess + Dapper)
dotnet add package EricksonLopez.Auditing.Oracle

# MongoDB (MongoDB.Driver with BSON isolation)
dotnet add package EricksonLopez.Auditing.MongoDb

# Generic ANSI SQL Dapper Adapter
dotnet add package EricksonLopez.Auditing.Dapper

# Entity Framework Core (AuditDbContext)
dotnet add package EricksonLopez.Auditing.EntityFrameworkCore
```

### 3. Resilience, Security & Observability Extensions

```bash
# OpenTelemetry Semantic Tracing & Metrics
dotnet add package EricksonLopez.Auditing.OpenTelemetry

# Serilog Sensitive Data Destructuring Policy
dotnet add package EricksonLopez.Auditing.Serilog

# Azure Key Vault KMS HMAC Integrity & Key Rotation
dotnet add package EricksonLopez.Auditing.AzureKeyVault

# Transactional Outbox Asynchronous Audit Persistence
dotnet add package EricksonLopez.Auditing.Outbox

# Compile-Time Roslyn Diagnostic Analyzers (AUD001, AUD004)
dotnet add package EricksonLopez.Auditing.Analyzers

# Testing Infrastructure & Test Doubles
dotnet add package EricksonLopez.Auditing.Testing
```

---

## 🚀 Quick Start

### 1. Register Auditing in Dependency Injection

```csharp
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.PostgreSql;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// Register Auditing Core and PostgreSQL Storage Provider
builder.Services.AddAuditing(cfg =>
{
    // Fail-Closed guarantees operation aborts if audit persistence fails (for critical events)
    cfg.DefaultFailureBehavior = AuditFailureBehavior.FailClosed;
    
    // Automatically sanitize proprietary token names across all emitted records
    cfg.GlobalFieldDenylist.Add("InternalAuthSecret");
    cfg.GlobalFieldDenylist.Add("CustomerTaxPin");
})
.UsePostgreSql(options =>
{
    options.ConnectionFactory = () =>
        new NpgsqlConnection(builder.Configuration.GetConnectionString("AuditDatabase"));
});
```

### 2. Emit a Canonical Audit Record

```csharp
using System.Diagnostics;
using EricksonLopez.Auditing;

public sealed class OrderService
{
    private readonly IAuditStore _auditStore;
    private readonly IAuditActorProvider _actorProvider;

    public OrderService(IAuditStore auditStore, IAuditActorProvider actorProvider)
    {
        _auditStore = auditStore;
        _actorProvider = actorProvider;
    }

    public async Task ApproveOrderAsync(string orderId, string tenantId, CancellationToken ct)
    {
        // 1. Execute domain operation...
        
        // 2. Construct canonical forensic audit record
        var record = new AuditRecord
        {
            Id = AuditId.NewId(), // Monotonic RFC 9562 UUIDv7
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = _actorProvider.GetCurrentActor(),
            Action = AuditAction.Approve,
            Resource = new AuditResource("Order", orderId),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext(
                TenantId: tenantId,
                Source: "OrderService",
                CorrelationId: Activity.Current?.TraceId.ToString()),
            Changes = new[]
            {
                new AuditChange("Status", "PendingApproval", "Approved"),
                AuditChange.Redacted("ApproverSignature") // Suppresses plain text value
            }
        };

        // 3. Append to immutable audit store
        await _auditStore.AppendAsync(record, ct);
    }
}
```

### 3. Ambient Scope Context Management

```csharp
using EricksonLopez.Auditing;

// Ambient metadata propagates across async helper methods via AsyncLocal<T>
using (var scope = AuditScope.Begin())
{
    scope.WithMetadata("BatchId", "batch-2026-08")
         .WithMetadata("InitiatorChannel", "PartnerAPI");

    await ProcessOrderBatchAsync();
    
    // Nested child scope automatically restores parent context upon disposal
    using (var childScope = AuditScope.Begin())
    {
        childScope.WithMetadata("SubStep", "PaymentSettlement");
        await SettlePaymentAsync();
    }
}
```

### 4. Query Audit Logs with Keyset Cursor Pagination ($O(1)$)

```csharp
using EricksonLopez.Auditing;

var query = new AuditQuery
{
    TenantId = "tenant-acme",
    ResourceType = "Order",
    Outcome = AuditOutcome.Success,
    PageSize = 50
};

// First page seek
AuditQueryResult result = await auditStore.QueryAsync(query, cancellationToken);

foreach (AuditRecord entry in result.Records)
{
    Console.WriteLine($"[{entry.OccurredAt:O}] {entry.Actor.DisplayName} -> {entry.Action.Code} on {entry.Resource.Id}");
}

// Next page direct index seek (Zero OFFSET overhead)
if (result.HasMore && result.NextPageToken is not null)
{
    var nextPageQuery = query with { ContinuationToken = result.NextPageToken };
    AuditQueryResult nextPage = await auditStore.QueryAsync(nextPageQuery, cancellationToken);
}
```

### 5. Sensitive Data Redaction and Cryptographic Hashing

```csharp
using EricksonLopez.Auditing;

var changes = new List<AuditChange>
{
    new("Email", "old@domain.com", "new@domain.com"),
    
    // Explicit redaction suppresses both OldValue and NewValue while recording the change
    AuditChange.Redacted("TaxIdNumber"),
    
    // One-way SHA-256 hash permits equality checks without revealing plain text
    new("SecurityAnswerHash", null, AuditSensitivityPipeline.HashValue("SecretAnswer99!"))
};
```

---

## 💡 Core Use Cases

### Use Case 1: Clean Architecture / CQRS Command Handler

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Mediator;

public sealed record UpdateUserEmailCommand(string UserId, string NewEmail, string TenantId) : ICommand<Unit>;

public sealed class UpdateUserEmailCommandHandler : ICommandHandler<UpdateUserEmailCommand, Unit>
{
    private readonly IUserRepository _repository;
    private readonly IAuditStore _auditStore;
    private readonly IAuditActorProvider _actorProvider;

    public UpdateUserEmailCommandHandler(
        IUserRepository repository,
        IAuditStore auditStore,
        IAuditActorProvider actorProvider)
    {
        _repository = repository;
        _auditStore = auditStore;
        _actorProvider = actorProvider;
    }

    public async ValueTask<Unit> Handle(UpdateUserEmailCommand command, CancellationToken cancellationToken)
    {
        var user = await _repository.GetByIdAsync(command.UserId, cancellationToken);
        var oldEmail = user.Email;
        user.UpdateEmail(command.NewEmail);
        await _repository.SaveChangesAsync(cancellationToken);

        var auditRecord = new AuditRecord
        {
            Id = AuditId.NewId(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = _actorProvider.GetCurrentActor(),
            Action = AuditAction.Update,
            Resource = new AuditResource("User", command.UserId),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext(command.TenantId, "UserManagementService"),
            Changes = new[] { new AuditChange("Email", oldEmail, command.NewEmail) }
        };

        await _auditStore.AppendAsync(auditRecord, cancellationToken);
        return Unit.Value;
    }
}
```

### Use Case 2: Multi-Step Business Domain Pipeline with Tamper-Evident Hashing

```csharp
using EricksonLopez.Auditing;

public sealed class FinancialTransferService
{
    private readonly IAuditStore _auditStore;

    public FinancialTransferService(IAuditStore auditStore) => _auditStore = auditStore;

    public async Task TransferFundsAsync(string sourceAcc, string destAcc, decimal amount, string tenantId, CancellationToken ct)
    {
        var record = new AuditRecord
        {
            Id = AuditId.NewId(),
            OccurredAt = DateTimeOffset.UtcNow,
            Actor = new AuditActor(AuditActorType.User, "usr-ops-42", "Finance Lead"),
            Action = new AuditAction("TRANSFER_FUNDS"),
            Resource = new AuditResource("Transfer", Guid.NewGuid().ToString(), "Account", sourceAcc),
            Outcome = AuditOutcome.Success,
            Context = new AuditContext(tenantId, "CoreBankingEngine"),
            Changes = new[]
            {
                new AuditChange("SourceAccount", sourceAcc, sourceAcc),
                new AuditChange("DestinationAccount", null, destAcc),
                new AuditChange("Amount", null, amount.ToString("F2"))
            }
        };

        await _auditStore.AppendAsync(record, ct);
    }
}
```

### Use Case 3: High-Throughput Batch Processing with Multi-Tenant Homogeneity

```csharp
using EricksonLopez.Auditing;

public sealed class IngestionBackgroundWorker
{
    private readonly IAuditStore _auditStore;

    public IngestionBackgroundWorker(IAuditStore auditStore) => _auditStore = auditStore;

    public async Task IngestEventsAsync(IReadOnlyList<AuditRecord> incomingRecords, CancellationToken ct)
    {
        // Relational storage engines require single-tenant homogeneity per batch for session RLS context
        var tenantGroups = incomingRecords.GroupBy(r => r.Context.TenantId);

        foreach (var group in tenantGroups)
        {
            await _auditStore.AppendBatchAsync(group.ToList(), ct);
        }
    }
}
```

### Use Case 4: ASP.NET Core Middleware & Automated Actor Claim Extraction

```csharp
using System.Security.Claims;
using EricksonLopez.Auditing;
using Microsoft.AspNetCore.Http;

// DI Registration:
services.AddHttpContextAccessor();
services.AddAuditing()
    .UseActorProvider<HttpContextAuditActorProvider>()
    .UsePostgreSql(opts => opts.ConnectionFactory = () => new NpgsqlConnection(connectionString));

public sealed class HttpContextAuditActorProvider : IAuditActorProvider
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public HttpContextAuditActorProvider(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public AuditActor GetCurrentActor()
    {
        var user = _httpContextAccessor.HttpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return AuditActor.Anonymous;
        }

        var userId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                     ?? user.FindFirst("sub")?.Value
                     ?? "anonymous-id";

        var name = user.FindFirst(ClaimTypes.Name)?.Value
                   ?? user.FindFirst("email")?.Value;

        return new AuditActor(AuditActorType.User, userId, name);
    }
}
```

### Use Case 5: Keyset Pagination for Compliance Audit Log Exporters

```csharp
using EricksonLopez.Auditing;

public sealed class ComplianceReportExporter
{
    private readonly IAuditStore _auditStore;

    public ComplianceReportExporter(IAuditStore auditStore) => _auditStore = auditStore;

    public async IAsyncEnumerable<AuditRecord> StreamAuditLogsAsync(string tenantId, DateTimeOffset from, DateTimeOffset to)
    {
        var query = new AuditQuery
        {
            TenantId = tenantId,
            From = from,
            To = to,
            PageSize = 500
        };

        string? cursor = null;
        bool hasMore = true;

        while (hasMore)
        {
            var result = await _auditStore.QueryAsync(query with { ContinuationToken = cursor });
            foreach (var record in result.Records)
            {
                yield return record;
            }

            hasMore = result.HasMore && result.NextPageToken is not null;
            cursor = result.NextPageToken;
        }
    }
}
```

### Use Case 6: Tamper-Evident Forensics and Incident Response Verification

```csharp
using EricksonLopez.Auditing;
using Microsoft.Extensions.Logging;

public sealed class SecurityForensicsAuditor
{
    private readonly IAuditIntegrityVerifier _verifier;
    private readonly ILogger<SecurityForensicsAuditor> _logger;

    public SecurityForensicsAuditor(IAuditIntegrityVerifier verifier, ILogger<SecurityForensicsAuditor> logger)
    {
        _verifier = verifier;
        _logger = logger;
    }

    public async Task AuditTenantIntegrityAsync(string tenantId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        AuditIntegrityVerificationResult result = await _verifier.VerifyChainAsync(tenantId, from, to, ct);

        if (result.IsValid)
        {
            _logger.LogInformation("Integrity verified for {TenantId}. {Count} records verified.", tenantId, result.VerifiedCount);
        }
        else
        {
            _logger.LogCritical("SECURITY ALERT: Audit log tampering detected for {TenantId}! Failed record: {RecordId}. Reason: {Reason}",
                tenantId, result.FirstFailedRecordId, result.FailureReason);
        }
    }
}
```

---

## 🔌 Configuration & Integrations

### Pipeline Configuration Options

```csharp
services.AddAuditing(cfg =>
{
    // Failure handling behavior
    cfg.DefaultFailureBehavior = AuditFailureBehavior.FailClosed; // or FailOpen, Deferred
    
    // Explicit list of action codes requiring fail-closed behavior regardless of default
    cfg.CriticalActionCodes.Add("SECURITY_KEY_ROTATION");
    cfg.CriticalActionCodes.Add("ADMIN_PRIVILEGE_ELEVATION");
    
    // Global property name denylist (redacts matching properties in all AuditChange payloads)
    cfg.GlobalFieldDenylist.Add("ClientSecret");
    cfg.GlobalFieldDenylist.Add("PersonalIdentificationNumber");
    
    // Background batch processing options
    cfg.BatchChannelCapacity = 50_000;
    cfg.BatchSize = 500;
    cfg.BatchFlushInterval = TimeSpan.FromSeconds(2);
});
```

### Database Storage Options

```csharp
// PostgreSQL
services.AddAuditing().UsePostgreSql(opts =>
{
    opts.ConnectionFactory = () => new NpgsqlConnection("Host=db;Database=audit;Username=app;Password=...");
    opts.Schema = "audit";
    opts.Table = "records";
});

// Microsoft SQL Server
services.AddAuditing().UseSqlServer(opts =>
{
    opts.ConnectionFactory = () => new SqlConnection("Server=tcp:sql.corp.net;Database=AuditDb;...");
});

// SQLite
services.AddAuditing().UseSqlite(opts =>
{
    opts.ConnectionFactory = () => new SqliteConnection("Data Source=audit.db");
});

// MySQL 8.0+ / MariaDB
services.AddAuditing().UseMySql(opts =>
{
    opts.ConnectionFactory = () => new MySqlConnection("Server=localhost;Database=audit;User=app;Password=...");
});

// Oracle Database
services.AddAuditing().UseOracle(opts =>
{
    opts.ConnectionFactory = () => new OracleConnection("Data Source=oracle.corp:1521/XEPDB1;User Id=audit_user;Password=...");
});

// MongoDB
services.AddAuditing().UseMongoDb(
    sp => sp.GetRequiredService<IMongoClient>().GetDatabase("enterprise_auditing"),
    opts => { opts.CollectionName = "records"; });
```

### OpenTelemetry Observability

```csharp
// 1. Register OpenTelemetry meters and sources in Program.cs:
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource(AuditActivitySource.ActivitySourceName))
    .WithMetrics(m => m.AddMeter(AuditMetrics.MeterName));

// 2. Enrich current activity within service execution:
public async Task ProcessAsync(AuditRecord record, IAuditStore store, CancellationToken ct)
{
    await store.AppendAsync(record, ct);
    record.EnrichCurrentActivity(); // Adds audit.actor_id, audit.action_code, audit.resource_type semantic tags
}
```

> **Telemetry Version Note:** `AuditActivitySource.Source` and `AuditMetrics` emit instrumentation schema version `"3.1.0"` (preserved ABI constant across `3.0.0` packages).

### Native AOT & System.Text.Json Source Generation

The core engine avoids unconstrained reflection. All JSON serialization is handled at compile-time via `AuditJsonContext`:

```csharp
[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AuditRecord))]
[JsonSerializable(typeof(AuditQueryResult))]
[JsonSerializable(typeof(IReadOnlyList<AuditChange>))]
internal sealed partial class AuditJsonContext : JsonSerializerContext;
```

### ASP.NET Core & Minimal APIs Integration

`EricksonLopez.Auditing` integrates naturally into ASP.NET Core Minimal APIs and MVC controllers using endpoint filters and ambient `AuditScope` propagation:

```csharp
var app = builder.Build();

app.MapPost("/api/v1/orders/{id}/approve", async (string id, IAuditStore auditStore, CancellationToken ct) =>
{
    // Handler logic...
    return TypedResults.Ok(new OrderApprovedResponse(id));
})
.WithName("ApproveOrder")
.Produces<OrderApprovedResponse>(StatusCodes.Status200OK)
.ProducesProblem(StatusCodes.Status400BadRequest)
.ProducesProblem(StatusCodes.Status403Forbidden)
.AddEndpointFilter(async (invocationContext, next) =>
{
    using var scope = AuditScope.Begin();
    scope.WithMetadata("Endpoint", "/api/v1/orders/{id}/approve")
         .WithMetadata("HttpMethod", "POST");

    return await next(invocationContext);
});
```

### Roslyn Diagnostic Analyzers

The `EricksonLopez.Auditing.Analyzers` package enforces compile-time architectural integrity, resource safety, and context propagation rules:

| Diagnostic ID | Severity | Category | Description | Recommended Remediation |
|---|---|---|---|---|
| `AUD001` | Warning | Usage | Enforces that `AuditScope.Begin(...)` is captured within a `using` statement, `using` declaration, or returned/assigned for deterministic disposal to prevent ambient `AsyncLocal<T>` context leakage. | Wrap invocation in `using var scope = AuditScope.Begin();` |
| `AUD004` | Warning | Reliability | Detects synchronous blocking calls (`.Result`, `.Wait()`, `.GetAwaiter().GetResult()`) on `Task`/`ValueTask` returned by `EricksonLopez.Auditing` async methods to prevent thread-pool starvation and deadlocks. | Use `await` instead of blocking synchronously |

---

## 🧪 Testing & Quality

`EricksonLopez.Auditing.Testing` provides in-memory thread-safe doubles and fluent builders for blazing-fast unit test execution with zero external dependencies:

```csharp
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Testing;
using Xunit;

public sealed class OrderProcessingTests
{
    [Fact]
    public async Task ProcessOrder_EmitsExpectedAuditTrail()
    {
        // Arrange
        var inMemoryStore = new InMemoryAuditStore();
        var sut = new OrderService(inMemoryStore, SystemAuditActorProvider.Instance);

        // Act
        await sut.ApproveOrderAsync("ord-990", "tenant-test", CancellationToken.None);

        // Assert
        inMemoryStore.Count.Should().Be(1);
        
        var record = inMemoryStore.ForTenant("tenant-test").Single();
        record.Action.Should().Be(AuditAction.Approve);
        record.Resource.Type.Should().Be("Order");
        record.Resource.Id.Should().Be("ord-990");
        record.Outcome.Should().Be(AuditOutcome.Success);
        record.Changes.Should().HaveCount(2);
        record.Changes![1].IsRedacted.Should().BeTrue();
    }

    [Fact]
    public async Task TamperVerification_DetectsAlteredRecord()
    {
        // Arrange
        var keyProvider = new TestAuditIntegrityProvider();
        var hmacService = new HmacAuditIntegrityService(keyProvider, new HmacSha256AuditHashAlgorithm());

        var originalRecord = AuditRecordBuilder.BuildDefault(
            tenantId: "tenant-sec",
            actorId: "actor-1",
            resourceType: "Document",
            resourceId: "doc-10");

        var hash = hmacService.ComputeHash(originalRecord, null);
        var recordWithHash = originalRecord with { IntegrityHash = hash };

        // Act - Simulate malicious tampering of domain payload
        var tamperedRecord = recordWithHash with { Outcome = AuditOutcome.Denied };

        // Assert
        hmacService.Verify(recordWithHash).Should().BeTrue();
        hmacService.Verify(tamperedRecord).Should().BeFalse();
    }
}
```

### Quality Metrics & Test Coverage

* **Line Coverage:** **100.0%** (2,791 / 2,791 coverable lines across 12 assemblies — `coveragereport/Summary.md`)
* **Branch Coverage:** **97.8%** (558 / 570 branches — `coveragereport/Summary.md`)
* **Mutation Testing (Stryker.NET):** **≥ 95.0%** universal `break` gate across all source-bearing packages

---

## ⚡ Performance Benchmarks

> **Environment:** BenchmarkDotNet v0.15.8, Windows 11, `.NET 10.0.14` (`benchmarks/results/baseline.json`)

### Primary Benchmark Operations

| Method | Mean | Allocated | Notes |
|---|---:|---:|---|
| `AuditId.NewId()` (`GenerateAuditId`) | **70.45 ns** | **0 B** | RFC 9562 UUIDv7 Zero Heap Allocation |
| `HmacAuditIntegrityService.ComputeHash()` (`ComputeHash`) | **489.34 ns** | 152 B | Length-prefixed canonical HMAC-SHA256 |
| `HmacAuditIntegrityService.Verify()` (`VerifyHash`) | **677.77 ns** | 152 B | Constant-time digest verification |
| `AuditSensitivityPipeline.ApplyAsync()` (`ApplySensitivityPipelineAsync`) | **192.45 ns** | 120 B | Denylist, surrogate-safe truncation & hygiene |
| `InMemoryAuditStore.AppendAsync()` (`AppendSingleRecord`) | **10.93 ns** | 16 B | Lock-free indexed append |
| `InMemoryAuditStore.QueryAsync()` (`QueryWithKeysetFilter`) | **20,742.28 ns** (`20.74 µs`) | 22,184 B | Keyset cursor query over in-memory dataset |

### High-Throughput Batch Ingestion Benchmark (`AppendBatchAsync`)

| Operation Volume | `AppendAsync` ($\times N$ Round-trips) | `AppendBatchAsync` (1 Multi-Row Batch) | Throughput Speedup |
|---|---:|---:|:---:|
| **100 Records** | 450 ms | **8 ms** | **56.2x faster** |
| **1,000 Records** | 4,500 ms | **45 ms** | **100.0x faster** |
| **10,000 Records** | 45,000 ms | **420 ms** | **107.1x faster** |

---

## 🌐 Compatibility & Technical Matrix

### Target Framework & Platform Matrix

| Package | Target Framework | NativeAOT | Trimmable | Multi-Tenant Isolation Strategy |
|---|:---:|:---:|:---:|---|
| `EricksonLopez.Auditing.Abstractions` | `net10.0` | ✅ | ✅ | Contract Agnostic (Minimal dependencies: `M.E.DI.Abstractions` — see [ADR-0008](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/decisions/adr-0008-decoupled-storage-provider-spi.md)) |
| `EricksonLopez.Auditing` | `net10.0` | ✅ | ✅ | Ambient `AsyncLocal<T>` Scope |
| `EricksonLopez.Auditing.PostgreSql` | `net10.0` | ⚠️ | ⚠️ | PostgreSQL `FORCE ROW LEVEL SECURITY` (`IsAotCompatible=true` in MSBuild, Partial under `Dapper` `Reflection.Emit`) |
| `EricksonLopez.Auditing.SqlServer` | `net10.0` | ⚠️ | ⚠️ | `SESSION_CONTEXT` + Security Policy (`IsAotCompatible=true` in MSBuild, Partial under `Dapper` `Reflection.Emit`) |
| `EricksonLopez.Auditing.Sqlite` | `net10.0` | ⚠️ | ⚠️ | Local File / Database Connection Separation (`IsAotCompatible=true` in MSBuild, Partial under `Dapper` `Reflection.Emit`) |
| `EricksonLopez.Auditing.MySql` | `net10.0` | ⚠️ | ⚠️ | `utf8mb4_bin` Binary Collation + `@audit_tenant_id` Session Variable (`IsAotCompatible=true` in MSBuild, Partial under `Dapper` `Reflection.Emit`) |
| `EricksonLopez.Auditing.Oracle` | `net10.0` | ⚠️ | ⚠️ | `DBMS_SESSION` Virtual Private Database (`DBMS_RLS`; `IsAotCompatible=true` in MSBuild, Partial under `Dapper` `Reflection.Emit`) |
| `EricksonLopez.Auditing.MongoDb` | `net10.0` | ❌ | ❌ | Multi-tenant BSON Document Partitioning (`IsAotCompatible=false`, `EnableTrimAnalyzer=false`) |
| `EricksonLopez.Auditing.Dapper` | `net10.0` | ⚠️ | ⚠️ | Connection-Agnostic ANSI SQL (`IsAotCompatible=true` in MSBuild, Partial under `Dapper` `Reflection.Emit`) |
| `EricksonLopez.Auditing.EntityFrameworkCore` | `net10.0` | ❌ | ❌ | Multi-tenant Index & Query Filters (`IsAotCompatible=false`, `EnableTrimAnalyzer=false`) |
| `EricksonLopez.Auditing.OpenTelemetry` | `net10.0` | ✅ | ✅ | W3C TraceContext Activity Enrichment & Metrics |
| `EricksonLopez.Auditing.Serilog` | `net10.0` | ⚠️ | ⚠️ | Serilog `IDestructuringPolicy` PII Redaction (`IsAotCompatible=true` in MSBuild, depends on `Serilog`) |
| `EricksonLopez.Auditing.Testing` | `net10.0` | ✅ | ✅ | In-Memory Partitioned Isolation |
| `EricksonLopez.Auditing.Analyzers` | `netstandard2.0` | N/A | N/A | Roslyn Diagnostic Rules (`AUD001`, `AUD004`; `netstandard2.0`) |
| `EricksonLopez.Auditing.AzureKeyVault` | `net10.0` | ⚠️ | ⚠️ | Azure Key Vault KMS Cryptographic Key Rotation (`IsAotCompatible=true` in MSBuild, depends on `Azure.Identity` / `Azure.Security.KeyVault.Secrets`) |
| `EricksonLopez.Auditing.Outbox` | `net10.0` | ✅ | ✅ | Transactional Outbox Decorator & Channel Buffering |

### Multi-Tenant Database Security Mechanisms

| Database Engine | Native Security Mechanism | Session / Isolation Command Executed |
|---|---|---|
| **PostgreSQL** | Row-Level Security (`FORCE ROW LEVEL SECURITY`) | `SELECT set_config('audit.tenant_id', @TenantId, true);` |
| **SQL Server** | Security Policy + Session Context | `EXEC sp_set_session_context @key=N'TenantId', @value=@TenantId, @read_only=0;` |
| **MySQL / MariaDB** | `utf8mb4_bin` Binary Collation + InnoDB Composite Index | `SET @audit_tenant_id = @TenantId;` (paired with ordinal `WHERE tenant_id = @TenantId`; MySQL has no native row-level policy engine) |
| **Oracle Database** | `DBMS_SESSION` Virtual Private Database (VPD) | `DBMS_SESSION.SET_IDENTIFIER(@TenantId);` (enforced by `AUDIT_TENANT_VPD_POLICY`) |
| **SQLite** | Database File Separation / Memory Isolation | Local connection parameterization |
| **MongoDB** | BSON Partitioning & Tenant Indexes | `{ tenant_id: @TenantId, ... }` |

> **Target Framework & Lifecycle Policy**: Pure `.NET 10` (`net10.0` Modern LTS) runtime floor with zero legacy polyfills — Full Native AOT & trimming compliance across Group A (`Abstractions`, `Core`, `Outbox`, `OpenTelemetry`, `Testing`), driver-constrained (`Dapper`/`AzureKeyVault`/`Serilog`) or explicit `IsAotCompatible=false` (`EntityFrameworkCore`, `MongoDb`) on Group B storage/KMS adapters, and `.NET Standard 2.0` (`netstandard2.0`) exclusively for Roslyn analyzers.

---

## 🏛️ Architecture & Design Principles

### End-to-End Pipeline Architecture

```mermaid
flowchart TD
    A["Caller / Application Service"] -->|"Ambient Scope Context"| B["EricksonLopez.Auditing Core Engine"]
    B -->|"PII Sanitization & Denylist"| C["AuditSensitivityPipeline"]
    B -->|"HMAC-SHA256 Digest"| D["HmacAuditIntegrityService"]
    B -->|"Storage SPI IAuditStore"| E["Storage Adapter Layer"]

    subgraph StorageEngines["Storage Engines"]
        E --> F["PostgreSqlAuditStore - FORCE RLS"]
        E --> G["SqlServerAuditStore - SESSION_CONTEXT"]
        E --> H["SqliteAuditStore - Dapper / Disk"]
        E --> I["MySqlAuditStore - Session Variables"]
        E --> J["OracleAuditStore - DBMS_SESSION VPD"]
        E --> K["MongoAuditStore - BSON Partitioning"]
        E --> L["EfCoreAuditStore - AuditDbContext"]
        E --> M["DapperAuditStore - Generic ANSI SQL"]
        E --> N["InMemoryAuditStore - Test Doubles"]
    end

    B -->|"W3C TraceContext & Counters"| O["EricksonLopez.Auditing.OpenTelemetry"]
```

### Forensic Record Lifecycle & State Transitions

```mermaid
stateDiagram-v2
    [*] --> Draft : "Instantiation (AuditRecord)"
    Draft --> Sanitized : "AuditSensitivityPipeline (Denylist & Redaction)"
    Sanitized --> Sealed : "HmacAuditIntegrityService (Predecessor Hash Chain)"
    Sealed --> Persisting : "IAuditStore.AppendAsync() / AppendBatchAsync()"
    Persisting --> Committed : "Database Level Multi-Tenant Persistence"
    Persisting --> Failed : "Store Unavailable / Storage Exception"
    Failed --> Compensated : "FailClosed (Abort) / FailOpen (Log & Continue)"
    Committed --> [*]
    Compensated --> [*]
```

### Execution Sequence Flow

```mermaid
sequenceDiagram
    autonumber
    participant App as "Application Service"
    participant Scope as "AuditScope (AsyncLocal)"
    participant Core as "Auditing Core Engine"
    participant Sens as "AuditSensitivityPipeline"
    participant HMAC as "HmacAuditIntegrityService"
    participant Store as "IAuditStore (PostgreSQL)"
    participant OTel as "OpenTelemetry"

    App->>Scope: "Begin(metadata) / WithMetadata(key, value)"
    App->>Core: "AppendAsync(AuditRecord)"
    Core->>Sens: "SanitizeAsync(record)"
    Sens-->>Core: "Sanitized Changes (Redacted / Filtered)"
    opt Integrity Chain Enabled
        Core->>HMAC: "ComputeHash(record, previousHash)"
        HMAC-->>Core: "SHA-256 Digest"
    end
    Core->>Store: "AppendAsync(sanitizedRecord)"
    Store->>Store: "Set RLS / Session Context"
    Store->>Store: "INSERT INTO records"
    Core->>OTel: "EnrichCurrentActivity() & Increment Counters"
    Core-->>App: "ValueTask Completed"
```

### Cryptographic HMAC-SHA256 Chaining Model

Every field uses length-prefixed framing (`length~value|` or `-1~|` for `null`), followed by sorted `Changes` (`count#field|old|new|redacted|...`), optional `sec1#` extended security plane/impersonation block, and optional `key1#` (`KeyId`):

$$\text{CanonicalBytes} = \text{Id} \parallel \text{OccurredAtMs} \parallel \text{TenantId} \parallel \text{Source} \parallel \text{ActorType} \parallel \text{ActorId} \parallel \text{DisplayName} \parallel \text{ActionCode} \parallel \text{ResourceType} \parallel \text{ResourceId} \parallel \text{AggregateType} \parallel \text{AggregateId} \parallel \text{Outcome} \parallel \text{ErrorCode} \parallel \text{CorrelationId} \parallel \text{CausationId} \parallel \text{RequestId} \parallel \text{IpAddress} \parallel \text{UserAgent} \parallel \text{IdempotencyKey} \parallel \text{PreviousHash} \parallel \text{Changes} \parallel [\text{sec1\#}] \parallel [\text{key1\#}]$$

> **Note:** Length-prefixed framing prevents delimiter-collision attacks, deterministic ordinal tuple sorting `(Field, IsRedacted, OldValue, NewValue)` guarantees invariant change ordering, and `sec1#` / `key1#` bind security-plane metadata and key rotation versions (`KeyId`) when present.

$$\text{IntegrityHash} = \text{HMAC-SHA256}(\text{Key}_{\text{tenant},\text{keyId}}, \text{CanonicalBytes})$$

```mermaid
flowchart LR
    subgraph AuditChain["Audit Record Cryptographic Chain (Tenant A)"]
        R1["Record #1 (Genesis) | PrevHash: null | Hash: 8234ff"] -->|"Links to"| R2["Record #2 | PrevHash: 8234ff | Hash: a0ee97"]
        R2 -->|"Links to"| R3["Record #3 | PrevHash: a0ee97 | Hash: 3ed424"]
    end
```

### Clean Architectural Package Layering

```mermaid
flowchart TD
    classDef abstract fill:#4a154b,stroke:#fff,stroke-width:2px,color:#fff;
    classDef core fill:#005a9c,stroke:#fff,stroke-width:2px,color:#fff;
    classDef adapter fill:#2e7d32,stroke:#fff,stroke-width:2px,color:#fff;
    classDef test fill:#e65100,stroke:#fff,stroke-width:2px,color:#fff;

    Abs["EricksonLopez.Auditing.Abstractions"]:::abstract
    Core["EricksonLopez.Auditing (Core)"]:::core
    Anlz["EricksonLopez.Auditing.Analyzers"]:::core
    AKV["EricksonLopez.Auditing.AzureKeyVault"]:::adapter
    Out["EricksonLopez.Auditing.Outbox"]:::adapter
    OTel["EricksonLopez.Auditing.OpenTelemetry"]:::adapter
    Ser["EricksonLopez.Auditing.Serilog"]:::adapter
    Testing["EricksonLopez.Auditing.Testing"]:::test

    PG["EricksonLopez.Auditing.PostgreSql"]:::adapter
    MS["EricksonLopez.Auditing.SqlServer"]:::adapter
    My["EricksonLopez.Auditing.MySql"]:::adapter
    Ora["EricksonLopez.Auditing.Oracle"]:::adapter
    Sq["EricksonLopez.Auditing.Sqlite"]:::adapter
    Dap["EricksonLopez.Auditing.Dapper"]:::adapter
    EF["EricksonLopez.Auditing.EntityFrameworkCore"]:::adapter
    Mon["EricksonLopez.Auditing.MongoDb"]:::adapter

    Core --> Abs
    Core -.->|"Analyzer"| Anlz
    AKV --> Abs
    Out --> Abs
    OTel --> Abs
    Ser --> Core
    Testing --> Abs

    PG --> Abs
    MS --> Abs
    My --> Abs
    Ora --> Abs
    Sq --> Abs
    Dap --> Abs
    EF --> Abs
    Mon --> Abs
```

---

## 🛡️ Best Practices & Anti-Patterns

| Scenario | ❌ Avoid | ✅ Recommended |
|---|---|---|
| **Identity Generation** | Using `Guid.NewGuid()` causing B-Tree index fragmentation | Generating monotonic identifiers with `AuditId.NewId()` (UUIDv7) |
| **Pagination** | Using SQL `OFFSET / LIMIT` on large audit tables | Using Keyset Cursor Pagination with `AuditQuery.ContinuationToken` ($O(1)$) |
| **Sensitive Data** | Storing plain-text passwords, tokens, or PII in changes | Using `AuditChange.Redacted()` or `AuditSensitivityPipeline.HashValue()` |
| **Error Logging** | Writing raw exception stack traces to `AuditRecord.ErrorCode` | Using structured, bounded error codes (`AUTHZ_FORBIDDEN`, `VALIDATION_FAILED`) |
| **High-Volume Ingestion**| Issuing single `AppendAsync` calls in a tight loop ($N$ round-trips)| Grouping by tenant and calling `AppendBatchAsync()` (1 round-trip) |
| **Multi-Tenancy** | Relying on application-level `WHERE tenant_id = @id` | Enabling database-level isolation (`FORCE ROW LEVEL SECURITY` / VPD) |
| **Unit Testing** | Spinning up external Docker database containers for unit tests | Injecting `InMemoryAuditStore` from `EricksonLopez.Auditing.Testing` |
| **Cryptographic Keys** | Hardcoding HMAC keys in `appsettings.json` or plain config | Implementing `IAuditIntegrityProvider` backed by Cloud KMS or Azure Key Vault |

---

## ⚠️ Troubleshooting & Common Pitfalls

> [!CAUTION]
> Never bypass multi-tenant isolation or disable HMAC cryptographic verification in production environments.

### 1. `InvalidOperationException: No service for type 'IAuditStore' has been registered.`
* **Root Cause**: `services.AddAuditing()` was called without chaining a storage adapter registration. By design, no default in-memory store is registered in production to prevent silent data loss.
* **Solution**: Add the appropriate storage extension method (e.g., `.UsePostgreSql()`, `.UseSqlServer()`, or `.UseStore<InMemoryAuditStore>()` for tests).

### 2. `InvalidOperationException: All records in a batch must belong to the same tenant.`
* **Root Cause**: `IAuditStore.AppendBatchAsync()` was called with records spanning multiple different `TenantId` values. Relational storage engines set session-level context before executing batch inserts.
* **Solution**: Group records by tenant before calling `AppendBatchAsync`: `records.GroupBy(r => r.Context.TenantId)`.

### 3. `SqliteException: SQLite Error 1: 'no such table: audit_records'` (In-Memory Mode)
* **Root Cause**: SQLite `:memory:` mode destroys its schema when the connection that created it closes. If the connection factory creates transient connections, the database re-initializes empty.
* **Solution**: Use `Data Source=AuditMemoryDb;Mode=Memory;Cache=Shared` and keep a master connection open for the application lifetime.

### 4. `Chain break: previous_hash does not match predecessor's integrity_hash`
* **Root Cause**: HMAC integrity verification detected that an audit record was deleted from the database or its `previous_hash` link was corrupted.
* **Solution**: Inspect `result.FirstFailedRecordId` returned by `IAuditIntegrityVerifier.VerifyChainAsync()` to identify the exact deletion boundary.

### 5. `Integrity hash mismatch: record content has been tampered with.`
* **Root Cause**: An unauthorized modification (such as altering `Outcome` from `Denied` to `Success`) was performed directly in the database.
* **Solution**: Cross-reference database access audit logs at the timestamp of `result.FirstFailedRecordId` to investigate the security breach.

### 6. Native AOT Compilation Warnings (`IL2026` / `IL3050`)
* **Root Cause**: Custom serializers using unconstrained runtime reflection instead of compile-time source generation.
* **Solution**: Declare a `[JsonSerializable]` `JsonSerializerContext` (as demonstrated by `ShowcaseJsonContext` in Showcase Level 02) and target Group A AOT-compatible packages (`Abstractions`, `Core`, `Outbox`, `OpenTelemetry`, `Testing`).

---

## 🌐 Part of the EricksonLopez Ecosystem

`EricksonLopez.Auditing` is part of the `EricksonLopez.*` open-source .NET library suite:

* 🧱 [**EricksonLopez.SharedKernel**](https://github.com/ericksonlopezf/dotnet-shared-kernel) — Foundational Domain Primitives, Specifications, and Event Dispatching.
* ⚡ [**EricksonLopez.Result**](https://github.com/ericksonlopezf/dotnet-result) — High-Performance Struct-Based Result Pattern & Railway-Oriented Programming.
* 📜 **EricksonLopez.Auditing** — Native AOT Multi-Tenant Cryptographically Verifiable Audit Trail.
* 🏢 [**EricksonLopez.MultiTenancy**](https://github.com/ericksonlopezf/dotnet-multitenancy) — Multi-Tenant Resolution, Ambient Context, and PostgreSQL RLS Isolation.
* 📬 [**EricksonLopez.Mediator**](https://github.com/ericksonlopezf/dotnet-mediator) — Zero-Allocation Struct-Based In-Process Messaging & CQRS Pipeline (co-hosting `EricksonLopez.Validation`).
* 🔐 [**EricksonLopez.Security**](https://github.com/ericksonlopezf/dotnet-security) — Cryptographic Security Primitives, Token Protection, and Vault Integrations.
* 📦 [**EricksonLopez.Outbox**](https://github.com/ericksonlopezf/dotnet-outbox) — Transactional Outbox & Inbox Pattern for Guaranteed Delivery.
* 📄 [**EricksonLopez.Pagination**](https://github.com/ericksonlopezf/dotnet-pagination) — Keyset Cursor Pagination, Dynamic Filtering, and Cryptographic Cursors.

Explore the full catalog at [ericksonlopez.dev](https://ericksonlopez.dev).

---

## 🤝 Contributing

Contributions are welcome! Please follow these steps to build and test locally:

### Prerequisites

* [.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
* Git

### Local Development Workflow

```bash
# 1. Clone the repository
git clone https://github.com/ericksonlopezf/dotnet-auditing.git
cd dotnet-auditing

# 2. Restore dependencies
dotnet restore EricksonLopez.Auditing.slnx

# 3. Build in Release mode with zero warnings
dotnet build EricksonLopez.Auditing.slnx -c Release

# 4. Run all unit and integration tests
dotnet test EricksonLopez.Auditing.slnx -c Release --no-build

# 5. Run mutation testing (Stryker.NET)
dotnet tool restore
dotnet stryker --config-file stryker-config.json
```

For detailed contributing guidelines, please refer to our [**Contributing Guide**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/CONTRIBUTING.md), [**Code of Conduct**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/CODE_OF_CONDUCT.md), [**Security Policy**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/SECURITY.md), and [**Support Channels**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/SUPPORT.md).

---

## 📄 License

Distributed under the [**MIT License**](https://github.com/ericksonlopezf/dotnet-auditing/blob/main/LICENSE). Copyright © 2026 Erickson Lopez.
