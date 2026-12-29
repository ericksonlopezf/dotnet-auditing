# Performance & Optimization Guide: EricksonLopez.Auditing

Techniques, measured BenchmarkDotNet profiles, and engineering best practices to maximize throughput, minimize database I/O, and preserve cryptographic integrity at scale in `EricksonLopez.Auditing`.

---

## 1. Monotonic Identifiers: `AuditId.NewId()` vs `Guid.NewGuid()`

| Metric | `Guid.NewGuid()` (UUIDv4) | `AuditId.NewId()` (UUIDv7 - RFC 9562) |
| :--- | :--- | :--- |
| **Ordering** | Completely random | Monotonically time-ordered |
| **Index Insert Location** | Arbitrary index page | Always at the tail end of index |
| **B-Tree Page Splits** | **High** (causes fragmentation and heavy disk writes) | **Zero** (equivalent to auto-increment append) |
| **Distributed Uniqueness** | Global | Global (Timestamp + Random bits) |

**Rule:** Always use `AuditId.NewId()` for audit record creation.

---

## 2. Measured BenchmarkDotNet Microbenchmarks

> **Artifact Sources:**
> - Regression Baseline (`benchmarks/results/baseline.json`): CI regression baseline budgets (`GeneratedAt: 2026-12-13T15:00:00Z`, `MeanNs` and `AllocatedBytes` across 6 benchmark methods; no embedded `Environment` metadata object).
> - Committed BDN Disk Artifact (`benchmarks/EricksonLopez.Auditing.Benchmarks/BenchmarkDotNet.Artifacts/results/EricksonLopez.Auditing.Benchmarks.HmacIntegrityBenchmarks-report-github.md`): BenchmarkDotNet v0.15.8, `Windows 11 (10.0.26200.9168/25H2/2025Update/HudsonValley2)`, AMD Ryzen 7 9800X3D 4.70 GHz (8 physical / 8 logical cores), `.NET SDK 10.0.400`, `.NET 10.0.11` (`X64 RyuJIT x86-64-v4`, `DefaultJob`: `ComputeHash = 481.4 ns [Error: 7.26 ns, StdDev: 6.43 ns] / 152 B`, `VerifyHash = 679.2 ns [Error: 5.93 ns, StdDev: 5.55 ns] / 152 B`).

| Benchmark Suite | Method | Mean | Allocated | Notes |
|---|---|---:|---:|---|
| `AuditIdBenchmarks` | `GenerateAuditId` (`AuditId.NewId()`) | **70.447 ns** | **0 B** | RFC 9562 UUIDv7 zero heap allocation |
| `HmacIntegrityBenchmarks` | `ComputeHash` | **489.343 ns** | 152 B | Length-prefixed canonical HMAC-SHA256 |
| `HmacIntegrityBenchmarks` | `VerifyHash` | **677.767 ns** | 152 B | Constant-time `FixedTimeEquals` verification |
| `SensitivityPipelineBenchmarks` | `ApplySensitivityPipelineAsync` | **192.451 ns** | 120 B | Denylist, surrogate-safe truncation & redaction |
| `InMemoryStoreBenchmarks` | `AppendSingleRecord` | **10.925 ns** | 16 B | Lock-free indexed append |
| `InMemoryStoreBenchmarks` | `QueryWithKeysetFilter` | **20,742.275 ns** | 22,184 B | Keyset cursor query over in-memory dataset |

---

## 3. Keyset Cursor Pagination ($O(1)$) vs OFFSET ($O(N)$)

```sql
-- Inefficient OFFSET — Scans and discards N rows:
SELECT * FROM audit.records WHERE tenant_id = 'acme' ORDER BY occurred_at DESC, id DESC OFFSET 50000 LIMIT 20;

-- Keyset Pagination — Direct index seek:
SELECT * FROM audit.records 
WHERE tenant_id = 'acme' AND (occurred_at, id) < (@LastOccurredAt, @LastId)
ORDER BY occurred_at DESC, id DESC LIMIT 20;
```

**Rule:** Use `AuditQuery.ContinuationToken` (set to the `NextPageToken` of the previous result) to seek directly to the next cursor without table scans.

---

## 4. High-Throughput Batching: `AppendBatchAsync()`

```csharp
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using EricksonLopez.Auditing;

// Inefficient: N network round-trips to the database
foreach (var record in records)
{
    await store.AppendAsync(record, cancellationToken);
}

// Efficient: Group by tenant and issue single multi-row batch writes
foreach (var tenantGroup in records.GroupBy(r => r.Context.TenantId))
{
    await store.AppendBatchAsync(tenantGroup.ToList(), cancellationToken);
}
```

### Indicative Batch Throughput Comparison (PostgreSQL, `net10.0`, local connection)

| Operation | 100 Records | 1,000 Records | 10,000 Records |
| :--- | :--- | :--- | :--- |
| `AppendAsync` $\times N$ | ~450 ms | ~4.5 s | ~45 s |
| `AppendBatchAsync` (1 batch) | **~8 ms** | **~45 ms** | **~420 ms** |

> **Trade-off Note:** `AppendBatchAsync` requires single-tenant homogeneity per batch (`InvalidOperationException` if mixed `TenantId` values are passed) so relational adapters can bind session/RLS context deterministically before inserting.

---

## 5. Recommended Composite Index Strategy

To ensure queries hit index seeks with zero heap fetches:

```sql
-- PostgreSQL / SQL Server / MySQL
CREATE INDEX idx_audit_records_tenant_time_id
    ON audit.records (tenant_id, occurred_at DESC, id DESC);

-- Covering Index with frequently filtered columns:
CREATE INDEX idx_audit_records_covering
    ON audit.records (tenant_id, occurred_at DESC, id DESC)
    INCLUDE (actor_id, action_code, resource_type, outcome);
```

---

## 6. Time-Range Partitioning (PostgreSQL)

For tables managing hundreds of millions of audit entries, monthly partitioning optimizes index size and simplifies data lifecycle retention:

```sql
CREATE TABLE audit.records (
    id UUID NOT NULL,
    occurred_at TIMESTAMPTZ NOT NULL,
    tenant_id TEXT NOT NULL,
    -- ...
    PRIMARY KEY (id, occurred_at)
) PARTITION BY RANGE (occurred_at);

-- Monthly partition:
CREATE TABLE audit.records_2026_08 PARTITION OF audit.records
    FOR VALUES FROM ('2026-08-01') TO ('2026-09-01');
```

---

## 7. Connection Pool Optimization

Ensure the database connection string configures an appropriate pool size for high-concurrency workloads:

```csharp
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.PostgreSql;
using Microsoft.AspNetCore.Builder;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAuditing()
    .UsePostgreSql(options =>
    {
        options.ConnectionFactory = () =>
            new NpgsqlConnection("Host=localhost;Database=audit;Username=audit_app;Password=...;MaxPoolSize=100;MinPoolSize=10");
    });
```

---

## 8. Asynchronous Pipeline Batching & Trade-offs

For streaming event workloads, configure in-memory bounded channel capacities:

```csharp
using System;
using EricksonLopez.Auditing;
using Microsoft.AspNetCore.Builder;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAuditing(cfg =>
{
    cfg.BatchChannelCapacity = 10_000;
    cfg.BatchSize = 500;
    cfg.BatchFlushInterval = TimeSpan.FromSeconds(1);
});
```

- **When to Use Buffered / Outbox Mode:** High-throughput telemetry or non-blocking APIs where `BatchChannelCapacity` smoothing absorbs bursts, or `EricksonLopez.Auditing.Outbox` where audit persistence must share the local database transaction.
- **When NOT to Use Asynchronous Buffering:** Compliance-critical actions (`AuditFailureBehavior.FailClosed`, `CriticalActionCodes`) where the caller must abort synchronously if audit persistence fails before returning HTTP 200.

---

## 9. Running Benchmarks

Execute the included BenchmarkDotNet suite:

```bash
# Run all benchmarks
dotnet run --project benchmarks/EricksonLopez.Auditing.Benchmarks/EricksonLopez.Auditing.Benchmarks.csproj -c Release

# Run specific benchmark category (e.g. UUIDv7 vs Guid.NewGuid)
dotnet run --project benchmarks/EricksonLopez.Auditing.Benchmarks/EricksonLopez.Auditing.Benchmarks.csproj -c Release -- --filter "*AuditId*"
```
