# Official Integration Cookbook & Recipes

Production-grade integration recipes derived strictly from the verified public contracts of `EricksonLopez.Auditing` in [docs/showcase/api-inventory.md](showcase/api-inventory.md).

---

## Table of Recipes

1. [Recipe 1: Custom Actor Provider with DI Registration](#recipe-1-custom-actor-provider-with-di-registration)
2. [Recipe 2: Sensitive Data Redaction & Keyed Pseudonymization](#recipe-2-sensitive-data-redaction--keyed-pseudonymization)
3. [Recipe 3: Ambient Scopes, Security Planes & Delegated Impersonation](#recipe-3-ambient-scopes-security-planes--delegated-impersonation)
4. [Recipe 4: Homogeneous Multi-Tenant Batch Persistence](#recipe-4-homogeneous-multi-tenant-batch-persistence)
5. [Recipe 5: Verifying Cryptographic HMAC-SHA256 Chains & Merkle Roots](#recipe-5-verifying-cryptographic-hmac-sha256-chains--merkle-roots)
6. [Recipe 6: OpenTelemetry Distributed Tracing & Metrics](#recipe-6-opentelemetry-distributed-tracing--metrics)
7. [Recipe 7: Deterministic Unit Testing with InMemoryAuditStore & Fluent Builders](#recipe-7-deterministic-unit-testing-with-inmemoryauditstore--fluent-builders)
8. [Recipe 8: Transactional Outbox Pattern with OutboxBackgroundProcessor](#recipe-8-transactional-outbox-pattern-with-outboxbackgroundprocessor)
9. [Recipe 9: High-Throughput Channel Buffering & Encrypted DLQ](#recipe-9-high-throughput-channel-buffering--encrypted-dlq)
10. [Recipe 10: Resilient FailOpen vs Critical Action Protection](#recipe-10-resilient-failopen-vs-critical-action-protection)
11. [Recipe 11: Enterprise Key Management with Azure Key Vault](#recipe-11-enterprise-key-management-with-azure-key-vault)
12. [Recipe 12: GDPR Article 17 Crypto-Shredding with AES-256-GCM](#recipe-12-gdpr-article-17-crypto-shredding-with-aes-256-gcm)
13. [Recipe 13: Serilog Destructuring Redaction, Entity Stamping & Security Alerts](#recipe-13-serilog-destructuring-redaction-entity-stamping--security-alerts)

---

## Recipe 1: Custom Actor Provider with DI Registration

### Problem
Services must attribute every audit record to the authenticated caller without threading user identifiers through every application method signature.

### Solution
Implement `IAuditActorProvider` and register it with `IAuditBuilder.UseActorProvider<TProvider>()`, paired with a persistence store such as `SqliteAuditStore` or `PostgreSqlAuditStore`.

### Complete Code
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace CookbookSamples.Recipe01;

public sealed class ClaimsPrincipalActorProvider : IAuditActorProvider
{
    private readonly string _operatorId;
    private readonly string _displayName;

    public ClaimsPrincipalActorProvider()
    {
        _operatorId = "usr-4092";
        _displayName = "Alice Vance";
    }

    public AuditActor GetCurrentActor() =>
        new(AuditActorType.User, _operatorId, _displayName);
}

public static class RegistrationExample
{
    public static async Task RunAsync(CancellationToken ct = default)
    {
        var services = new ServiceCollection();
        services.AddAuditing()
            .UseActorProvider<ClaimsPrincipalActorProvider>()
            .UseStore<InMemoryAuditStore>();

        await using var sp = services.BuildServiceProvider();
        var logger = sp.GetRequiredService<IAuditLogger<RegistrationExample>>();

        await logger.LogAsync(
            AuditAction.Approve,
            new AuditResource("PurchaseOrder", "po-2026-01"),
            AuditOutcome.Success,
            ct);
    }
}
```

### Explanation
`AddAuditing()` registers `IAuditLogger<T>` and defaults to `SystemAuditActorProvider.Instance`. Calling `.UseActorProvider<ClaimsPrincipalActorProvider>()` replaces the default provider so every `AuditLogger<T>.LogAsync` or `EntityAuditStamper.CaptureStamp()` call resolves the authenticated operator cleanly.

### Best Practices
- Return `AuditActor.Anonymous` when no authenticated identity is active rather than constructing empty strings, which violate `AuditActor.Id` non-whitespace invariants.

### Common Pitfalls
- Registering a scoped `IAuditActorProvider` that captures a request-scoped dependency without resolving `IHttpContextAccessor` safely inside `GetCurrentActor()`.

---

## Recipe 2: Sensitive Data Redaction & Keyed Pseudonymization

### Problem
Audit change logs must record that sensitive fields (credentials, tax IDs, session tokens) changed without persisting raw secrets or PII in plaintext.

### Solution
Combine `AuditConfiguration.GlobalFieldDenylist`, `AuditChange.Redacted()`, `AuditSensitivityPipeline.HashValueKeyed()`, and `AuditSensitivityPipeline.SanitizeAsync()`.

### Complete Code
```csharp
using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;

namespace CookbookSamples.Recipe02;

public static class RedactionExample
{
    public static async Task<AuditRecord> SanitizeChangesAsync(CancellationToken ct = default)
    {
        var config = new AuditConfiguration { MaxStringLength = 4000 };
        config.GlobalFieldDenylist.Add("CustomerTaxPin");

        var pipeline = new AuditSensitivityPipeline(config);
        byte[] hmacKey = RandomNumberGenerator.GetBytes(32);

        var record = AuditRecordBuilder.Create()
            .WithId(AuditId.NewId())
            .WithOccurredAt(DateTimeOffset.UtcNow)
            .WithActor(AuditActorType.User, "usr-admin-1")
            .WithAction(AuditAction.Update)
            .WithResource("UserProfile", "prof-910")
            .WithOutcome(AuditOutcome.Success)
            .WithTenant("tenant-eu-01")
            .WithSource("IdentityService")
            .AddChange("Email", "old@example.com", "new@example.com")
            .AddChange("CustomerTaxPin", "1234", "5678")
            .AddRedactedChange("RecoveryToken")
            .AddChange("NormalizedEmailDigest", null, AuditSensitivityPipeline.HashValueKeyed("new@example.com", hmacKey))
            .Build();

        return await pipeline.SanitizeAsync(record, ct);
    }
}
```

### Explanation
`AuditSensitivityPipeline.SanitizeAsync` removes entries matching `GlobalFieldDenylist` (`CustomerTaxPin`) or built-in credential patterns (`IsSensitiveFieldName`), preserves `AuditChange.Redacted("RecoveryToken")` with `IsRedacted = true`, truncates oversized strings above `MaxStringLength`, and retains the irreversible `HashValueKeyed` digest for correlation.

### Best Practices
- Prefer `AuditSensitivityPipeline.HashValueKeyed` with a KMS-managed 256-bit key over unsalted `HashValue` for low-entropy PII (such as national IDs or emails) to prevent rainbow-table reversal.

### Common Pitfalls
- Computing HMAC integrity hashes before running `AuditSensitivityPipeline.SanitizeAsync`; always place `SensitivityAuditStoreDecorator` outside `IntegrityAuditStoreDecorator` (handled automatically by `AddAuditing()`).

---

## Recipe 3: Ambient Scopes, Security Planes & Delegated Impersonation

### Problem
Distributed handlers and support consoles need to propagate `TenantId`, `AuditExecutionPlane`, `OrganizationId`, `CorrelationId`, and non-repudiable `AuditImpersonation` metadata across async boundaries without polluting domain method signatures.

### Solution
Wrap operations in `using var scope = AuditScope.Begin(...)` (satisfying Roslyn analyzer `AUD001`) and configure fluent scope attributes and `AuditImpersonation.ForSupportSession`.

### Complete Code
```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Testing;

namespace CookbookSamples.Recipe03;

public static class AmbientScopeExample
{
    public static async Task RunAsync(CancellationToken ct = default)
    {
        var store = new InMemoryAuditStore();

        using var parentScope = AuditScope.Begin(new Dictionary<string, string> { ["Workflow"] = "SupportAssist" })
            .WithTenant("tenant-latam-01")
            .WithOrganizationId("org-branch-4")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithCorrelationId("corr-support-881");

        var impersonation = AuditImpersonation.ForSupportSession(
            impersonatorId: "support-op-7",
            ticketReference: "INC-2026-4410",
            justification: "Investigate invoice tax rounding mismatch",
            sessionId: "sess-imp-99");

        impersonation.ValidateTarget(
            new AuditActor(AuditActorType.User, "usr-tenant-100"),
            AuditSecurityClassification.Standard);

        using (var childScope = AuditScope.Begin().WithImpersonation(impersonation))
        {
            var record = AuditRecordBuilder.Create()
                .WithActor(AuditActorType.User, "usr-tenant-100")
                .WithAction(AuditAction.Read)
                .WithResource("Invoice", "inv-778")
                .WithSource("SupportGateway")
                .Build();

            await store.AppendAsync(record, ct);
        }
    }
}
```

### Explanation
`AuditScope` uses `AsyncLocal<T>` so `AuditRecordBuilder.Build()` automatically inherits `EffectiveTenantId`, `EffectiveExecutionPlane`, `EffectiveOrganizationId`, `EffectiveCorrelationId`, and `EffectiveImpersonation` from enclosing scopes, while `Dispose()` restores parent scope state deterministically.

### Best Practices
- Always bind `AuditScope.Begin()` in a `using` statement or declaration so `AUD001` passes and `AsyncLocal<T>` context never leaks across pooled tasks.

### Common Pitfalls
- Attempting to impersonate `AuditSecurityClassification.BreakGlass` or `Genesis` targets or calling `WithImpersonation` inside an already impersonated scope without `allowOverride: true`, both of which violate security invariants.

---

## Recipe 4: Homogeneous Multi-Tenant Batch Persistence

### Problem
Batch ingestion workers receive mixed-tenant audit events, whereas database-level Row-Level Security (`PostgreSqlAuditStore`, `SqlServerAuditStore`, `PostgreSqlAuditLogWriter`) requires every `AppendBatchAsync` call to execute under a single transaction-scoped tenant context.

### Solution
Partition incoming records by `record.Context.TenantId` before invoking `IAuditRecordWriter.AppendBatchAsync`.

### Complete Code
```csharp
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;

namespace CookbookSamples.Recipe04;

public static class BatchDispatcher
{
    public static async Task FlushMixedEventsAsync(
        IEnumerable<AuditRecord> records,
        IAuditRecordWriter writer,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(writer);

        foreach (IGrouping<TenantId, AuditRecord> tenantGroup in records.GroupBy(r => r.Context.TenantId))
        {
            await writer.AppendBatchAsync(tenantGroup.ToArray(), ct);
        }
    }
}
```

### Explanation
Grouping by `TenantId` guarantees single-tenant batch homogeneity so PostgreSQL `UNNEST` (`PostgreSqlAuditLogWriter`) and relational `SESSION_CONTEXT` / VPD adapters enforce strict engine-level RLS per batch without cross-tenant contamination.

### Best Practices
- Inject `IAuditRecordWriter` instead of `IAuditStore` in write-only ingestion workers (Interface Segregation Principle).

### Common Pitfalls
- Passing mixed `TenantId` records in one `AppendBatchAsync` call, which throws `InvalidOperationException` in relational stores.

---

## Recipe 5: Verifying Cryptographic HMAC-SHA256 Chains & Merkle Roots

### Problem
Compliance auditors need mathematical proof that stored tenant audit logs have not been modified, deleted, or reordered, and sealed batch exports must verify in constant time.

### Solution
Use `IAuditIntegrityVerifier.VerifyChainAsync` for stored chains and `AuditMerkleTree.ComputeRoot` / `VerifyRoot` for sealed batch roots.

### Complete Code
```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Testing;

namespace CookbookSamples.Recipe05;

public static class IntegrityVerificationExample
{
    public static async Task<bool> VerifyWindowAndSealBatchAsync(
        IAuditIntegrityVerifier verifier,
        string tenantId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(verifier);

        AuditIntegrityVerificationResult chainResult = await verifier.VerifyChainAsync(
            tenantId,
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow,
            ct);

        if (!chainResult.IsValid)
        {
            return false;
        }

        var hmac = new HmacAuditIntegrityService(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());
        AuditRecord r1 = AuditRecordBuilder.BuildDefault(tenantId: tenantId, resourceId: "ord-1");
        string h1 = hmac.ComputeHash(r1, previousHash: null);
        AuditRecord r2 = AuditRecordBuilder.BuildDefault(tenantId: tenantId, resourceId: "ord-2") with { PreviousHash = h1 };
        string h2 = hmac.ComputeHash(r2, previousHash: h1);

        var batchHashes = new List<string> { h1, h2 };
        string? root = AuditMerkleTree.ComputeRoot(batchHashes);
        return AuditMerkleTree.VerifyRoot(batchHashes, root);
    }
}
```

### Explanation
`VerifyChainAsync` walks chronological records for `tenantId` and reports `FirstFailedRecordId` and `FailureReason` on any mismatch. `AuditMerkleTree` uses RFC 6962 domain separation (`0x00`, `0x01`, `0x02`) and constant-time `CryptographicOperations.FixedTimeEquals` comparison.

### Best Practices
- Persist `KeyId` on every chained record so `IAuditIntegrityProvider.GetKey(tenantId, keyId)` can verify historical records after key rotation.

### Common Pitfalls
- Checking `VerifyChainAsync` only on `IsValid` without alerting on `FirstFailedRecordId` when `IsValid == false`.

---

## Recipe 6: OpenTelemetry Distributed Tracing & Metrics

### Problem
Platform operators need W3C distributed trace spans and BCL `Meter` counters correlated with `AuditRecord` metadata without risking telemetry failures aborting audit writes.

### Solution
Call `IAuditBuilder.AddOpenTelemetryInstrumentation` and `AuditRecord.EnrichCurrentActivity()`, and subscribe to `AuditActivitySource.ActivitySourceName` and `AuditMetrics.MeterName`.

### Complete Code
```csharp
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.OpenTelemetry;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace CookbookSamples.Recipe06;

public static class TelemetryExample
{
    public static async Task RunAsync(CancellationToken ct = default)
    {
        var services = new ServiceCollection();
        services.AddAuditing()
            .UseStore<InMemoryAuditStore>()
            .AddOpenTelemetryInstrumentation(opts => opts.IncludeTenantIdInMetrics = false);

        await using var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();

        using var activity = AuditActivitySource.Source.StartActivity("OrderApproval");
        var record = AuditRecordBuilder.BuildDefault(tenantId: "tenant-otel", resourceId: "ord-50");
        await store.AppendAsync(record, ct);
        record.EnrichCurrentActivity();
    }
}
```

### Explanation
`OpenTelemetryAuditStoreDecorator` and `OpenTelemetryAuditIntegrityVerifierDecorator` emit spans using `AuditActivitySource.Tags` constants and increment `AuditMetrics` counters (`RecordsAppended`, `RecordsFailed`, `AppendDuration`, `QueriesExecuted`, `QueryDuration`, `IntegrityVerifications`, `PrivilegedSecurityRecords`) while isolating exporter exceptions.

### Best Practices
- Keep `AuditingOpenTelemetryOptions.IncludeTenantIdInMetrics = false` in high-tenant SaaS environments to prevent metric cardinality explosion; `audit.tenant_id` remains attached on trace spans.

### Common Pitfalls
- Forgetting to register `AuditActivitySource.ActivitySourceName` and `AuditMetrics.MeterName` in the OpenTelemetry SDK builder.

---

## Recipe 7: Deterministic Unit Testing with InMemoryAuditStore & Fluent Builders

### Problem
Unit tests for domain services must assert exact audit evidence (including execution planes, impersonation, and frozen timestamps) without spinning up external databases.

### Solution
Combine `InMemoryAuditStore`, `EricksonLopez.Auditing.Testing.AuditRecordBuilder`, `InMemoryAuditSecurityAlertSink`, `TestAuditIntegrityProvider`, and `AmbientAuditTimeProvider.BeginScope`.

### Complete Code
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Testing;

namespace CookbookSamples.Recipe07;

public static class UnitTestingExample
{
    public static async Task<bool> VerifyAuditAssertionsAsync(CancellationToken ct = default)
    {
        var store = new InMemoryAuditStore();
        var frozen = new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero);

        using (AmbientAuditTimeProvider.BeginScope(frozen))
        {
            var record = EricksonLopez.Auditing.Testing.AuditRecordBuilder.Create()
                .WithOccurredAt(AmbientAuditTimeProvider.Instance.GetUtcNow())
                .WithTenant("tenant-test")
                .WithActor(AuditActorType.User, "usr-1")
                .WithAction(AuditAction.Cancel)
                .WithResource("Order", "ord-100")
                .WithExecutionPlane(AuditExecutionPlane.Tenant)
                .Build();

            await store.AppendAsync(record, ct);
        }

        return store.Count == 1
            && store.ForTenant("tenant-test").Count == 1
            && store.ForPlane(AuditExecutionPlane.Tenant).Count == 1;
    }
}
```

### Explanation
`AmbientAuditTimeProvider.BeginScope` freezes UTC timestamps via `AsyncLocal<T>` without mutating global static state, while `InMemoryAuditStore` offers instant `ForTenant`, `ForActor`, `ForPlane`, `ForImpersonator`, and `Clear` helpers.

### Best Practices
- Use `InMemoryAuditStore` in fast unit tests and reserve database-specific tests for real engine behavior (RLS, VPD, SQLite/PostgreSQL migrations).

### Common Pitfalls
- Forgetting to dispose `AmbientAuditTimeProvider.BeginScope(...)`, which would keep the frozen clock active for subsequent async assertions.

---

## Recipe 8: Transactional Outbox Pattern with OutboxBackgroundProcessor

### Problem
Writing to both a business database and a remote audit store in separate network calls risks dual-write inconsistency when the audit store is temporarily unavailable.

### Solution
Stage audit records atomically via `OutboxAuditStore` (`UseOutbox()`) backed by `IOutboxMessageService`, and relay staged payloads asynchronously with `OutboxBackgroundProcessor`.

### Complete Code
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Outbox;
using EricksonLopez.Auditing.Testing;

namespace CookbookSamples.Recipe08;

public static class OutboxRelayExample
{
    public static async Task<int> StageAndRelayAsync(CancellationToken ct = default)
    {
        var outboxMessageStore = new InMemoryOutboxMessageStore();
        var targetAuditStore = new InMemoryAuditStore();

        var outboxAuditStore = new OutboxAuditStore(outboxMessageStore, targetAuditStore);
        var record = EricksonLopez.Auditing.AuditRecordBuilder.BuildDefault(tenantId: "tenant-outbox");
        await outboxAuditStore.AppendAsync(record, ct);

        await using var processor = new OutboxBackgroundProcessor(
            outboxMessageStore,
            targetAuditStore,
            batchSize: 50,
            pollInterval: TimeSpan.FromMilliseconds(100),
            reader: targetAuditStore);

        return await processor.ProcessPendingBatchAsync(ct);
    }
}
```

### Explanation
`OutboxAuditStore` serializes `AuditRecord` payloads using source-generated `OutboxJsonContext` (Native AOT-safe) and delegates `GetLatestIntegrityHashAsync` / `InvalidateTenantChainHead` for chain continuity. `OutboxBackgroundProcessor` fetches pending batches and calls `MarkProcessedAsync` or `MarkFailedAsync`.

### Best Practices
- Supply the `IAuditRecordReader` parameter to `OutboxAuditStore` when HMAC chain continuity (`IAuditChainHeadProvider`) is required across restarts.

### Common Pitfalls
- Calling `QueryAsync` on a write-only `OutboxAuditStore` constructed without an `IAuditRecordReader`, which throws `NotSupportedException`.

---

## Recipe 9: High-Throughput Channel Buffering & Encrypted DLQ

### Problem
High-throughput request handlers cannot block on synchronous database round-trips, yet transient store outages must not drop audit evidence or leave plaintext PII on disk.

### Solution
Configure `EnableBuffering` (`BufferedAuditStoreDecorator`) with `BoundedChannelFullMode.Wait`, `DeadLetterDirectory`, and a 256-bit `DeadLetterEncryptionKey` for AES-256-GCM encrypted DLQ batches.

### Complete Code
```csharp
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading.Channels;
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace CookbookSamples.Recipe09;

public static class BufferingAndDlqExample
{
    public static async Task RunAsync()
    {
        byte[] dlqKey = RandomNumberGenerator.GetBytes(32);

        var services = new ServiceCollection();
        services.AddAuditing()
            .UseStore<InMemoryAuditStore>()
            .EnableBuffering(opts =>
            {
                opts.Capacity = 5000;
                opts.BatchSize = 100;
                opts.FlushInterval = TimeSpan.FromSeconds(2);
                opts.FullMode = BoundedChannelFullMode.Wait;
                opts.WorkerCount = 2;
                opts.DeadLetterEncryptionKey = dlqKey;
            });

        await using var sp = services.BuildServiceProvider();
        var record = AuditRecordBuilder.BuildDefault(tenantId: "tenant-buf");
        byte[] encrypted = BufferedAuditStoreDecorator.EncryptDeadLetterBatch(new[] { record }, dlqKey);
        List<AuditRecord> replayed = BufferedAuditStoreDecorator.DecryptDeadLetterBatch(encrypted, dlqKey);
        if (replayed.Count != 1) throw new InvalidOperationException("Unexpected DLQ replay count.");
    }
}
```

### Explanation
`BufferedAuditStoreDecorator` partitions and drains records via `Channel<AuditRecord>` background workers. On fatal store retry exhaustion, batches are sealed with `[version:1B][nonce:12B][tag:16B][ciphertext:NB]` AES-256-GCM and can be replayed exclusively via `DecryptDeadLetterBatch`.

### Best Practices
- Always dispose the `ServiceProvider` or `BufferedAuditStoreDecorator` via `await using` so `DisposeAsync()` flushes all buffered items before process exit.

### Common Pitfalls
- Using `BoundedChannelFullMode.DropWrite` without subscribing to `OnRecordDropped` or monitoring `DroppedRecordCount`.

---

## Recipe 10: Resilient FailOpen vs Critical Action Protection

### Problem
Low-criticality read logs should not fail user requests during temporary audit store maintenance, whereas financial or privilege-escalation mutations must fail closed unconditionally.

### Solution
Configure `AuditConfiguration.DefaultFailureBehavior = AuditFailureBehavior.FailOpen` alongside `AuditConfiguration.CriticalActionCodes` and `FailClosedOnImpersonation = true` via `ResilientAuditStoreDecorator`.

### Complete Code
```csharp
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace CookbookSamples.Recipe10;

public static class ResiliencePolicyExample
{
    public static ServiceProvider ConfigureResilientPipeline()
    {
        var services = new ServiceCollection();
        services.AddAuditing(cfg =>
        {
            cfg.DefaultFailureBehavior = AuditFailureBehavior.FailOpen;
            cfg.FailClosedOnImpersonation = true;
            cfg.CriticalActionCodes.Add("ProcessPayroll");
            cfg.CriticalActionCodes.Add(AuditAction.GrantPermission.Code);
        })
        .UseStore<InMemoryAuditStore>();

        return services.BuildServiceProvider();
    }
}
```

### Explanation
`ResilientAuditStoreDecorator` intercepts storage exceptions: actions outside `CriticalActionCodes` (and non-impersonated when `FailClosedOnImpersonation` is enabled) swallow and log the fault under `FailOpen`, while critical or impersonated actions rethrow to abort the transaction.

### Best Practices
- Keep `FailClosedOnImpersonation = true` (the default) so support impersonation events can never execute un-audited.

### Common Pitfalls
- Relying on `FailOpen` globally without populating `CriticalActionCodes` for regulated operations.

---

## Recipe 11: Enterprise Key Management with Azure Key Vault

### Problem
Storing static HMAC integrity keys in configuration files violates enterprise secret rotation and HSM governance requirements.

### Solution
Register `AzureKeyVaultIntegrityProvider` (`EricksonLopez.Auditing.AzureKeyVault`), preload hot tenant keys asynchronously with `PreloadKeyAsync`, and rotate/invalidate cached keys via `InvalidateCache`.

### Complete Code
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Security.KeyVault.Secrets;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.AzureKeyVault;

namespace CookbookSamples.Recipe11;

public static class KeyVaultIntegrityExample
{
    public static async Task VerifyWithKeyVaultAsync(SecretClient secretClient, CancellationToken ct = default)
    {
        using var provider = new AzureKeyVaultIntegrityProvider(
            secretClient,
            TimeProvider.System,
            cacheDuration: TimeSpan.FromMinutes(5));

        await provider.PreloadKeyAsync("tenant-enterprise", ct);
        string? activeKeyId = provider.GetCurrentKeyId("tenant-enterprise");
        ReadOnlyMemory<byte> keyBytes = await provider.GetKeyAsync("tenant-enterprise", activeKeyId, ct);

        if (keyBytes.IsEmpty) throw new InvalidOperationException("Missing Key Vault integrity key.");
        provider.InvalidateCache("tenant-enterprise");
    }
}
```

### Explanation
`AzureKeyVaultIntegrityProvider` caches active and versioned keys in memory with configurable TTL and exposes `GetCurrentKeyId` + `GetKeyAsync(tenantId, keyId)` so historical records remain verifiable after secret rotation.

### Best Practices
- Call `PreloadKeyAsync` or `GetCurrentKeyAsync` during startup or warm-up so synchronous `IAuditIntegrityProvider.GetCurrentKey` hits the in-memory cache without thread-pool blocking (`AUD004` compliant).

### Common Pitfalls
- Disposing `AzureKeyVaultIntegrityProvider` before `HmacAuditIntegrityService` finishes using it during shutdown.

---

## Recipe 12: GDPR Article 17 Crypto-Shredding with AES-256-GCM

### Problem
GDPR Article 17 grants data subjects the right to erasure, yet deleting rows from an immutable, HMAC-chained audit log would break cryptographic integrity across the entire tenant chain.

### Solution
Encrypt PII fields per subject with `AesGcmAuditFieldEncryptor` (binding canonical AAD over `tenantId`, `subjectId`, `recordId`, and `fieldName`) backed by `PostgreSqlKmsAuditKeyProvider` + `LocalAesGcmEnvelopeKeyProtector` (or `AzureKeyVaultCryptoKeyProvider`), and invoke `ShredSubjectKeyAsync` on erasure.

### Complete Code
```csharp
using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.PostgreSql;

namespace CookbookSamples.Recipe12;

public static class CryptoShreddingExample
{
    public static async Task<string> EncryptAndShredAsync(CancellationToken ct = default)
    {
        byte[] kek = RandomNumberGenerator.GetBytes(32);
        byte[] masterHmacKey = RandomNumberGenerator.GetBytes(32);

        using var protector = new LocalAesGcmEnvelopeKeyProtector(kek);
        using var keyProvider = new PostgreSqlKmsAuditKeyProvider(
            new PostgreSqlKmsAuditKeyOptions
            {
                ConnectionString = null,
                IntegrityMasterKey = masterHmacKey,
                KmsKeyUri = "local-aesgcm://gdpr-kek"
            },
            protector);

        var encryptor = new AesGcmAuditFieldEncryptor(keyProvider);
        Guid recordId = AuditId.NewId();
        string scopedSubject = AesGcmAuditFieldEncryptor.FormatScopedSubjectId("tenant-gdpr", "subject-501");

        string cipher = await encryptor.EncryptAsync("NationalId-9988", "tenant-gdpr", "subject-501", recordId, "TaxId", ct);
        await keyProvider.ShredSubjectKeyAsync("tenant-gdpr", "subject-501", Guid.NewGuid(), "GDPR Art. 17 erasure", ct);

        // Returns AesGcmAuditFieldEncryptor.ShreddedPlaceholder ("[SHREDDED]") without breaking the HMAC chain
        return await encryptor.DecryptAsync(cipher, "tenant-gdpr", "subject-501", recordId, "TaxId", ct);
    }
}
```

### Explanation
`AesGcmAuditFieldEncryptor` encrypts fields with `ENC:v1:` envelopes and contextual AAD to prevent cross-record ciphertext splicing. Executing `ShredSubjectKeyAsync` zeroizes cached DEKs and erases the wrapped DEK, causing future `DecryptAsync` calls to return `"[SHREDDED]"` (`AesGcmAuditFieldEncryptor.ShreddedPlaceholder`) while the HMAC-SHA256 chain stays intact.

### Best Practices
- Use the 6-parameter `EncryptAsync`/`DecryptAsync` overloads with `tenantId`, `subjectId`, `recordId`, and `fieldName` so AAD cryptographically binds every ciphertext to its exact audit record field.

### Common Pitfalls
- Sharing a single encryption key across multiple subjects, which prevents targeted GDPR erasure without impacting unrelated users.

---

## Recipe 13: Serilog Destructuring Redaction, Entity Stamping & Security Alerts

### Problem
Enterprise services need unified sensitive-field redaction in Serilog structured logs, centralized `CreatedBy`/`UpdatedBy`/`DeletedBy` entity stamping, and real-time SIEM alerting for `Genesis`, `BreakGlass`, and impersonated events.

### Solution
Wire `SensitiveDataDestructuringPolicy`, `EntityAuditStamper`, and `EnableSecurityAlerts().AddSecurityAlertSink<TSink>()`.

### Complete Code
```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.Serilog;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace CookbookSamples.Recipe13;

public sealed record PaymentCommand(string OrderId, [property: AuditSensitive("PCI")] string CardToken);

public sealed class AuditedOrder : IAuditableTarget
{
    public string? CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public void MarkCreated(string actorId, DateTimeOffset timestamp) { CreatedBy = actorId; CreatedAt = timestamp; }
    public void MarkUpdated(string actorId, DateTimeOffset timestamp) { }
    public void MarkDeleted(string actorId, DateTimeOffset timestamp) { }
}

public static class UnifiedSecurityExample
{
    public static async Task RunAsync(CancellationToken ct = default)
    {
        using var log = new LoggerConfiguration()
            .Destructure.With(new SensitiveDataDestructuringPolicy())
            .CreateLogger();
        log.Information("Payment received {@Command}", new PaymentCommand("ord-1", "tok_live_secret"));

        var services = new ServiceCollection();
        services.AddAuditing()
            .EnableSecurityAlerts()
            .AddSecurityAlertSink<InMemoryAuditSecurityAlertSink>()
            .UseStore<InMemoryAuditStore>();

        await using var sp = services.BuildServiceProvider();
        var stamper = sp.GetRequiredService<IEntityAuditStamper>();
        var entity = new AuditedOrder();
        stamper.AuditEntityForInsert(entity);

        var store = sp.GetRequiredService<IAuditStore>();
        var breakGlass = AuditRecordBuilder.Create()
            .WithActor(AuditActorType.User, "sec-ops-1")
            .WithAction(AuditAction.BreakGlassActivated)
            .WithResource("Cluster", "prod-east")
            .WithTenant("tenant-sec")
            .WithSource("OpsConsole")
            .AsBreakGlassActivity(AuditExecutionPlane.Control)
            .Build();
        await store.AppendAsync(breakGlass, ct);
    }
}
```

### Explanation
`SensitiveDataDestructuringPolicy` redacts `[AuditSensitive]` and denylist properties inside Serilog destructuring; `IEntityAuditStamper` captures deterministic timestamps and actor IDs honoring `AuditConfiguration.EntityActorResolution`; and `SecurityAlertAuditStoreDecorator` dispatches `AuditSecurityAlert` notifications after persistence succeeds.

### Best Practices
- Monitor `SecurityAlertAuditStoreDecorator.GenesisAlertCode`, `BreakGlassAlertCode`, `BootstrapPlaneAlertCode`, `ImpersonationAlertCode`, and `SecurityAccessDeniedAlertCode` in your SIEM sink.

### Common Pitfalls
- Implementing a slow synchronous network call inside `IAuditSecurityAlertSink.EmitAlertAsync` on critical request paths without bounding timeouts.
