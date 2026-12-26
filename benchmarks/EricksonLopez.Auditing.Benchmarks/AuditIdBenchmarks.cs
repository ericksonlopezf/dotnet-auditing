// Copyright © Erickson Lopez. MIT License.
using System;
using BenchmarkDotNet.Attributes;
using EricksonLopez.Auditing;

namespace EricksonLopez.Auditing.Benchmarks;

[MemoryDiagnoser]
public class AuditIdBenchmarks
{
    /// <summary>
    /// Executes audit identifier generation to evaluate latency and allocation profiles.
    /// </summary>
    /// <returns>A new <see cref="Guid"/> representing the generated audit identifier.</returns>
    [Benchmark]
    public Guid GenerateAuditId()
    {
        return AuditId.NewId();
    }
}
