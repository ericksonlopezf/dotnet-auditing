// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.CodeAnalysis.Testing.Verifiers;
using Xunit;

namespace EricksonLopez.Auditing.Analyzers.Tests;

public sealed class AuditScopeUsageAnalyzerAdversarialStressTests
{
    private const string _auditScopeStub = @"
namespace EricksonLopez.Auditing
{
    public sealed class AuditScope : System.IDisposable
    {
        public static AuditScope Begin() => new AuditScope();
        public void Dispose() { }
    }
}
";

    [Fact]
    public async Task AuditScopeUsageAnalyzer_Remediated_DetectsLeakInsideEnclosingUnrelatedUsingBlock()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run()
        {
            using (var stream = new System.IO.MemoryStream())
            {
                {|#0:AuditScope.Begin()|};
            }
        }
    }
}
" + _auditScopeStub;

        var expected = new DiagnosticResult(AuditScopeUsageAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("Begin");

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode, expected);
    }

    [Fact]
    public async Task AuditScopeUsageAnalyzer_Remediated_DoesNotEmitFalsePositive_WhenScopeDeclaredSeparatelyThenDisposed()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run()
        {
            var scope = AuditScope.Begin();
            using (scope)
            {
                // Correctly and safely disposed!
            }
        }
    }
}
" + _auditScopeStub;

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task AuditScopeUsageAnalyzer_Remediated_DoesNotHijackUnrelatedExternalTypeNamedAuditScope()
    {
        var testCode = @"
namespace ExternalTelemetry
{
    public class AuditScope
    {
        public static void Begin() { }
    }
}

namespace TestApp
{
    public class SampleClass
    {
        public void Run()
        {
            ExternalTelemetry.AuditScope.Begin();
        }
    }
}
";

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }
}
