// Copyright © Erickson Lopez. MIT License.
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.CodeAnalysis.Testing.Verifiers;
using Xunit;

namespace EricksonLopez.Auditing.Analyzers.Tests;

public sealed class AnalyzersMutationKillersRound2Tests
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

    private const string _syncOverAsyncStub = @"
namespace EricksonLopez.Auditing
{
    public interface IAuditStore
    {
        System.Threading.Tasks.Task AppendAsync();
        System.Threading.Tasks.Task<int> QueryAsync();
        System.Threading.Tasks.ValueTask AppendValueAsync();
        System.Threading.Tasks.ValueTask<int> CountValueAsync();
        FakeTasks.Task GetFakeTask();
        FakeTasks.ConfiguredTaskAwaitable GetFakeConfigured();
        CustomBox GetBox();
        CustomToTaskAdapter GetAdapter();
    }

    public static class CustomBoxExtensions
    {
        public static CustomBox ConfigureAwait(this System.Threading.Tasks.Task t, string mode) => new CustomBox();
        public static CustomBox ConfigureAwait(this System.Threading.Tasks.Task<int> t, string mode) => new CustomBox();
    }

    public sealed class CustomBox
    {
        public int Result => 42;
        public void Wait() { }
        public CustomAwaiter GetAwaiter() => new CustomAwaiter();
    }

    public sealed class CustomToTaskAdapter
    {
        public System.Threading.Tasks.Task AsTask() => System.Threading.Tasks.Task.CompletedTask;
    }

    public struct CustomAwaiter
    {
        public void GetResult() { }
    }
}

namespace FakeTasks
{
    public sealed class Task
    {
        public void Wait() { }
    }

    public sealed class ConfiguredTaskAwaitable
    {
        public FakeAwaiter GetAwaiter() => new FakeAwaiter();
    }

    public struct FakeAwaiter
    {
        public void GetResult() { }
    }
}
";

    [Fact]
    public async Task AuditScopeUsage_NonAuditScopeBeginWithAuditScopeInCompilation_DoesNotEmitDiagnostic()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public static class OtherHelper
    {
        public static void Begin() { }
    }

    public class SampleClass
    {
        public void Run()
        {
            OtherHelper.Begin();
        }
    }
}
" + _auditScopeStub;

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task AuditScopeUsage_CoalesceLeftOperandInUsing_DoesNotEmitDiagnostic()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run(AuditScope? fallback)
        {
            using var scope = AuditScope.Begin() ?? fallback;
        }
    }
}
" + _auditScopeStub;

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task AuditScopeUsage_DisposeBeforeAssignmentAnchor_EmitsAUD001()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void RunConditionalDisposeBeforeAssign()
        {
            AuditScope? scope = null;
            scope?.Dispose();
            scope = {|#0:AuditScope.Begin()|};
        }

        public void RunUsingBeforeAssign()
        {
            AuditScope? scope = null;
            using (scope) { }
            scope = {|#1:AuditScope.Begin()|};
        }
    }
}
" + _auditScopeStub;

        var expected0 = new DiagnosticResult(AuditScopeUsageAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("Begin");
        var expected1 = new DiagnosticResult(AuditScopeUsageAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(1)
            .WithArguments("Begin");

        await CSharpAnalyzerVerifier<AuditScopeUsageAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode, expected0, expected1);
    }

    [Fact]
    public async Task AuditScopeUsage_LocalTypedAsIDisposable_EmitsAUD001()
    {
        var testCode = @"
using System;
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run()
        {
            IDisposable scope = {|#0:AuditScope.Begin()|};
            scope.Dispose();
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
    public async Task SyncOverAsync_NonAwaitableTypesFakeNamespacesAndOutVar_DoNotEmitDiagnostic()
    {
        var testCode = @"
using System.Threading.Tasks;
using EricksonLopez.Auditing;

namespace NonAuditing
{
    public class Helper
    {
        public Task DoWorkAsync() => Task.CompletedTask;
    }
}

namespace TestApp
{
    public class SampleClass
    {
        private static bool TryGetTask(out Task task)
        {
            task = Task.CompletedTask;
            return true;
        }

        public void Run(IAuditStore store, NonAuditing.Helper other)
        {
            _ = store.QueryAsync().ConfigureAwait(""sync"").Result;
            store.AppendAsync().ConfigureAwait(""sync"").Wait();
            store.AppendAsync().ConfigureAwait(""sync"").GetAwaiter().GetResult();

            store.GetFakeTask().Wait();
            store.GetFakeConfigured().GetAwaiter().GetResult();
            store.GetBox().Wait();
            store.GetAdapter().AsTask().Wait();

            if (TryGetTask(out var outTask))
            {
                outTask.Wait();
            }

            Task tAfter = other.DoWorkAsync();
            tAfter.Wait();
            tAfter = store.AppendAsync();
        }
    }
}
" + _syncOverAsyncStub;

        await CSharpAnalyzerVerifier<SyncOverAsyncAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    /// <summary>
    /// Verifies ConfiguredValueTaskAwaitable, double parenthesization, chained AsTask+ConfigureAwait, and nested block reassignment tracking.
    /// </summary>
    [Fact]
    public async Task SyncOverAsync_ConfiguredValueTaskNestedUnwrapsAndBlockScoping_EmitAUD004()
    {
        var testCode = @"
using System.Threading.Tasks;
using EricksonLopez.Auditing;

namespace NonAuditing
{
    public class Helper
    {
        public Task DoWorkAsync() => Task.CompletedTask;
    }
}

namespace TestApp
{
    public class SampleClass
    {
        private static bool TryGetTask(out Task task)
        {
            task = Task.CompletedTask;
            return true;
        }

        public void Run(IAuditStore store, NonAuditing.Helper other, bool flag)
        {
            store.AppendValueAsync().ConfigureAwait(false).GetAwaiter().{|#0:GetResult|}();
            _ = store.CountValueAsync().ConfigureAwait(false).GetAwaiter().{|#1:GetResult|}();

            ((store.AppendAsync())).{|#2:Wait|}();
            _ = store.CountValueAsync().AsTask().ConfigureAwait(false).GetAwaiter().{|#3:GetResult|}();

            Task tOuter = other.DoWorkAsync();
            tOuter = store.AppendAsync();
            if (flag)
            {
                tOuter.{|#4:Wait|}();
            }

            if (TryGetTask(out var tOut))
            {
                tOut = store.AppendAsync();
                tOut.{|#5:Wait|}();
            }
        }
    }
}
" + _syncOverAsyncStub;

        var expected0 = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("GetAwaiter().GetResult()", "AppendValueAsync");
        var expected1 = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(1)
            .WithArguments("GetAwaiter().GetResult()", "CountValueAsync");
        var expected2 = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(2)
            .WithArguments("Wait()", "AppendAsync");
        var expected3 = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(3)
            .WithArguments("GetAwaiter().GetResult()", "CountValueAsync");
        var expected4 = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(4)
            .WithArguments("Wait()", "AppendAsync");
        var expected5 = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(5)
            .WithArguments("Wait()", "AppendAsync");

        await CSharpAnalyzerVerifier<SyncOverAsyncAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(
            testCode,
            expected0,
            expected1,
            expected2,
            expected3,
            expected4,
            expected5);
    }
}
