// Copyright © Erickson Lopez. MIT License.
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.CodeAnalysis.Testing.Verifiers;
using Xunit;

namespace EricksonLopez.Auditing.Analyzers.Tests;

public sealed class SyncOverAsyncAnalyzerTests
{
    private const string _auditingStub = @"
namespace EricksonLopez.Auditing
{
    public interface IAuditStore
    {
        System.Threading.Tasks.Task AppendAsync();
        System.Threading.Tasks.Task<int> QueryAsync();
    }
}
";

    [Fact]
    public async Task SyncOverAsync_WaitOnAppendAsync_EmitsAUD004()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run(IAuditStore store)
        {
            store.AppendAsync().{|#0:Wait|}();
        }
    }
}
" + _auditingStub;

        var expected = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("Wait()", "AppendAsync");

        await CSharpAnalyzerVerifier<SyncOverAsyncAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode, expected);
    }

    [Fact]
    public async Task SyncOverAsync_ResultOnQueryAsync_EmitsAUD004()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public int Run(IAuditStore store)
        {
            return store.QueryAsync().{|#0:Result|};
        }
    }
}
" + _auditingStub;

        var expected = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("Result", "QueryAsync");

        await CSharpAnalyzerVerifier<SyncOverAsyncAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode, expected);
    }

    [Fact]
    public async Task SyncOverAsync_GetAwaiterGetResultOnAppendAsync_EmitsAUD004()
    {
        var testCode = @"
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public void Run(IAuditStore store)
        {
            store.AppendAsync().GetAwaiter().{|#0:GetResult|}();
        }
    }
}
" + _auditingStub;

        var expected = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("GetAwaiter().GetResult()", "AppendAsync");

        await CSharpAnalyzerVerifier<SyncOverAsyncAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode, expected);
    }

    [Fact]
    public async Task AsyncAwait_OnAppendAsync_DoesNotEmitDiagnostic()
    {
        var testCode = @"
using System.Threading.Tasks;
using EricksonLopez.Auditing;

namespace TestApp
{
    public class SampleClass
    {
        public async Task RunAsync(IAuditStore store)
        {
            await store.AppendAsync();
            var count = await store.QueryAsync();
        }
    }
}
" + _auditingStub;

        await CSharpAnalyzerVerifier<SyncOverAsyncAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode);
    }

    [Fact]
    public async Task SyncOverAsync_SplitStatementLocalAndValueTask_EmitsAUD004()
    {
        var testCode = @"
using System.Threading.Tasks;
using EricksonLopez.Auditing;

namespace EricksonLopez.Auditing
{
    public interface IValueTaskAuditStore
    {
        System.Threading.Tasks.ValueTask AppendValueAsync();
        System.Threading.Tasks.ValueTask<int> CountValueAsync();
    }
}

namespace TestApp
{
    public class SampleClass
    {
        public void Run(IAuditStore store, IValueTaskAuditStore vtStore)
        {
            var pending = store.AppendAsync();
            pending.ConfigureAwait(false).GetAwaiter().{|#0:GetResult|}();

            var valueTask = vtStore.CountValueAsync();
            _ = valueTask.AsTask().{|#1:Result|};
        }
    }
}
" + _auditingStub;

        var expected0 = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("GetAwaiter().GetResult()", "AppendAsync");
        var expected1 = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(1)
            .WithArguments("Result", "CountValueAsync");

        await CSharpAnalyzerVerifier<SyncOverAsyncAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode, expected0, expected1);
    }

    [Fact]
    public void SyncOverAsyncAnalyzer_SupportedDiagnosticMetadata_IsValid()
    {
        var analyzer = new SyncOverAsyncAnalyzer();
        var rule = Assert.Single(analyzer.SupportedDiagnostics);
        Assert.Equal("AUD004", rule.Id);
        Assert.True(rule.IsEnabledByDefault);
        Assert.False(string.IsNullOrWhiteSpace(rule.Title.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.False(string.IsNullOrWhiteSpace(rule.MessageFormat.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.False(string.IsNullOrWhiteSpace(rule.Description.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task SyncOverAsync_IgnoresNonAuditingTasks_AndCatchesReassignedLocalsAndConfiguredValueTask()
    {
        var testCode = @"
using System.Threading.Tasks;
using EricksonLopez.Auditing;

namespace NonAuditing
{
    public class Helper
    {
        public Task DoWorkAsync() => Task.CompletedTask;
        public int NotATask() => 1;
    }
}

namespace TestApp
{
    public class SampleClass
    {
        public void Run(IAuditStore store, NonAuditing.Helper other)
        {
            other.DoWorkAsync().Wait();
            _ = other.NotATask();

            Task t = other.DoWorkAsync();
            t = store.AppendAsync();
            t.{|#0:Wait|}();

            var configured = store.AppendAsync().ConfigureAwait(false);
            configured.GetAwaiter().{|#1:GetResult|}();
        }
    }
}
" + _auditingStub;

        var expected0 = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(0)
            .WithArguments("Wait()", "AppendAsync");
        var expected1 = new DiagnosticResult(SyncOverAsyncAnalyzer.DiagnosticId, DiagnosticSeverity.Warning)
            .WithLocation(1)
            .WithArguments("GetAwaiter().GetResult()", "AppendAsync");

        await CSharpAnalyzerVerifier<SyncOverAsyncAnalyzer, DefaultVerifier>.VerifyAnalyzerAsync(testCode, expected0, expected1);
    }
}
