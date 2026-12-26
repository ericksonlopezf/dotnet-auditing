// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.OpenTelemetry;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EricksonLopez.Auditing.OpenTelemetry.Tests;

public sealed class OpenTelemetryDecoratorTests
{
    public class FakeAuditStore : IAuditStore
    {
        public List<AuditRecord> Appended { get; } = new();
        public bool ShouldThrowOnAppend { get; set; }
        public bool ShouldThrowOnAppendBatch { get; set; }
        public bool ShouldThrowOnQuery { get; set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            if (ShouldThrowOnAppend)
            {
                throw new InvalidOperationException("Store append failed");
            }

            Appended.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            if (ShouldThrowOnAppendBatch)
            {
                throw new InvalidOperationException("Store append batch failed");
            }

            Appended.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            if (ShouldThrowOnQuery)
            {
                throw new InvalidOperationException("Store query failed");
            }

            return ValueTask.FromResult(new AuditQueryResult(Appended, null, false));
        }
    }

    private sealed class FakeIntegrityVerifier : IAuditIntegrityVerifier
    {
        public bool ShouldPass { get; set; } = true;

        public ValueTask<AuditIntegrityVerificationResult> VerifyChainAsync(
            string tenantId,
            DateTimeOffset from,
            DateTimeOffset until,
            CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(new AuditIntegrityVerificationResult(
                IsValid: ShouldPass,
                VerifiedCount: 10,
                FirstFailedRecordId: ShouldPass ? null : Guid.NewGuid(),
                FailureReason: ShouldPass ? null : "Tampered"));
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

    private sealed class MetricMeasurement
    {
        public string Name { get; init; } = "";
        public object Value { get; init; } = 0;
        public Dictionary<string, object?> Tags { get; init; } = new();
    }

    private static (MeterListener Listener, List<MetricMeasurement> Measurements) StartMeterListener()
    {
        var measurements = new List<MetricMeasurement>();
        var listener = new MeterListener();
        listener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == "EricksonLopez.Auditing")
            {
                l.EnableMeasurementEvents(inst);
            }
        };
        listener.SetMeasurementEventCallback<long>((inst, val, tags, state) =>
        {
            var dict = new Dictionary<string, object?>();
            foreach (var t in tags)
            {
                dict[t.Key] = t.Value;
            }
            lock (measurements)
            {
                measurements.Add(new MetricMeasurement { Name = inst.Name, Value = val, Tags = dict });
            }
        });
        listener.SetMeasurementEventCallback<double>((inst, val, tags, state) =>
        {
            var dict = new Dictionary<string, object?>();
            foreach (var t in tags)
            {
                dict[t.Key] = t.Value;
            }
            lock (measurements)
            {
                measurements.Add(new MetricMeasurement { Name = inst.Name, Value = val, Tags = dict });
            }
        });
        listener.Start();
        return (listener, measurements);
    }

    [Fact]
    public void OpenTelemetryAuditStoreDecorator_Constructor_NullInnerStore_ThrowsArgumentNullException()
    {
        Action act = () => _ = new OpenTelemetryAuditStoreDecorator(null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("innerStore");
    }

    [Fact]
    public async Task OpenTelemetryAuditStoreDecorator_AppendAsync_NullRecord_ThrowsArgumentNullException()
    {
        var decorator = new OpenTelemetryAuditStoreDecorator(new FakeAuditStore());
        Func<Task> act = async () => await decorator.AppendAsync(null!);
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("record");
    }

    [Fact]
    public async Task OpenTelemetryAuditStoreDecorator_AppendAsync_CreatesActivityAndDelegates()
    {
        var (meterListener, measurements) = StartMeterListener();
        using (meterListener)
        {
            Activity? capturedActivity = null;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "EricksonLopez.Auditing",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = act => capturedActivity = act
            };
            ActivitySource.AddActivityListener(listener);

            var inner = new FakeAuditStore();
            var decorator = new OpenTelemetryAuditStoreDecorator(inner);

            var record = new AuditRecord
            {
                Id = Guid.NewGuid(),
                OccurredAt = DateTimeOffset.UtcNow,
                Actor = new AuditActor(AuditActorType.User, "usr-1", "Bob"),
                Action = AuditAction.Create,
                Resource = new AuditResource("Document", "doc-1"),
                Outcome = AuditOutcome.Success,
                Context = new AuditContext("tenant-a", "App")
            };

            await decorator.AppendAsync(record);

            inner.Appended.Should().ContainSingle();
            inner.Appended[0].Id.Should().Be(record.Id);
            capturedActivity.Should().NotBeNull();
            capturedActivity!.OperationName.Should().Be("Audit.Append");
            capturedActivity.GetTagItem(AuditActivitySource.Tags.RecordId).Should().Be(record.Id.ToString());
            capturedActivity.GetTagItem(AuditActivitySource.Tags.TenantId).Should().Be("tenant-a");

            var metric = measurements.Should().Contain(m => m.Name == "audit.records_appended").Which;
            metric.Value.Should().Be(1L);
            metric.Tags.Should().NotContainKey(AuditActivitySource.Tags.TenantId);
            metric.Tags["audit.outcome"].Should().Be("Success");

            measurements.Should().Contain(m => m.Name == "audit.append.duration_ms");
        }
    }

    [Fact]
    public async Task OpenTelemetryAuditStoreDecorator_AppendAsync_WhenExceptionThrown_SetsActivityErrorAndThrows()
    {
        var (meterListener, measurements) = StartMeterListener();
        using (meterListener)
        {
            Activity? capturedActivity = null;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "EricksonLopez.Auditing",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = act =>
                {
                    if (act.OperationName == "Audit.Append")
                    {
                        capturedActivity = act;
                    }
                }
            };
            ActivitySource.AddActivityListener(listener);

            var inner = new FakeAuditStore { ShouldThrowOnAppend = true };
            var decorator = new OpenTelemetryAuditStoreDecorator(inner);

            var record = new AuditRecord
            {
                Id = Guid.NewGuid(),
                OccurredAt = DateTimeOffset.UtcNow,
                Actor = new AuditActor(AuditActorType.User, "usr-1"),
                Action = AuditAction.Create,
                Resource = new AuditResource("Doc", "1"),
                Outcome = AuditOutcome.Failure,
                Context = new AuditContext("tenant-err", "App")
            };

            Func<Task> act = async () => await decorator.AppendAsync(record);
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Store append failed");

            capturedActivity.Should().NotBeNull();
            capturedActivity!.Status.Should().Be(ActivityStatusCode.Error);
            capturedActivity.StatusDescription.Should().Be("Store append failed");

            var metric = measurements.Should().Contain(m => m.Name == "audit.records_failed").Which;
            metric.Value.Should().Be(1L);
            metric.Tags.Should().NotContainKey(AuditActivitySource.Tags.TenantId);
            metric.Tags["audit.outcome"].Should().Be("Failure");

            measurements.Should().Contain(m => m.Name == "audit.append.duration_ms");
        }
    }

    [Fact]
    public async Task OpenTelemetryAuditStoreDecorator_AppendBatchAsync_NullRecords_ThrowsArgumentNullException()
    {
        var decorator = new OpenTelemetryAuditStoreDecorator(new FakeAuditStore());
        Func<Task> act = async () => await decorator.AppendBatchAsync(null!);
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("records");
    }

    [Fact]
    public async Task OpenTelemetryAuditStoreDecorator_AppendBatchAsync_EmptyRecords_ReturnsImmediately()
    {
        var inner = new FakeAuditStore();
        var decorator = new OpenTelemetryAuditStoreDecorator(inner);

        await decorator.AppendBatchAsync(Array.Empty<AuditRecord>());

        inner.Appended.Should().BeEmpty();
    }

    [Fact]
    public async Task OpenTelemetryAuditStoreDecorator_AppendBatchAsync_DelegatesAndSetsBatchTags()
    {
        var (meterListener, measurements) = StartMeterListener();
        using (meterListener)
        {
            Activity? capturedActivity = null;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "EricksonLopez.Auditing",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = act => capturedActivity = act
            };
            ActivitySource.AddActivityListener(listener);

            var inner = new FakeAuditStore();
            var decorator = new OpenTelemetryAuditStoreDecorator(inner);

            var records = new[]
            {
                new AuditRecord
                {
                    Id = Guid.NewGuid(),
                    OccurredAt = DateTimeOffset.UtcNow,
                    Actor = new AuditActor(AuditActorType.User, "usr-1"),
                    Action = AuditAction.Create,
                    Resource = new AuditResource("Doc", "1"),
                    Outcome = AuditOutcome.Success,
                    Context = new AuditContext("t1", "App")
                },
                new AuditRecord
                {
                    Id = Guid.NewGuid(),
                    OccurredAt = DateTimeOffset.UtcNow,
                    Actor = new AuditActor(AuditActorType.User, "usr-2"),
                    Action = AuditAction.Update,
                    Resource = new AuditResource("Doc", "2"),
                    Outcome = AuditOutcome.Success,
                    Context = new AuditContext("t1", "App")
                }
            };

            await decorator.AppendBatchAsync(records);

            inner.Appended.Should().HaveCount(2);
            capturedActivity.Should().NotBeNull();
            capturedActivity!.OperationName.Should().Be("Audit.AppendBatch");
            capturedActivity.GetTagItem(AuditActivitySource.Tags.TenantId).Should().Be("t1");
            capturedActivity.GetTagItem("audit.batch_size").Should().Be(2);

            var metric = measurements.Should().Contain(m => m.Name == "audit.records_appended").Which;
            metric.Value.Should().Be(2L);
            metric.Tags.Should().NotContainKey(AuditActivitySource.Tags.TenantId);

            measurements.Should().Contain(m => m.Name == "audit.append.duration_ms");
        }
    }

    [Fact]
    public async Task OpenTelemetryAuditStoreDecorator_AppendBatchAsync_WhenExceptionThrown_SetsActivityErrorAndThrows()
    {
        var (meterListener, measurements) = StartMeterListener();
        using (meterListener)
        {
            Activity? capturedActivity = null;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "EricksonLopez.Auditing",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = act => capturedActivity = act
            };
            ActivitySource.AddActivityListener(listener);

            var inner = new FakeAuditStore { ShouldThrowOnAppendBatch = true };
            var decorator = new OpenTelemetryAuditStoreDecorator(inner);

            var records = new[]
            {
                new AuditRecord
                {
                    Id = Guid.NewGuid(),
                    OccurredAt = DateTimeOffset.UtcNow,
                    Actor = new AuditActor(AuditActorType.User, "usr-1"),
                    Action = AuditAction.Create,
                    Resource = new AuditResource("Doc", "1"),
                    Outcome = AuditOutcome.Success,
                    Context = new AuditContext("t1", "App")
                }
            };

            Func<Task> act = async () => await decorator.AppendBatchAsync(records);
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Store append batch failed");

            capturedActivity.Should().NotBeNull();
            capturedActivity!.Status.Should().Be(ActivityStatusCode.Error);
            capturedActivity.StatusDescription.Should().Be("Store append batch failed");

            var metric = measurements.Should().Contain(m => m.Name == "audit.records_failed").Which;
            metric.Value.Should().Be(1L);
            metric.Tags.Should().NotContainKey(AuditActivitySource.Tags.TenantId);

            measurements.Should().Contain(m => m.Name == "audit.append.duration_ms");
        }
    }

    [Fact]
    public async Task OpenTelemetryAuditStoreDecorator_QueryAsync_NullQuery_ThrowsArgumentNullException()
    {
        var decorator = new OpenTelemetryAuditStoreDecorator(new FakeAuditStore());
        Func<Task> act = async () => await decorator.QueryAsync(null!);
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("query");
    }

    [Fact]
    public async Task OpenTelemetryAuditStoreDecorator_QueryAsync_DelegatesAndSetsTenantTag()
    {
        var (meterListener, measurements) = StartMeterListener();
        using (meterListener)
        {
            Activity? capturedActivity = null;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "EricksonLopez.Auditing",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = act => capturedActivity = act
            };
            ActivitySource.AddActivityListener(listener);

            var inner = new FakeAuditStore();
            var decorator = new OpenTelemetryAuditStoreDecorator(inner);

            var result = await decorator.QueryAsync(new AuditQuery { TenantId = "t1" });

            result.Should().NotBeNull();
            capturedActivity.Should().NotBeNull();
            capturedActivity!.OperationName.Should().Be("Audit.Query");
            capturedActivity.GetTagItem(AuditActivitySource.Tags.TenantId).Should().Be("t1");

            var metric = measurements.Should().Contain(m => m.Name == "audit.queries_executed").Which;
            metric.Value.Should().Be(1L);
            metric.Tags.Should().NotContainKey(AuditActivitySource.Tags.TenantId);

            measurements.Should().Contain(m => m.Name == "audit.query.duration_ms");
        }
    }

    [Fact]
    public async Task OpenTelemetryAuditStoreDecorator_QueryAsync_WhenExceptionThrown_SetsActivityErrorAndThrows()
    {
        var (meterListener, measurements) = StartMeterListener();
        using (meterListener)
        {
            Activity? capturedActivity = null;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "EricksonLopez.Auditing",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = act => capturedActivity = act
            };
            ActivitySource.AddActivityListener(listener);

            var inner = new FakeAuditStore { ShouldThrowOnQuery = true };
            var decorator = new OpenTelemetryAuditStoreDecorator(inner);

            Func<Task> act = async () => await decorator.QueryAsync(new AuditQuery { TenantId = "t-fail" });
            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Store query failed");

            capturedActivity.Should().NotBeNull();
            capturedActivity!.Status.Should().Be(ActivityStatusCode.Error);
            capturedActivity.StatusDescription.Should().Be("Store query failed");

            measurements.Should().Contain(m => m.Name == "audit.query.duration_ms");
        }
    }

    [Fact]
    public void OpenTelemetryAuditIntegrityVerifierDecorator_Constructor_NullInner_ThrowsArgumentNullException()
    {
        Action act = () => _ = new OpenTelemetryAuditIntegrityVerifierDecorator(null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("innerVerifier");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenTelemetryAuditIntegrityVerifierDecorator_VerifyChainAsync_DelegatesAndRecordsStatus(bool shouldPass)
    {
        var (meterListener, measurements) = StartMeterListener();
        using (meterListener)
        {
            Activity? capturedActivity = null;
            using var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "EricksonLopez.Auditing",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = act => capturedActivity = act
            };
            ActivitySource.AddActivityListener(listener);

            var inner = new FakeIntegrityVerifier { ShouldPass = shouldPass };
            var decorator = new OpenTelemetryAuditIntegrityVerifierDecorator(inner);

            var result = await decorator.VerifyChainAsync("tenant-1", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow);

            result.IsValid.Should().Be(shouldPass);
            result.VerifiedCount.Should().Be(10);
            capturedActivity.Should().NotBeNull();
            capturedActivity!.OperationName.Should().Be("Audit.VerifyChain");
            capturedActivity.GetTagItem(AuditActivitySource.Tags.TenantId).Should().Be("tenant-1");

            var metric = measurements.Should().Contain(m => m.Name == "audit.integrity_verifications").Which;
            metric.Value.Should().Be(1L);
            metric.Tags.Should().NotContainKey(AuditActivitySource.Tags.TenantId);
            metric.Tags["audit.verification_valid"].Should().Be(shouldPass);
        }
    }

    [Fact]
    public void AddOpenTelemetryInstrumentation_NullBuilder_ThrowsArgumentNullException()
    {
        IAuditBuilder builder = null!;
        Action act = () => builder.AddOpenTelemetryInstrumentation();
        act.Should().Throw<ArgumentNullException>().WithParameterName("builder");
    }

    [Fact]
    public void AddOpenTelemetryInstrumentation_NoAuditStoreRegistered_DoesNotThrow()
    {
        var builder = new FakeAuditBuilder();
        var returned = builder.AddOpenTelemetryInstrumentation();
        returned.Should().BeSameAs(builder);
        builder.Services.Should().BeEmpty();
    }

    [Fact]
    public void AddOpenTelemetryInstrumentation_WithImplementationInstance_WrapsWithDecorator()
    {
        var builder = new FakeAuditBuilder();
        var rawStore = new FakeAuditStore();
        builder.Services.AddSingleton<IAuditStore>(rawStore);

        builder.AddOpenTelemetryInstrumentation();

        using var sp = builder.Services.BuildServiceProvider();
        var resolved = sp.GetRequiredService<IAuditStore>();
        resolved.Should().BeOfType<OpenTelemetryAuditStoreDecorator>();
    }

    [Fact]
    public void AddOpenTelemetryInstrumentation_WithImplementationFactory_WrapsWithDecorator()
    {
        var builder = new FakeAuditBuilder();
        builder.Services.AddSingleton<IAuditStore>(_ => new FakeAuditStore());

        builder.AddOpenTelemetryInstrumentation();

        using var sp = builder.Services.BuildServiceProvider();
        var resolved = sp.GetRequiredService<IAuditStore>();
        resolved.Should().BeOfType<OpenTelemetryAuditStoreDecorator>();
    }

    [Fact]
    public void AddOpenTelemetryInstrumentation_WithImplementationType_WrapsWithDecorator()
    {
        var builder = new FakeAuditBuilder();
        builder.Services.AddSingleton<IAuditStore, FakeAuditStore>();

        builder.AddOpenTelemetryInstrumentation();

        using var sp = builder.Services.BuildServiceProvider();
        var resolved = sp.GetRequiredService<IAuditStore>();
        resolved.Should().BeOfType<OpenTelemetryAuditStoreDecorator>();
    }

    [Fact]
    public void AddOpenTelemetryInstrumentation_WithMultipleServices_PreservesOthersAndReplacesStore()
    {
        var builder = new FakeAuditBuilder();
        builder.Services.AddSingleton("prefix_service");
        var rawStore = new FakeAuditStore();
        builder.Services.AddSingleton<IAuditStore>(rawStore);
        builder.Services.AddSingleton(new List<string>());

        builder.AddOpenTelemetryInstrumentation();

        builder.Services.Count.Should().Be(3);
        builder.Services.Should().Contain(d => d.ServiceType == typeof(string));
        builder.Services.Should().Contain(d => d.ServiceType == typeof(List<string>));
        var storeDesc = builder.Services.Single(d => d.ServiceType == typeof(IAuditStore));
        storeDesc.ImplementationInstance.Should().BeOfType<OpenTelemetryAuditStoreDecorator>();
    }

    [Fact]
    public void AddOpenTelemetryInstrumentation_WithMultipleImplementationTypes_OnlyDecoratesLastOne()
    {
        var builder = new FakeAuditBuilder();
        builder.Services.AddSingleton<IAuditStore, FakeAuditStore>();
        builder.Services.AddSingleton<IAuditStore, AlternativeAuditStore>();

        builder.AddOpenTelemetryInstrumentation();

        builder.Services.Should().Contain(d => d.ServiceType == typeof(IAuditStore) && d.ImplementationType == typeof(FakeAuditStore));
        builder.Services.Count(d => d.ServiceType == typeof(IAuditStore) && d.ImplementationFactory != null).Should().Be(1);
    }

    [Fact]
    public async Task AppendBatchAsync_MixedTenants_AttributesActivityAsMixed()
    {
        var store = new FakeAuditStore();
        using var decorator = new OpenTelemetryAuditStoreDecorator(store);
        var captured = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == AuditActivitySource.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Add,
        };
        ActivitySource.AddActivityListener(listener);

        var r1 = EricksonLopez.Auditing.Testing.AuditRecordBuilder.BuildDefault(tenantId: "tenant-1");
        var r2 = EricksonLopez.Auditing.Testing.AuditRecordBuilder.BuildDefault(tenantId: "tenant-2");

        await decorator.AppendBatchAsync(new[] { r1, r2 });

        var activity = captured.Single(a => a.OperationName == "Audit.AppendBatch");
        activity.GetTagItem(AuditActivitySource.Tags.TenantId).Should().Be("mixed");
    }

    [Fact]
    public async Task AppendAsync_UndefinedExecutionPlane_DoesNotThrowAndRecordsUnknown()
    {
        var store = new FakeAuditStore();
        using var decorator = new OpenTelemetryAuditStoreDecorator(store);
        var captured = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == AuditActivitySource.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Add,
        };
        ActivitySource.AddActivityListener(listener);

        var invalidContext = new AuditContext(new TenantId("t-plane"), "TestSource");
        typeof(AuditContext)
            .GetField("_executionPlane", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(invalidContext, (AuditExecutionPlane)99);
        var invalidPlaneRecord = EricksonLopez.Auditing.Testing.AuditRecordBuilder.BuildDefault(tenantId: "t-plane") with
        {
            Context = invalidContext,
        };

        await decorator.AppendAsync(invalidPlaneRecord);

        var activity = captured.Single(a => a.OperationName == "Audit.Append");
        activity.GetTagItem("audit.execution_plane").Should().Be("UNKNOWN");
    }

    [Fact]
    public async Task AppendAsync_WithIncludeTenantIdInMetricsEnabled_IncludesTenantTagOnMetric()
    {
        var store = new FakeAuditStore();
        using var decorator = new OpenTelemetryAuditStoreDecorator(
            store,
            new AuditingOpenTelemetryOptions { IncludeTenantIdInMetrics = true });

        var recorded = new List<(string Instrument, long Value, KeyValuePair<string, object?>[] Tags)>();
        using var meterListener = new MeterListener();
        meterListener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == AuditActivitySource.ActivitySourceName)
                l.EnableMeasurementEvents(inst);
        };
        meterListener.SetMeasurementEventCallback<long>((inst, val, tags, _) =>
            recorded.Add((inst.Name, val, tags.ToArray())));
        meterListener.Start();

        await decorator.AppendAsync(EricksonLopez.Auditing.Testing.AuditRecordBuilder.BuildDefault(tenantId: "tenant-opt-in"));

        var countMetric = recorded.Last(m => m.Instrument == "audit.records_appended");
        countMetric.Tags.ToDictionary(k => k.Key, k => k.Value)[AuditActivitySource.Tags.TenantId].Should().Be("tenant-opt-in");
    }

    [Fact]
    public async Task Decorator_ForwardsTransactionalChainHeadAndDisposal()
    {
        var inner = new FakeTransactionalAuditStore();
        var decorator = new OpenTelemetryAuditStoreDecorator(inner);

        ((ITransactionalAuditStore)decorator).Should().NotBeNull();
        var head = await decorator.GetLatestIntegrityHashAsync(new TenantId("t1"), null!, null);
        head.Should().Be("tx-head-hash");

        await decorator.DisposeAsync();
        inner.DisposedAsyncCount.Should().Be(1);
    }

    [Fact]
    public void AddOpenTelemetryInstrumentation_WhenIntegrityVerifierRegistered_DecoratesVerifier()
    {
        var builder = new FakeAuditBuilder();
        builder.Services.AddSingleton<IAuditStore, FakeAuditStore>();
        builder.Services.AddSingleton<IAuditIntegrityVerifier, FakeIntegrityVerifier>();

        builder.AddOpenTelemetryInstrumentation();

        using var sp = builder.Services.BuildServiceProvider();
        var verifier = sp.GetRequiredService<IAuditIntegrityVerifier>();
        verifier.Should().BeOfType<OpenTelemetryAuditIntegrityVerifierDecorator>();
    }

    [Fact]
    public async Task M6CH001_StoreDecorator_IsolatesThrowingActivityListenerAndMeterListenerCallbacks()
    {
        var inner = new FakeAuditStore();
        using var decorator = new OpenTelemetryAuditStoreDecorator(inner);
        var baseRecord = EricksonLopez.Auditing.Testing.AuditRecordBuilder.BuildDefault(tenantId: "tenant-otel-chaos");

        using var throwingActivityListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == AuditActivitySource.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = _ => throw new InvalidOperationException("Simulated ActivityStarted fault"),
            ActivityStopped = _ => throw new InvalidOperationException("Simulated ActivityStopped fault"),
        };
        ActivitySource.AddActivityListener(throwingActivityListener);

        using var throwingMeterListener = new MeterListener();
        throwingMeterListener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == AuditActivitySource.ActivitySourceName)
                l.EnableMeasurementEvents(inst);
        };
        throwingMeterListener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("Simulated MeterListener long fault"));
        throwingMeterListener.SetMeasurementEventCallback<double>((_, _, _, _) =>
            throw new InvalidOperationException("Simulated MeterListener double fault"));
        throwingMeterListener.Start();

        await decorator.AppendAsync(baseRecord);
        await decorator.AppendBatchAsync(new[] { baseRecord, baseRecord });
        var result = await decorator.QueryAsync(new AuditQuery { TenantId = new TenantId("tenant-otel-chaos"), PageSize = 10 });

        inner.Appended.Should().HaveCount(3);
        result.Should().NotBeNull();
    }

    [Fact]
    public async Task M6CH001_VerifierDecorator_IsolatesThrowingActivityListenerAndMeterListenerCallbacks()
    {
        var verifier = new OpenTelemetryAuditIntegrityVerifierDecorator(new FakeIntegrityVerifier { ShouldPass = true });

        using var throwingActivityListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == AuditActivitySource.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = _ => throw new InvalidOperationException("Simulated ActivityStarted fault"),
            ActivityStopped = _ => throw new InvalidOperationException("Simulated ActivityStopped fault"),
        };
        ActivitySource.AddActivityListener(throwingActivityListener);

        using var throwingMeterListener = new MeterListener();
        throwingMeterListener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == AuditActivitySource.ActivitySourceName)
                l.EnableMeasurementEvents(inst);
        };
        throwingMeterListener.SetMeasurementEventCallback<long>((_, _, _, _) =>
            throw new InvalidOperationException("Simulated MeterListener fault"));
        throwingMeterListener.Start();

        var result = await verifier.VerifyChainAsync("tenant-otel-verify", DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow);
        result.IsValid.Should().BeTrue();
        result.VerifiedCount.Should().Be(10);
    }

    [Fact]
    public async Task OpenTelemetry_MutationKillers_EnrichFallbackDisposalErrorMetricsAndDiIdempotency()
    {
        // 1. EnrichCurrentActivity edge cases (null record, null Activity.Current, undefined enums, Impersonation tickets/sessions)
        ((AuditRecord)null!).EnrichCurrentActivity();
        var recFull = EricksonLopez.Auditing.Testing.AuditRecordBuilder.Create()
            .WithTenant("t-otel-rich")
            .WithExecutionPlane(AuditExecutionPlane.Bootstrap)
            .WithOrganizationId("org-42")
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
            .WithImpersonation(AuditImpersonation.ForSupportSession("sup-1", "TKT-9", "Investigate", "sess-7"))
            .Build();
        recFull.EnrichCurrentActivity(); // Safe with Activity.Current == null

        var invalidActorCtxRecord = recFull with
        {
            Actor = new AuditActor(AuditActorType.User, "u1"),
        };
        var capturedActs = new List<Activity>();
        using (var actListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == AuditActivitySource.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = capturedActs.Add,
        })
        {
            ActivitySource.AddActivityListener(actListener);
            var recordedLong = new List<(string Name, Dictionary<string, object?> Tags)>();
            var recordedDouble = new List<string>();
            using var meterListener = new MeterListener();
            meterListener.InstrumentPublished = (inst, l) =>
            {
                if (inst.Meter.Name == AuditActivitySource.ActivitySourceName)
                    l.EnableMeasurementEvents(inst);
            };
            meterListener.SetMeasurementEventCallback<long>((inst, _, tags, _) =>
            {
                var dict = new Dictionary<string, object?>();
                foreach (var kv in tags) dict[kv.Key] = kv.Value;
                recordedLong.Add((inst.Name, dict));
            });
            meterListener.SetMeasurementEventCallback<double>((inst, _, _, _) => recordedDouble.Add(inst.Name));
            meterListener.Start();

            var inner = new FakeAuditStore();
            using var decWithTenantMetrics = new OpenTelemetryAuditStoreDecorator(inner, new AuditingOpenTelemetryOptions { IncludeTenantIdInMetrics = true });
            using var decDefault = new OpenTelemetryAuditStoreDecorator(inner);

            // Success batch with mixed tenants + IncludeTenantIdInMetrics = true + Privileged record
            var rPlain = EricksonLopez.Auditing.Testing.AuditRecordBuilder.BuildDefault(tenantId: "t-plain");
            await decWithTenantMetrics.AppendBatchAsync(new[] { recFull, rPlain });
            recordedLong.Should().Contain(m => m.Name == "audit.privileged_security_records");
            recordedLong.Should().Contain(m => m.Name == "audit.records_appended" && Equals(m.Tags[AuditActivitySource.Tags.TenantId], "mixed"));

            // Empty batch early return
            await decWithTenantMetrics.AppendBatchAsync(Array.Empty<AuditRecord>());
            await decDefault.QueryAsync(new AuditQuery { TenantId = new TenantId("t-plain"), PageSize = 5 });
            await decWithTenantMetrics.QueryAsync(new AuditQuery { TenantId = new TenantId("t-plain"), PageSize = 5 });

            // Failure paths record failure metrics & error status
            inner.ShouldThrowOnAppend = true;
            Func<Task> failAppend = () => decWithTenantMetrics.AppendAsync(recFull).AsTask();
            await failAppend.Should().ThrowAsync<InvalidOperationException>();

            inner.ShouldThrowOnAppendBatch = true;
            Func<Task> failBatch = () => decWithTenantMetrics.AppendBatchAsync(new[] { recFull }).AsTask();
            await failBatch.Should().ThrowAsync<InvalidOperationException>();

            inner.ShouldThrowOnQuery = true;
            Func<Task> failQuery = () => decWithTenantMetrics.QueryAsync(new AuditQuery { TenantId = new TenantId("t-plain"), PageSize = 5 }).AsTask();
            await failQuery.Should().ThrowAsync<InvalidOperationException>();

            recordedLong.Should().Contain(m => m.Name == "audit.records_failed");
            recordedDouble.Should().Contain("audit.query.duration_ms");

            // Non-chain-head-provider inner store fallback
            inner.ShouldThrowOnQuery = false;
            (await decDefault.GetLatestIntegrityHashAsync(new TenantId("t-plain"))).Should().BeNull();
        }

        // Verify DI idempotency + ImplementationFactory + ImplementationInstance + configure delegate for both Store & Verifier
        var builder = new FakeAuditBuilder();
        builder.Services.AddSingleton<IAuditStore>(_ => new FakeAuditStore());
        builder.Services.AddSingleton<IAuditIntegrityVerifier>(new FakeIntegrityVerifier());
        builder.AddOpenTelemetryInstrumentation(opts => opts.IncludeTenantIdInMetrics = true);
        builder.AddOpenTelemetryInstrumentation(); // Idempotent second call

        using var sp = builder.Services.BuildServiceProvider();
        sp.GetRequiredService<IAuditStore>().Should().BeOfType<OpenTelemetryAuditStoreDecorator>();
        sp.GetRequiredService<IAuditIntegrityVerifier>().Should().BeOfType<OpenTelemetryAuditIntegrityVerifierDecorator>();

        // Sync Dispose forwards cleanly
        var disposableInner = new FakeTransactionalAuditStore();
        using var syncDec = new OpenTelemetryAuditStoreDecorator(disposableInner);
        syncDec.Dispose();

        // Verifier with IncludeTenantIdInMetrics = true & throwing inner verifier
        var throwingVerifier = new ThrowingIntegrityVerifier();
        var otelThrowingVerifier = new OpenTelemetryAuditIntegrityVerifierDecorator(throwingVerifier, new AuditingOpenTelemetryOptions { IncludeTenantIdInMetrics = true });
        Func<Task> verifyFail = () => otelThrowingVerifier.VerifyChainAsync("t1", DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow).AsTask();
        await verifyFail.Should().ThrowAsync<InvalidOperationException>();
    }

    private sealed class ThrowingIntegrityVerifier : IAuditIntegrityVerifier
    {
        public ValueTask<AuditIntegrityVerificationResult> VerifyChainAsync(string tenantId, DateTimeOffset from, DateTimeOffset until, CancellationToken cancellationToken = default)
            => ValueTask.FromException<AuditIntegrityVerificationResult>(new InvalidOperationException("Verifier failed"));
    }

    private sealed class FakeTransactionalAuditStore : FakeAuditStore, ITransactionalAuditStore, ITransactionalAuditChainHeadProvider, IDisposable, IAsyncDisposable
    {
        public int DisposedAsyncCount { get; private set; }

        public ValueTask AppendAsync(AuditRecord record, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            Appended.Add(record);
            return ValueTask.CompletedTask;
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
        {
            Appended.AddRange(records);
            return ValueTask.CompletedTask;
        }

        public ValueTask<string?> GetLatestIntegrityHashAsync(TenantId tenantId, IDbConnection connection, IDbTransaction? transaction = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<string?>("tx-head-hash");

        public void Dispose() { }

        public ValueTask DisposeAsync()
        {
            DisposedAsyncCount++;
            return ValueTask.CompletedTask;
        }
    }

    public sealed class AlternativeAuditStore : FakeAuditStore { }
}
