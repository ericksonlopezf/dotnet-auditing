// Copyright © Erickson Lopez. MIT License.
using System;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.CodeAnalysis.Testing.Verifiers;
using Xunit;

namespace EricksonLopez.Auditing.Analyzers.Tests;

public sealed class AuditScopeUsageAnalyzerTests
{
    private const string _auditScopeStub = @"
namespace EricksonLopez.Auditing
{
    public sealed class AuditScope : System.IDisposable
    {
        public static AuditScope Begin() => new AuditScope();
        public AuditScope WithCorrelationId(string id) => this;
        public static void OtherMethod() { }
        public void Dispose() { }
    }
}
";

    [Fact]
    public void SupportedDiagnostics_RuleConfiguration_MatchesEnterpriseQualityStandards()
    {
        var analyzer = new AuditScopeUsageAnalyzer();
        Assert.Single(analyzer.SupportedDiagnostics);

        var rule = analyzer.SupportedDiagnostics[0];
        Assert.Equal(AuditScopeUsageAnalyzer.DiagnosticId, rule.Id);
        Assert.True(rule.IsEnabledByDefault);
        Assert.Equal(DiagnosticSeverity.Warning, rule.DefaultSeverity);
        Assert.Equal("Usage", rule.Category);
        Assert.Equal("AuditScope must be disposed", rule.Title.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("must be captured in a 'using' statement or declaration", rule.MessageFormat.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        Assert.Contains("AuditScope uses AsyncLocal under the hood", rule.Description.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnalyzeNode_AuditScopeBeginWithoutUsing_EmitsWarningDiagnostic()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run()
        {
            {|#0:AuditScope.Begin()|};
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
    public async Task AnalyzeNode_AuditScopeBeginInArrowExpression_DoesNotEmitDiagnostic()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public AuditScope GetScope() => AuditScope.Begin();
    }
}
" + _auditScopeStub;

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task AnalyzeNode_AuditScopeBeginInReturnStatement_DoesNotEmitDiagnostic()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public AuditScope GetScope()
        {
            return AuditScope.Begin();
        }
    }
}
" + _auditScopeStub;

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task AnalyzeNode_AuditScopeBeginInUsingTernaryAndFieldAssignment_DoesNotEmitDiagnostic()
    {
        var testCode = @"
using System;
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass : IDisposable
    {
        private AuditScope? _field;

        public void ConditionalUsing(bool flag)
        {
            using var scope = flag ? AuditScope.Begin() : AuditScope.Begin();
        }

        public void FieldAssignment()
        {
            _field = AuditScope.Begin();
        }

        public void TryFinallyDispose()
        {
            var scope = AuditScope.Begin();
            try
            {
                _ = scope;
            }
            finally
            {
                scope.Dispose();
            }
        }

        public void Dispose() => _field?.Dispose();
    }
}
" + _auditScopeStub;

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task AnalyzeNode_AuditScopeDisposeOnlyInIfBranch_EmitsWarningDiagnostic()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run(bool flag)
        {
            var scope = {|#0:AuditScope.Begin()|};
            if (flag)
            {
                scope.Dispose();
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
    public async Task AnalyzeNode_AuditScopeDisposeInsideLambda_EmitsWarningDiagnostic()
    {
        var testCode = @"
using System;
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public Action Run()
        {
            var scope = {|#0:AuditScope.Begin()|};
            return () => scope.Dispose();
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
    public async Task AnalyzeNode_AuditScopeBeginWithUsingStatement_DoesNotEmitDiagnostic()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run()
        {
            using (var scope = AuditScope.Begin())
            {
            }
        }
    }
}
" + _auditScopeStub;

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task AnalyzeNode_AuditScopeBeginWithUsingDeclaration_DoesNotEmitDiagnostic()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run()
        {
            using var scope = AuditScope.Begin();
        }
    }
}
" + _auditScopeStub;

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task AnalyzeNode_AuditScopeBeginNestedInUsingStatement_DoesNotEmitDiagnostic()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run()
        {
            using (var outer = AuditScope.Begin())
            {
                using (var inner = AuditScope.Begin())
                {
                }
            }
        }
    }
}
" + _auditScopeStub;

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task AnalyzeNode_AuditScopeBeginNestedInUsingDeclaration_DoesNotEmitDiagnostic()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run()
        {
            using var scope1 = AuditScope.Begin();
            using var scope2 = AuditScope.Begin();
        }
    }
}
" + _auditScopeStub;

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task AnalyzeNode_UnrelatedMethodInvocation_DoesNotEmitDiagnostic()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run()
        {
            AuditScope.OtherMethod();
        }
    }
}
" + _auditScopeStub;

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task AnalyzeNode_MutationKillers_UsingExprParensCoalesceYieldArgLocalReassignAndConditionalDispose()
    {
        var testCode = @"
using System;
using System.Collections.Generic;
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void DirectUsingExpr()
        {
            using (AuditScope.Begin()) { }
        }

        public void ChainedParensCoalesce(AuditScope? existing)
        {
            using var s1 = (AuditScope.Begin().WithCorrelationId(""c1""));
            using var s2 = existing ?? AuditScope.Begin();
        }

        public void LocalAssignThenDisposeAndUsingVar()
        {
            AuditScope s1;
            s1 = AuditScope.Begin();
            s1.Dispose();

            var s2 = AuditScope.Begin();
            using (s2) { }

            var s3 = AuditScope.Begin();
            s3?.Dispose();
        }

        public AuditScope ReturnLocal()
        {
            var s = AuditScope.Begin();
            return s;
        }

        public IEnumerable<AuditScope> YieldScope()
        {
            yield return AuditScope.Begin();
        }

        public void ArgTransfer() => Consume(AuditScope.Begin());
        private static void Consume(AuditScope scope) => scope.Dispose();

        public void UnrelatedDisposeDoesNotSatisfyLeak()
        {
            var other = AuditScope.Begin();
            using var s = {|#0:AuditScope.Begin()|}; // wait - use var without using
            other.Dispose();
        }
    }
}
" + _auditScopeStub;

        // Replace comment line with clean non-using local so diagnostic location is exact
        testCode = testCode.Replace(
            "using var s = {|#0:AuditScope.Begin()|}; // wait - use var without using",
            "var s = {|#0:AuditScope.Begin()|};",
            StringComparison.Ordinal);

        var expected = new DiagnosticResult(AuditScopeUsageAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("Begin");

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode, expected);
    }
}
