# Roslyn Diagnostic Analyzers (`EricksonLopez.Auditing.Analyzers`)

`EricksonLopez.Auditing.Analyzers` ships compile-time Roslyn diagnostics (`netstandard2.0`) enforcing deterministic `AuditScope` disposal and deadlock-free asynchronous auditing usage.

| Diagnostic ID | Analyzer Type | Category | Default Severity | CodeFix |
|---|---|---|---|---|
| `AUD001` | `AuditScopeUsageAnalyzer` | `Usage` | `Warning` | Manual (`using` / `Dispose()`) |
| `AUD004` | `SyncOverAsyncAnalyzer` | `Reliability` | `Warning` | Manual (`await`) |

---

## AUD001

**Title:** `AuditScope must be disposed`
**Category:** `Usage`
**Severity:** `Warning`

`AuditScope.Begin(...)` stores ambient context inside an `AsyncLocal<T>` slot. Invoking `AuditScope.Begin()` without capturing it in a `using` statement, `using` declaration, guaranteed `Dispose()` / `try-finally` block, or ownership transfer (`return` / field assignment) leaks ambient tenant and correlation metadata into subsequent asynchronous continuations.

### Non-Compliant

```csharp
AuditScope.Begin(); // AUD001
```

### Compliant

```csharp
using var scope = AuditScope.Begin();
```

---

## AUD004

**Title:** `Do not block synchronously on asynchronous auditing operations`
**Category:** `Reliability`
**Severity:** `Warning`

Blocking synchronously via `.Result`, `.Wait()`, or `.GetAwaiter().GetResult()` on `Task` / `ValueTask` instances returned by `EricksonLopez.Auditing.*` APIs risks thread-pool starvation and synchronization-context deadlocks.

### Non-Compliant

```csharp
store.AppendAsync(record, CancellationToken.None).GetAwaiter().GetResult(); // AUD004
```

### Compliant

```csharp
await store.AppendAsync(record, CancellationToken.None);
```
