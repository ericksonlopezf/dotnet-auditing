# ADR-0009: Modular Test Suite & Mutation Testing Isolation

## Status
Accepted (Updated 2026-12-13)

## Date
2026-08-26

## Context
Previously, `EricksonLopez.Auditing` maintained a single monolithic unit test project (`EricksonLopez.Auditing.UnitTests.csproj`) containing unit tests for all packages.

When executing Stryker.NET mutation testing across the matrix, every package configuration executed the entire monolithic test suite. This introduced:
1. Significant test execution overhead and CI bottleneck.
2. Unintended cross-package coupling in test execution.
3. Obscured test failure attribution during mutation analysis.

## Decision
1. Deconstruct `EricksonLopez.Auditing.UnitTests` into dedicated, isolated test projects matching production packages:
   - `tests/EricksonLopez.Auditing.Abstractions.Tests`
   - `tests/EricksonLopez.Auditing.Tests` (covers `Core`, `AzureKeyVault`, `Outbox`)
   - `tests/EricksonLopez.Auditing.Dapper.Tests`
   - `tests/EricksonLopez.Auditing.EntityFrameworkCore.Tests`
   - `tests/EricksonLopez.Auditing.PostgreSql.Tests`
   - `tests/EricksonLopez.Auditing.SqlServer.Tests`
   - `tests/EricksonLopez.Auditing.Sqlite.Tests`
   - `tests/EricksonLopez.Auditing.MySql.Tests`
   - `tests/EricksonLopez.Auditing.Oracle.Tests`
   - `tests/EricksonLopez.Auditing.MongoDb.Tests`
   - `tests/EricksonLopez.Auditing.OpenTelemetry.Tests`
   - `tests/EricksonLopez.Auditing.Testing.Tests`
   - `tests/EricksonLopez.Auditing.Analyzers.Tests`
   - `tests/EricksonLopez.Auditing.Serilog.Tests`
2. Extract common test doubles (e.g. `FakeDbConnection`, `FakeDbDataReaderFactory`) into `tests/Common/FakeDb`.
3. Maintain 1:1 `stryker*-config.json` profiles across all 16 `src/` packages targeting their isolated test projects.

## Consequences
### Positive
- Strict isolation of dependencies and test executions.
- Stryker mutation runs execute significantly faster and in complete isolation.
- Clear, unambiguous mapping between source changes and test coverage.

### Negative
- Additional `.csproj` files to manage in the solution (`EricksonLopez.Auditing.slnx`).
