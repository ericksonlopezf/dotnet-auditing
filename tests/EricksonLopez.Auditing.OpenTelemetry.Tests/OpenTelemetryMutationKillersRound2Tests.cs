// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.OpenTelemetry.Tests;

public sealed class OpenTelemetryMutationKillersRound2Tests
{
    private static readonly object?[] _expectedPlaneActivityTags = { null, "TENANT", "M2M", "BOOTSTRAP" };
    private static readonly AuditRecord[] _nullAuditRecordBatch = { null! };

    private sealed class SpyAuditStore : IAuditStore, IDisposable
    {
        public List<AuditRecord> Appended { get; } = new();
        public int AppendBatchCallCount { get; private set; }
        public int QueryCallCount { get; private set; }
        public int DisposedCount { get; private set; }
        public bool ShouldThrowOnAppend { get; set; }
        public bool ShouldThrowOnAppendBatch { get; set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (ShouldThrowOnAppend)
            {
                throw new InvalidOperationException("Append failure");
            }

            Appended.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            AppendBatchCallCount++;
            if (ShouldThrowOnAppendBatch)
            {
                throw new InvalidOperationException("Batch failure");
            }

            Appended.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            QueryCallCount++;
            return ValueTask.FromResult(new AuditQueryResult(Appended, null, false));
        }

        public void Dispose() => DisposedCount++;
    }

    private sealed class ChainHeadSpyStore : IAuditStore, IAuditChainHeadProvider
    {
        public int QueryCallCount { get; private set; }
        public string? HeadToReturn { get; set; } = "head-from-provider";

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            QueryCallCount++;
            return ValueTask.FromResult(new AuditQueryResult(Array.Empty<AuditRecord>(), null, false));
        }

        public ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(HeadToReturn);
    }

    private sealed class FakeVerifier : IAuditIntegrityVerifier
    {
        public ValueTask<AuditIntegrityVerificationResult> VerifyChainAsync(
            string tenantId,
            DateTimeOffset from,
            DateTimeOffset until,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(new AuditIntegrityVerificationResult(true, 3, null, null));
        }
    }

    private sealed class FakeAuditBuilder : IAuditBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();

        public IAuditBuilder UseActorProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TProvider>()
            where TProvider : class, IAuditActorProvider => this;

        public IAuditBuilder EnableIntegrityChain() => this;

        public IAuditBuilder UseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TStore>()
            where TStore : class, IAuditStore => this;
    }

    private static (MeterListener Listener, List<(string Name, long Value, Dictionary<string, object?> Tags)> Longs, List<(string Name, double Value)> Doubles) StartMeterListener(
        bool enableRecordsFailed = true)
    {
        var longs = new List<(string, long, Dictionary<string, object?>)>();
        var doubles = new List<(string, double)>();
        var listener = new MeterListener();
        listener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == AuditMetrics.MeterName &&
                (enableRecordsFailed || inst.Name != "audit.records_failed"))
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        listener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var kv in tags)
            {
                dict[kv.Key] = kv.Value;
            }
            lock (longs)
            {
                longs.Add((inst.Name, val, dict));
            }
        });
        listener.SetMeasurementEventCallback<double>((inst, val, _, _) =>
        {
            lock (doubles)
            {
                doubles.Add((inst.Name, val));
            }
        });
        listener.Start();
        return (listener, longs, doubles);
    }

    /// <summary>
    /// Verifies AuditMetrics.PrivilegedSecurityRecords metadata and Verifier options fallback / tenant metric tagging.
    /// </summary>
    [Fact]
    public async Task AuditMetricsAndVerifierOptions_DescriptionsAndTenantTagging_AreAccurate()
    {
        AuditMetrics.PrivilegedSecurityRecords.Name.Should().Be("audit.privileged_security_records");
        AuditMetrics.PrivilegedSecurityRecords.Description.Should().Be(
            "Number of privileged, impersonated, BreakGlass, or Genesis security audit records persisted.");
        AuditMetrics.PrivilegedSecurityRecords.Meter.Name.Should().Be("EricksonLopez.Auditing");
        AuditMetrics.PrivilegedSecurityRecords.Meter.Version.Should().Be("3.1.0");

        var (meterListener, longs, _) = StartMeterListener();
        using (meterListener)
        {
            var verifier = new OpenTelemetryAuditIntegrityVerifierDecorator(
                new FakeVerifier(),
                new AuditingOpenTelemetryOptions { IncludeTenantIdInMetrics = true });

            var result = await verifier.VerifyChainAsync("tenant-metrics", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow);
            result.IsValid.Should().BeTrue();

            var metric = longs.Last(m => m.Name == "audit.integrity_verifications");
            metric.Tags.Should().ContainKey(AuditActivitySource.Tags.TenantId);
            metric.Tags[AuditActivitySource.Tags.TenantId].Should().Be("tenant-metrics");
            metric.Tags["audit.verification_valid"].Should().Be(true);
        }
    }

    /// <summary>
    /// Verifies DI extension configure callback, single-wrap idempotency across instance and factory registrations, and descriptor removal.
    /// </summary>
    [Fact]
    public async Task AddOpenTelemetryInstrumentation_ConfigureCallbackAndIdempotency_DecoratesOnce()
    {
        var (meterListener, longs, _) = StartMeterListener();
        using (meterListener)
        {
            var activities = new List<Activity>();
            using var actListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == AuditActivitySource.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activities.Add
            };
            ActivitySource.AddActivityListener(actListener);

            // 1. Instance registrations + configure delegate + second idempotent call
            var builderInstance = new FakeAuditBuilder();
            builderInstance.Services.AddSingleton<IAuditStore>(new SpyAuditStore());
            builderInstance.Services.AddSingleton<IAuditIntegrityVerifier>(new FakeVerifier());
            builderInstance.AddOpenTelemetryInstrumentation(opts => opts.IncludeTenantIdInMetrics = true);
            builderInstance.AddOpenTelemetryInstrumentation();

            builderInstance.Services.Count(d => d.ServiceType == typeof(IAuditIntegrityVerifier)).Should().Be(1);

            using (var sp = builderInstance.Services.BuildServiceProvider())
            {
                var store = sp.GetRequiredService<IAuditStore>();
                var verifier = sp.GetRequiredService<IAuditIntegrityVerifier>();

                await store.AppendAsync(AuditRecordBuilder.BuildDefault(tenantId: "t-di-1"));
                await verifier.VerifyChainAsync("t-di-1", DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);

                longs.Count(m => m.Name == "audit.records_appended").Should().Be(1);
                longs.Single(m => m.Name == "audit.records_appended").Tags[AuditActivitySource.Tags.TenantId].Should().Be("t-di-1");
                longs.Count(m => m.Name == "audit.integrity_verifications").Should().Be(1);
                longs.Single(m => m.Name == "audit.integrity_verifications").Tags[AuditActivitySource.Tags.TenantId].Should().Be("t-di-1");
                activities.Count(a => a.OperationName == "Audit.Append").Should().Be(1);
                activities.Count(a => a.OperationName == "Audit.VerifyChain").Should().Be(1);
            }

            longs.Clear();
            activities.Clear();

            // 2. Factory registrations + single & double instrumentation calls
            var builderFactory = new FakeAuditBuilder();
            builderFactory.Services.AddSingleton<IAuditStore>(_ => new SpyAuditStore());
            builderFactory.Services.AddSingleton<IAuditIntegrityVerifier>(_ => new FakeVerifier());
            builderFactory.AddOpenTelemetryInstrumentation();

            using (var sp1 = builderFactory.Services.BuildServiceProvider())
            {
                var store1 = sp1.GetRequiredService<IAuditStore>();
                var verifier1 = sp1.GetRequiredService<IAuditIntegrityVerifier>();
                verifier1.Should().BeOfType<OpenTelemetryAuditIntegrityVerifierDecorator>();

                await store1.AppendAsync(AuditRecordBuilder.BuildDefault(tenantId: "t-di-2"));
                await verifier1.VerifyChainAsync("t-di-2", DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);

                longs.Count(m => m.Name == "audit.records_appended").Should().Be(1);
                longs.Count(m => m.Name == "audit.integrity_verifications").Should().Be(1);
            }

            longs.Clear();
            activities.Clear();

            builderFactory.AddOpenTelemetryInstrumentation();
            using (var sp2 = builderFactory.Services.BuildServiceProvider())
            {
                var store2 = sp2.GetRequiredService<IAuditStore>();
                var verifier2 = sp2.GetRequiredService<IAuditIntegrityVerifier>();

                await store2.AppendAsync(AuditRecordBuilder.BuildDefault(tenantId: "t-di-3"));
                await verifier2.VerifyChainAsync("t-di-3", DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);

                longs.Count(m => m.Name == "audit.records_appended").Should().Be(1);
                longs.Count(m => m.Name == "audit.integrity_verifications").Should().Be(1);
                activities.Count(a => a.OperationName == "Audit.Append").Should().Be(1);
                activities.Count(a => a.OperationName == "Audit.VerifyChain").Should().Be(1);
            }

            // 3. Multiple IAuditIntegrityVerifier registrations only decorate the last one
            var builderMulti = new FakeAuditBuilder();
            var v1 = new FakeVerifier();
            var v2 = new FakeVerifier();
            builderMulti.Services.AddSingleton<IAuditIntegrityVerifier>(v1);
            builderMulti.Services.AddSingleton<IAuditIntegrityVerifier>(v2);
            builderMulti.AddOpenTelemetryInstrumentation();

            builderMulti.Services.Count(d => d.ServiceType == typeof(IAuditIntegrityVerifier)).Should().Be(2);
            builderMulti.Services.Any(d => ReferenceEquals(d.ImplementationInstance, v1)).Should().BeTrue();
        }
    }

    /// <summary>
    /// Verifies duration measurement sanity, empty batch short-circuit, chain head delegation/fallback, and synchronous disposal.
    /// </summary>
    [Fact]
    public async Task StoreDecorator_DurationEmptyBatchChainHeadAndDispose_BehaveAccurately()
    {
        var (meterListener, longs, doubles) = StartMeterListener();
        using (meterListener)
        {
            var activities = new List<Activity>();
            using var actListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == AuditActivitySource.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activities.Add
            };
            ActivitySource.AddActivityListener(actListener);

            var spy = new SpyAuditStore();
            using var decorator = new OpenTelemetryAuditStoreDecorator(
                spy,
                new AuditingOpenTelemetryOptions { IncludeTenantIdInMetrics = true });

            // Empty batch returns immediately without calling inner store or emitting telemetry
            await decorator.AppendBatchAsync(Array.Empty<AuditRecord>());
            spy.AppendBatchCallCount.Should().Be(0);
            activities.Should().BeEmpty();
            longs.Should().BeEmpty();
            doubles.Should().BeEmpty();

            // Duration sanity for AppendAsync and AppendBatchAsync
            var rec = AuditRecordBuilder.BuildDefault(tenantId: "t-dur");
            var swAppend = Stopwatch.StartNew();
            await decorator.AppendAsync(rec);
            swAppend.Stop();

            var appendDuration = doubles.Single(d => d.Name == "audit.append.duration_ms").Value;
            appendDuration.Should().BeGreaterThanOrEqualTo(0);
            appendDuration.Should().BeLessThanOrEqualTo(swAppend.Elapsed.TotalMilliseconds + 500);
            appendDuration.Should().BeLessThan(Stopwatch.GetElapsedTime(0).TotalMilliseconds);

            var appendMetric = longs.Single(m => m.Name == "audit.records_appended");
            appendMetric.Tags[AuditActivitySource.Tags.TenantId].Should().Be("t-dur");
            appendMetric.Tags["audit.outcome"].Should().Be("Success");

            doubles.Clear();
            var swBatch = Stopwatch.StartNew();
            await decorator.AppendBatchAsync(new[] { rec });
            swBatch.Stop();

            var batchDuration = doubles.Single(d => d.Name == "audit.append.duration_ms").Value;
            batchDuration.Should().BeGreaterThanOrEqualTo(0);
            batchDuration.Should().BeLessThanOrEqualTo(swBatch.Elapsed.TotalMilliseconds + 500);
            batchDuration.Should().BeLessThan(Stopwatch.GetElapsedTime(0).TotalMilliseconds);

            // Query metrics with IncludeTenantIdInMetrics = true
            await decorator.QueryAsync(new AuditQuery { TenantId = new TenantId("t-query"), PageSize = 5 });
            var queryMetric = longs.Single(m => m.Name == "audit.queries_executed");
            queryMetric.Tags[AuditActivitySource.Tags.TenantId].Should().Be("t-query");

            // Synchronous Dispose forwards to inner store
            decorator.Dispose();
            spy.DisposedCount.Should().Be(1);
        }

        // GetLatestIntegrityHashAsync delegation vs fallback
        var headProviderSpy = new ChainHeadSpyStore { HeadToReturn = "head-from-provider" };
        using var decWithProvider = new OpenTelemetryAuditStoreDecorator(headProviderSpy);
        (await decWithProvider.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().Be("head-from-provider");
        headProviderSpy.QueryCallCount.Should().Be(0);

        var emptyPlain = new SpyAuditStore();
        using var decEmpty = new OpenTelemetryAuditStoreDecorator(emptyPlain);
        (await decEmpty.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().BeNull();

        var populatedPlain = new SpyAuditStore();
        await populatedPlain.AppendAsync(AuditRecordBuilder.Create().WithTenant("t1").WithIntegrityHash("hash-rec-1").Build());
        using var decPopulated = new OpenTelemetryAuditStoreDecorator(populatedPlain);
        (await decPopulated.GetLatestIntegrityHashAsync(new TenantId("t1"))).Should().Be("hash-rec-1");
    }

    /// <summary>
    /// Verifies Activity.Current restoration on StartActivity exception and non-enrichment of unrelated Activity when no listener exists.
    /// </summary>
    [Fact]
    public async Task StoreDecorator_ActivityRestorationAndNullAuditActivityIsolation_PreserveOuterContext()
    {
        var inner = new SpyAuditStore();
        using var decorator = new OpenTelemetryAuditStoreDecorator(inner);
        var record = AuditRecordBuilder.BuildDefault(tenantId: "t-act");

        // 1. No AuditActivitySource listener -> TryStartActivity returns null -> external Activity.Current must NOT be enriched
        using (var external = new Activity("ExternalUnrelated").Start())
        {
            await decorator.AppendAsync(record);
            external.Tags.Should().BeEmpty();
        }

        Activity.Current = null;

        // 2. Throwing ActivityStarted listener restores Activity.Current (both when previous is non-null and when null)
        using var throwingListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == AuditActivitySource.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = _ => throw new InvalidOperationException("Simulated start fault")
        };
        ActivitySource.AddActivityListener(throwingListener);

        using (var outer = new Activity("OuterSpan").Start())
        {
            await decorator.AppendAsync(record);
            Activity.Current.Should().BeSameAs(outer);
        }

        Activity.Current = null;
        await decorator.AppendAsync(record);
        Activity.Current.Should().BeNull();
    }

    /// <summary>
    /// Verifies privileged record classification, execution plane wire codes, batch tenant attribution, undefined enums, and failure metrics.
    /// </summary>
    [Fact]
    public async Task StoreDecorator_PrivilegedMetricsWireCodesBatchAttributionAndFailures_AreExact()
    {
        var (meterListener, longs, _) = StartMeterListener();
        using (meterListener)
        {
            var activities = new List<Activity>();
            using var actListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == AuditActivitySource.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activities.Add
            };
            ActivitySource.AddActivityListener(actListener);

            var spy = new SpyAuditStore();
            using var decorator = new OpenTelemetryAuditStoreDecorator(
                spy,
                new AuditingOpenTelemetryOptions { IncludeTenantIdInMetrics = true });

            // 1. Standard record in AppendAsync must NOT increment privileged metric
            var std1 = AuditRecordBuilder.BuildDefault(tenantId: "t-std");
            await decorator.AppendAsync(std1);
            longs.Count(m => m.Name == "audit.privileged_security_records").Should().Be(0);

            // 2. Batch with two standard records BEFORE a PrivilegedControl+Control+NoImpersonation record
            var privControlOnly = AuditRecordBuilder.Create()
                .WithTenant("t-priv")
                .WithExecutionPlane(AuditExecutionPlane.Control)
                .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
                .Build();
            await decorator.AppendBatchAsync(new[] { std1, std1, privControlOnly });
            longs.Count(m => m.Name == "audit.privileged_security_records").Should().Be(1);
            longs.Single(m => m.Name == "audit.privileged_security_records")
                .Tags[AuditActivitySource.Tags.ExecutionPlane].Should().Be("CONTROL");

            // 3. Single-tenant batch omits audit.tenant_count; 3-tenant batch sets audit.tenant_count = 3
            await decorator.AppendBatchAsync(new[] { std1, std1 });
            var trueSingleAct = activities.Last(a => a.OperationName == "Audit.AppendBatch");
            trueSingleAct.GetTagItem(AuditActivitySource.Tags.TenantId).Should().Be("t-std");
            trueSingleAct.GetTagItem("audit.tenant_count").Should().BeNull();

            var rT1 = AuditRecordBuilder.BuildDefault(tenantId: "t-1");
            var rT2 = AuditRecordBuilder.BuildDefault(tenantId: "t-2");
            var rT3 = AuditRecordBuilder.BuildDefault(tenantId: "t-3");
            await decorator.AppendBatchAsync(new[] { rT1, rT2, rT3 });
            var multiBatchAct = activities.Last(a => a.OperationName == "Audit.AppendBatch");
            multiBatchAct.GetTagItem(AuditActivitySource.Tags.TenantId).Should().Be("mixed");
            multiBatchAct.GetTagItem("audit.tenant_count").Should().Be(3);

            // 4. Execution planes: Unspecified, Tenant, Service (M2M), Bootstrap
            longs.Clear();
            var impUnspecified = AuditRecordBuilder.Create()
                .WithTenant("t-planes")
                .WithExecutionPlane(AuditExecutionPlane.Unspecified)
                .WithImpersonation(AuditImpersonation.ForSupportSession("sup", "TKT", "Check"))
                .Build();
            var impTenant = AuditRecordBuilder.Create()
                .WithTenant("t-planes")
                .WithExecutionPlane(AuditExecutionPlane.Tenant)
                .WithImpersonation(AuditImpersonation.ForSupportSession("sup", "TKT", "Check"))
                .Build();
            var impService = AuditRecordBuilder.Create()
                .WithTenant("t-planes")
                .WithExecutionPlane(AuditExecutionPlane.Service)
                .WithImpersonation(AuditImpersonation.ForSupportSession("sup", "TKT", "Check"))
                .Build();
            var bootstrapRec = AuditRecordBuilder.Create()
                .WithTenant("t-planes")
                .WithExecutionPlane(AuditExecutionPlane.Bootstrap)
                .Build();

            await decorator.AppendAsync(impUnspecified);
            await decorator.AppendAsync(impTenant);
            await decorator.AppendAsync(impService);
            await decorator.AppendAsync(bootstrapRec);

            var planeMetricTags = longs
                .Where(m => m.Name == "audit.privileged_security_records")
                .Select(m => m.Tags[AuditActivitySource.Tags.ExecutionPlane])
                .ToArray();
            planeMetricTags.Should().Equal("UNSPECIFIED", "TENANT", "M2M", "BOOTSTRAP");

            var planeActTags = activities
                .Where(a => a.OperationName == "Audit.Append")
                .TakeLast(4)
                .Select(a => a.GetTagItem(AuditActivitySource.Tags.ExecutionPlane))
                .ToArray();
            planeActTags.Should().Equal(_expectedPlaneActivityTags);

            // 5. Undefined ActorType, Outcome, SecurityClassification -> "Unknown"
            var weirdActor = new AuditActor(AuditActorType.User, "u-weird");
            typeof(AuditActor).GetField("_type", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(weirdActor, (AuditActorType)250);
            var weirdRecord = AuditRecordBuilder.BuildDefault(tenantId: "t-weird") with { Actor = weirdActor };
            typeof(AuditRecord).GetField("_outcome", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(weirdRecord, (AuditOutcome)250);
            typeof(AuditRecord).GetField("_securityClassification", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(weirdRecord, (AuditSecurityClassification)250);

            longs.Clear();
            await decorator.AppendAsync(weirdRecord);
            var weirdAct = activities.Last(a => a.OperationName == "Audit.Append");
            weirdAct.GetTagItem(AuditActivitySource.Tags.ActorType).Should().Be("Unknown");
            weirdAct.GetTagItem(AuditActivitySource.Tags.Outcome).Should().Be("Unknown");
            weirdAct.GetTagItem(AuditActivitySource.Tags.SecurityClassification).Should().Be("Unknown");
            longs.Single(m => m.Name == "audit.records_appended").Tags["audit.outcome"].Should().Be("Unknown");

            // 6. Uninitialized AuditContext (null TenantId.Value) in batch -> empty string attribution
            var uninitCtx = (AuditContext)RuntimeHelpers.GetUninitializedObject(typeof(AuditContext));
            typeof(AuditContext).GetField("_source", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(uninitCtx, "Test");
            var nullTenantRec1 = AuditRecordBuilder.BuildDefault(tenantId: "x") with { Context = uninitCtx };
            var nullTenantRec2 = AuditRecordBuilder.BuildDefault(tenantId: "x") with { Context = uninitCtx };
            await decorator.AppendBatchAsync(new[] { nullTenantRec1, nullTenantRec2 });
            var nullTenantAct = activities.Last(a => a.OperationName == "Audit.AppendBatch");
            nullTenantAct.GetTagItem(AuditActivitySource.Tags.TenantId).Should().Be(string.Empty);

            // 7. Failure metrics for AppendAsync, AppendBatchAsync, and null-element batch (TryResolveBatchTenantAttribution catch)
            longs.Clear();
            spy.ShouldThrowOnAppend = true;
            var failRec = AuditRecordBuilder.Create().WithTenant("t-fail").WithOutcome(AuditOutcome.Failure).Build();
            Func<Task> failAppend = () => decorator.AppendAsync(failRec).AsTask();
            await failAppend.Should().ThrowAsync<InvalidOperationException>();

            var failAppendMetric = longs.Single(m => m.Name == "audit.records_failed");
            failAppendMetric.Value.Should().Be(1L);
            failAppendMetric.Tags[AuditActivitySource.Tags.TenantId].Should().Be("t-fail");
            failAppendMetric.Tags["audit.outcome"].Should().Be("Failure");

            longs.Clear();
            spy.ShouldThrowOnAppendBatch = true;
            Func<Task> failBatch = () => decorator.AppendBatchAsync(new[] { failRec, failRec }).AsTask();
            await failBatch.Should().ThrowAsync<InvalidOperationException>();

            var failBatchMetric = longs.Single(m => m.Name == "audit.records_failed");
            failBatchMetric.Value.Should().Be(2L);
            failBatchMetric.Tags[AuditActivitySource.Tags.TenantId].Should().Be("t-fail");

            longs.Clear();
            Func<Task> failNullElemBatch = () => decorator.AppendBatchAsync(_nullAuditRecordBatch).AsTask();
            await failNullElemBatch.Should().ThrowAsync<InvalidOperationException>();

            var failNullMetric = longs.Single(m => m.Name == "audit.records_failed");
            failNullMetric.Tags[AuditActivitySource.Tags.TenantId].Should().Be(string.Empty);
        }

        // 8. Failure when RecordsFailed instrument is disabled (only duration enabled)
        var (durOnlyListener, durLongs, durDoubles) = StartMeterListener(enableRecordsFailed: false);
        using (durOnlyListener)
        {
            var failingSpy = new SpyAuditStore { ShouldThrowOnAppend = true };
            using var dec = new OpenTelemetryAuditStoreDecorator(failingSpy);
            Func<Task> failAct = () => dec.AppendAsync(AuditRecordBuilder.BuildDefault(tenantId: "t-disabled")).AsTask();
            await failAct.Should().ThrowAsync<InvalidOperationException>();

            durLongs.Should().BeEmpty();
            durDoubles.Should().ContainSingle(d => d.Name == "audit.append.duration_ms");
        }
    }

    private sealed class TransactionalSpyAuditStore : ITransactionalAuditStore
    {
        public List<AuditRecord> Appended { get; } = new();
        public int TxAppendCalls { get; private set; }
        public int TxBatchCalls { get; private set; }
        public bool ShouldThrowOnTxAppend { get; set; }
        public bool ShouldThrowOnTxBatch { get; set; }
        public bool ShouldThrowOnQuery { get; set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            Appended.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendAsync(
            AuditRecord record,
            System.Data.IDbConnection connection,
            System.Data.IDbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
        {
            TxAppendCalls++;
            if (ShouldThrowOnTxAppend)
            {
                throw new InvalidOperationException("Tx append failure");
            }
            Appended.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            Appended.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(
            IReadOnlyList<AuditRecord> records,
            System.Data.IDbConnection connection,
            System.Data.IDbTransaction? transaction = null,
            CancellationToken cancellationToken = default)
        {
            TxBatchCalls++;
            if (ShouldThrowOnTxBatch)
            {
                throw new InvalidOperationException("Tx batch failure");
            }
            Appended.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            if (ShouldThrowOnQuery)
            {
                throw new InvalidOperationException("Query failure");
            }
            return ValueTask.FromResult(new AuditQueryResult(Appended, null, false));
        }
    }

    private sealed class ThrowingVerifier : IAuditIntegrityVerifier
    {
        public ValueTask<AuditIntegrityVerificationResult> VerifyChainAsync(
            string tenantId,
            DateTimeOffset from,
            DateTimeOffset until,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Verifier explosion");
        }
    }

    [Fact]
    public async Task TransactionalStoreAndVerifier_SuccessFailureNullEmptyAndUnsupportedBranches_EmitExactTelemetry()
    {
        var (meterListener, longs, doubles) = StartMeterListener();
        using (meterListener)
        {
            var activities = new List<Activity>();
            using var actListener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == AuditActivitySource.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activities.Add
            };
            ActivitySource.AddActivityListener(actListener);

            var fakeConn = NSubstitute.Substitute.For<System.Data.IDbConnection>();
            var rec = AuditRecordBuilder.BuildDefault(tenantId: "t-tx");

            // 1. Null guards & NotSupportedException on non-transactional inner store
            using (var nonTxDec = new OpenTelemetryAuditStoreDecorator(new SpyAuditStore()))
            {
                Func<Task> nullRec = () => nonTxDec.AppendAsync(null!, fakeConn).AsTask();
                await nullRec.Should().ThrowAsync<ArgumentNullException>();

                Func<Task> nullConn = () => nonTxDec.AppendAsync(rec, null!).AsTask();
                await nullConn.Should().ThrowAsync<ArgumentNullException>();

                Func<Task> unsupportedAppend = () => nonTxDec.AppendAsync(rec, fakeConn).AsTask();
                (await unsupportedAppend.Should().ThrowAsync<NotSupportedException>())
                    .Which.Message.Should().Contain(nameof(SpyAuditStore)).And.Contain(nameof(ITransactionalAuditStore));

                Func<Task> nullBatch = () => nonTxDec.AppendBatchAsync(null!, fakeConn).AsTask();
                await nullBatch.Should().ThrowAsync<ArgumentNullException>();

                Func<Task> nullBatchConn = () => nonTxDec.AppendBatchAsync(new[] { rec }, null!).AsTask();
                await nullBatchConn.Should().ThrowAsync<ArgumentNullException>();

                // Empty batch returns early even before checking ITransactionalAuditStore
                await nonTxDec.AppendBatchAsync(Array.Empty<AuditRecord>(), fakeConn);

                Func<Task> unsupportedBatch = () => nonTxDec.AppendBatchAsync(new[] { rec }, fakeConn).AsTask();
                (await unsupportedBatch.Should().ThrowAsync<NotSupportedException>())
                    .Which.Message.Should().Contain(nameof(SpyAuditStore)).And.Contain(nameof(ITransactionalAuditStore));
            }

            // 2. Transactional AppendAsync & AppendBatchAsync success and failure + QueryAsync duration & failure
            var txSpy = new TransactionalSpyAuditStore();
            using (var txDec = new OpenTelemetryAuditStoreDecorator(txSpy))
            {
                await txDec.AppendAsync(rec, fakeConn);
                txSpy.TxAppendCalls.Should().Be(1);
                activities.Last(a => a.OperationName == "Audit.Append").GetTagItem(AuditActivitySource.Tags.TenantId).Should().Be("t-tx");
                longs.Count(m => m.Name == "audit.records_appended").Should().Be(1);
                doubles.Last(d => d.Name == "audit.append.duration_ms").Value.Should().BeLessThan(Stopwatch.GetElapsedTime(0).TotalMilliseconds);

                doubles.Clear();
                longs.Clear();
                await txDec.AppendBatchAsync(new[] { rec, rec }, fakeConn);
                txSpy.TxBatchCalls.Should().Be(1);
                activities.Last(a => a.OperationName == "Audit.AppendBatch").GetTagItem("audit.batch_size").Should().Be(2);
                longs.Single(m => m.Name == "audit.records_appended").Value.Should().Be(2L);
                doubles.Single(d => d.Name == "audit.append.duration_ms").Value.Should().BeLessThan(Stopwatch.GetElapsedTime(0).TotalMilliseconds);

                doubles.Clear();
                longs.Clear();
                txSpy.ShouldThrowOnTxAppend = true;
                Func<Task> failTxAppend = () => txDec.AppendAsync(rec, fakeConn).AsTask();
                await failTxAppend.Should().ThrowAsync<InvalidOperationException>();
                var errAppendAct = activities.Last(a => a.OperationName == "Audit.Append");
                errAppendAct.Status.Should().Be(ActivityStatusCode.Error);
                errAppendAct.StatusDescription.Should().Be("Tx append failure");
                longs.Single(m => m.Name == "audit.records_failed").Value.Should().Be(1L);
                doubles.Single(d => d.Name == "audit.append.duration_ms").Value.Should().BeLessThan(Stopwatch.GetElapsedTime(0).TotalMilliseconds);

                doubles.Clear();
                longs.Clear();
                txSpy.ShouldThrowOnTxBatch = true;
                Func<Task> failTxBatch = () => txDec.AppendBatchAsync(new[] { rec, rec }, fakeConn).AsTask();
                await failTxBatch.Should().ThrowAsync<InvalidOperationException>();
                var errBatchAct = activities.Last(a => a.OperationName == "Audit.AppendBatch");
                errBatchAct.Status.Should().Be(ActivityStatusCode.Error);
                errBatchAct.StatusDescription.Should().Be("Tx batch failure");
                longs.Single(m => m.Name == "audit.records_failed").Value.Should().Be(2L);
                doubles.Single(d => d.Name == "audit.append.duration_ms").Value.Should().BeLessThan(Stopwatch.GetElapsedTime(0).TotalMilliseconds);

                doubles.Clear();
                await txDec.QueryAsync(new AuditQuery { TenantId = new TenantId("t-tx"), PageSize = 10 });
                doubles.Single(d => d.Name == "audit.query.duration_ms").Value.Should().BeLessThan(Stopwatch.GetElapsedTime(0).TotalMilliseconds);

                doubles.Clear();
                txSpy.ShouldThrowOnQuery = true;
                Func<Task> failQuery = () => txDec.QueryAsync(new AuditQuery { TenantId = new TenantId("t-tx"), PageSize = 10 }).AsTask();
                await failQuery.Should().ThrowAsync<InvalidOperationException>();
                activities.Last(a => a.OperationName == "Audit.Query").Status.Should().Be(ActivityStatusCode.Error);
                doubles.Single(d => d.Name == "audit.query.duration_ms").Value.Should().BeLessThan(Stopwatch.GetElapsedTime(0).TotalMilliseconds);
            }

            // 3. Verifier decorator sets Activity error status when inner verifier throws
            var throwingVerifier = new OpenTelemetryAuditIntegrityVerifierDecorator(new ThrowingVerifier());
            Func<Task> failVerify = () => throwingVerifier.VerifyChainAsync("t-err", DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow).AsTask();
            await failVerify.Should().ThrowAsync<InvalidOperationException>();
            var verifyErrAct = activities.Last(a => a.OperationName == "Audit.VerifyChain");
            verifyErrAct.Status.Should().Be(ActivityStatusCode.Error);
            verifyErrAct.StatusDescription.Should().Be("Verifier explosion");
        }
    }
}
