// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class SecurityAlertAndCriticalityTests
{
    [Fact]
    public void SecurityAlertAuditStoreDecorator_NullInnerStore_ThrowsArgumentNullException()
    {
        Action act = () => _ = new SecurityAlertAuditStoreDecorator(null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("innerStore");
    }

    [Fact]
    public async Task SecurityAlertAuditStoreDecorator_GenesisBreakGlassBootstrapImpersonationAndDenied_EmitsExpectedAlerts()
    {
        var inner = new InMemoryAuditStore();
        var sink = new InMemoryAuditSecurityAlertSink();
        var logger = Substitute.For<ILogger<SecurityAlertAuditStoreDecorator>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var fixedTime = new FixedAuditTimeProvider(new DateTimeOffset(2026, 11, 21, 20, 0, 0, TimeSpan.Zero));

        var sut = new SecurityAlertAuditStoreDecorator(inner, new[] { sink }, fixedTime, logger);

        var genesisRecord = AuditRecordBuilder.Create()
            .WithTenant(AuditContext.ControlPlaneTenantId)
            .WithActor(AuditActorType.User, "genesis-001", "System Genesis")
            .WithAction(AuditAction.SecretRotated)
            .WithResource("SigningKey", "key-root-1")
            .AsGenesisActivity()
            .Build();

        var breakGlassRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-1")
            .WithActor(AuditActorType.User, "bg-admin-1")
            .WithAction(AuditAction.BreakGlassActivated)
            .WithResource("Tenant", "tenant-1")
            .AsBreakGlassActivity()
            .Build();

        var bootstrapRecord = AuditRecordBuilder.Create()
            .WithTenant(AuditContext.BootstrapTenantId)
            .WithActor(AuditActorType.SystemProcess, "bootstrapper")
            .WithAction(AuditAction.Create)
            .WithResource("RoleCatalog", "global")
            .WithExecutionPlane(AuditExecutionPlane.Bootstrap)
            .Build();

        var impersonatedRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-2")
            .WithActor(AuditActorType.User, "customer-user-9")
            .WithAction(AuditAction.Update)
            .WithResource("Account", "acc-9")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithSupportImpersonation("support-op-3", "SUP-303", "Fix account state", "sess-303")
            .Build();

        var deniedSecurityRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-2")
            .WithActor(AuditActorType.User, "intruder-1")
            .WithAction(AuditAction.GrantPermission)
            .WithResource("Role", "admin")
            .WithOutcome(AuditOutcome.Denied)
            .WithSecurityClassification(AuditSecurityClassification.SecuritySensitive)
            .Build();

        var routineRecord = AuditRecordBuilder.Create()
            .WithTenant("tenant-2")
            .WithActor(AuditActorType.User, "cashier-1")
            .WithAction(AuditAction.Create)
            .WithResource("Order", "ord-100")
            .Build();

        await sut.AppendAsync(genesisRecord);
        await sut.AppendBatchAsync(new[] { breakGlassRecord, bootstrapRecord, impersonatedRecord, deniedSecurityRecord, routineRecord });
        await sut.AppendBatchAsync(Array.Empty<AuditRecord>());

        inner.Count.Should().Be(6);
        sink.Count.Should().Be(5);
        sink.ForCode(SecurityAlertAuditStoreDecorator.GenesisAlertCode).Should().ContainSingle();
        sink.ForCode(SecurityAlertAuditStoreDecorator.BreakGlassAlertCode).Should().ContainSingle();
        sink.ForCode(SecurityAlertAuditStoreDecorator.BootstrapPlaneAlertCode).Should().ContainSingle();
        sink.ForCode(SecurityAlertAuditStoreDecorator.ImpersonationAlertCode).Should().ContainSingle();
        sink.ForCode(SecurityAlertAuditStoreDecorator.SecurityAccessDeniedAlertCode).Should().ContainSingle();
        sink.ForSeverity(AuditSecuritySeverity.Critical).Should().HaveCount(2);
        sink.ForSeverity(AuditSecuritySeverity.High).Should().ContainSingle();
        sink.ForSeverity(AuditSecuritySeverity.Warning).Should().HaveCount(2);

        var queryRes = await sut.QueryAsync(new AuditQuery { TenantId = "tenant-2", ImpersonatorId = "support-op-3" });
        queryRes.Records.Should().ContainSingle().Which.Id.Should().Be(impersonatedRecord.Id);

        Func<Task> nullAppend = async () => await sut.AppendAsync(null!);
        await nullAppend.Should().ThrowAsync<ArgumentNullException>();

        Func<Task> nullBatch = async () => await sut.AppendBatchAsync(null!);
        await nullBatch.Should().ThrowAsync<ArgumentNullException>();

        Action nullTryBuild = () => _ = sut.TryBuildAlert(null!, out _);
        nullTryBuild.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task SecurityAlertAuditStoreDecorator_DisposeAndDisposeAsync_DisposesUnderlyingStores()
    {
        var asyncStore = new DisposableTrackingAuditStore();
        var sutAsync = new SecurityAlertAuditStoreDecorator(asyncStore);
        await sutAsync.DisposeAsync();
        asyncStore.AsyncDisposed.Should().BeTrue();

        var syncStoreForAsync = new SyncOnlyDisposableAuditStore();
        var sutSyncFallback = new SecurityAlertAuditStoreDecorator(syncStoreForAsync);
        await sutSyncFallback.DisposeAsync();
        syncStoreForAsync.Disposed.Should().BeTrue();

        var syncStore = new DisposableTrackingAuditStore();
        var sutSync = new SecurityAlertAuditStoreDecorator(syncStore);
        sutSync.Dispose();
        syncStore.SyncDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task ResilientAuditStoreDecorator_FailOpenMode_EnforcesFailClosedOnGenesisBreakGlassBootstrapAndImpersonation()
    {
        var failingStore = new AlwaysThrowingAuditStore();

        var config = new AuditConfiguration
        {
            DefaultFailureBehavior = AuditFailureBehavior.FailOpen,
            FailClosedOnImpersonation = true
        };
        var sut = new ResilientAuditStoreDecorator(failingStore, config);

        // Routine Read action -> swallowed under FailOpen
        var routineRead = AuditRecordBuilder.Create()
            .WithTenant("t1")
            .WithActor(AuditActorType.User, "u1")
            .WithAction(AuditAction.Read)
            .WithResource("Doc", "1")
            .Build();
        await sut.AppendAsync(routineRead);

        // Genesis record with routine Read action -> MUST still throw (FailClosed!)
        var genesisRead = AuditRecordBuilder.Create()
            .WithTenant("t1")
            .WithActor(AuditActorType.User, "genesis")
            .WithAction(AuditAction.Read)
            .WithResource("Doc", "1")
            .AsGenesisActivity()
            .Build();
        Func<Task> actGenesis = async () => await sut.AppendAsync(genesisRead);
        await actGenesis.Should().ThrowAsync<InvalidOperationException>();

        // BreakGlass record -> MUST throw
        var breakGlassRead = AuditRecordBuilder.Create()
            .WithTenant("t1")
            .WithActor(AuditActorType.User, "bg-1")
            .WithAction(AuditAction.Read)
            .WithResource("Doc", "1")
            .AsBreakGlassActivity()
            .Build();
        Func<Task> actBreakGlass = async () => await sut.AppendAsync(breakGlassRead);
        await actBreakGlass.Should().ThrowAsync<InvalidOperationException>();

        // Bootstrap plane record -> MUST throw
        var bootstrapRead = AuditRecordBuilder.Create()
            .WithTenant("bootstrap")
            .WithActor(AuditActorType.SystemProcess, "init")
            .WithAction(AuditAction.Read)
            .WithResource("Schema", "v1")
            .WithExecutionPlane(AuditExecutionPlane.Bootstrap)
            .Build();
        Func<Task> actBootstrap = async () => await sut.AppendAsync(bootstrapRead);
        await actBootstrap.Should().ThrowAsync<InvalidOperationException>();

        // Impersonated record -> MUST throw when FailClosedOnImpersonation = true
        var impersonatedRead = AuditRecordBuilder.Create()
            .WithTenant("t1")
            .WithActor(AuditActorType.User, "customer-1")
            .WithAction(AuditAction.Read)
            .WithResource("Doc", "1")
            .WithSupportImpersonation("sup-1", "SUP-10", "Inspect")
            .Build();
        Func<Task> actImpersonated = async () => await sut.AppendAsync(impersonatedRead);
        await actImpersonated.Should().ThrowAsync<InvalidOperationException>();

        // Batch containing Genesis record -> MUST throw
        Func<Task> actBatch = async () => await sut.AppendBatchAsync(new[] { routineRead, genesisRead });
        await actBatch.Should().ThrowAsync<InvalidOperationException>();

        // When FailClosedOnImpersonation = false -> non-critical impersonated read follows FailOpen
        config.FailClosedOnImpersonation = false;
        await sut.AppendAsync(impersonatedRead);
    }

    [Fact]
    public async Task AuditSensitivityPipeline_SanitizeAsync_RedactsSecretsInContextMetadataAndChanges()
    {
        var config = new AuditConfiguration();
        var pipeline = new AuditSensitivityPipeline(config);

        pipeline.IsSensitiveFieldName(null).Should().BeFalse();
        pipeline.IsSensitiveFieldName("   ").Should().BeFalse();
        pipeline.IsSensitiveFieldName("TotpSecret").Should().BeTrue();
        pipeline.IsSensitiveFieldName("UserCustomPasswordValue").Should().BeTrue();
        pipeline.IsSensitiveFieldName("CustomRefreshToken").Should().BeTrue();
        pipeline.IsSensitiveFieldName("VendorApiKeyHeader").Should().BeTrue();
        pipeline.IsSensitiveFieldName("EmergencyRecoveryCode").Should().BeTrue();
        pipeline.IsSensitiveFieldName("PrimaryBackupCode").Should().BeTrue();
        pipeline.IsSensitiveFieldName("RsaPrivateKeyPem").Should().BeTrue();
        pipeline.IsSensitiveFieldName("SupportTicketNumber").Should().BeFalse();

        var record = AuditRecordBuilder.Create()
            .WithTenant("tenant-sec")
            .WithActor(AuditActorType.User, "u-1")
            .WithAction(AuditAction.MfaEnrolled)
            .WithResource("MfaProfile", "mfa-1")
            .WithMetadata("SupportTicketNumber", "SUP-500")
            .WithMetadata("TotpSecret", "JBSWY3DPEHPK3PXP")
            .WithMetadata("OtpAuthUri", "otpauth://totp/Secret")
            .WithMetadata("BearerAccessToken", "eyJhbGciOiJSUzI1NiJ9.secret")
            .AddChange("Status", "Disabled", "Enabled")
            .AddChange("BackupCodes", null, "1111-2222")
            .Build();

        var sanitized = await pipeline.SanitizeAsync(record);

        sanitized.Changes.Should().ContainSingle().Which.Field.Should().Be("Status");
        sanitized.Context.Metadata.Should().NotBeNull();
        sanitized.Context.Metadata!["SupportTicketNumber"].Should().Be("SUP-500");
        sanitized.Context.Metadata["TotpSecret"].Should().Be(AuditSensitivityPipeline.RedactedLiteral);
        sanitized.Context.Metadata["OtpAuthUri"].Should().Be(AuditSensitivityPipeline.RedactedLiteral);
        sanitized.Context.Metadata["BearerAccessToken"].Should().Be(AuditSensitivityPipeline.RedactedLiteral);

        // Idempotent second pass when metadata is already redacted and changes are clean -> returns same instance
        var secondPass = await pipeline.SanitizeAsync(sanitized);
        ReferenceEquals(secondPass, sanitized).Should().BeTrue();

        // Metadata-only sanitization path (when Changes is null)
        var metadataOnlyRecord = sanitized with
        {
            Changes = null,
            Context = sanitized.Context with
            {
                Metadata = new Dictionary<string, string> { ["ClientSecret"] = "top-secret", ["Channel"] = "Web" }
            }
        };
        var metadataSanitized = await pipeline.SanitizeAsync(metadataOnlyRecord);
        metadataSanitized.Context.Metadata!["ClientSecret"].Should().Be(AuditSensitivityPipeline.RedactedLiteral);
        metadataSanitized.Context.Metadata["Channel"].Should().Be("Web");

        // When SanitizeContextMetadata = false -> metadata left untouched
        config.SanitizeContextMetadata = false;
        var unsanitizedMeta = await pipeline.SanitizeAsync(metadataOnlyRecord);
        ReferenceEquals(unsanitizedMeta, metadataOnlyRecord).Should().BeTrue();
    }

    [Fact]
    public async Task AuditScope_AuditRecordBuilder_AuditLogger_And_DiExtensions_IntegrateEndToEnd()
    {
        var fixedNow = new DateTimeOffset(2026, 11, 21, 21, 30, 0, TimeSpan.Zero);
        var timeProvider = new FixedAuditTimeProvider(fixedNow);

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddAuditing(cfg => cfg.DefaultFailureBehavior = AuditFailureBehavior.FailOpen)
            .UseStore<InMemoryAuditStore>()
            .AddSecurityAlertSink<InMemoryAuditSecurityAlertSink>();

        using var sp = services.BuildServiceProvider();
        var logger = sp.GetRequiredService<IAuditLogger<SecurityAlertAndCriticalityTests>>();
        var innerStore = sp.GetRequiredService<InMemoryAuditStore>();
        var alertSink = (InMemoryAuditSecurityAlertSink)sp.GetRequiredService<IAuditSecurityAlertSink>();
        var stamper = sp.GetRequiredService<IEntityAuditStamper>();
        stamper.Should().NotBeNull();

        var imp = AuditImpersonation.ForSupportSession("sup-lead-1", "SUP-888", "Investigate tenant issue", "sess-888");

        using (var outer = AuditScope.Begin()
            .WithTenant("tenant-enterprise")
            .WithExecutionPlane(AuditExecutionPlane.Control)
            .WithOrganizationId("company-hq-1")
            .WithActor(new AuditActor(AuditActorType.User, "tenant-owner-1", "Tenant Owner"))
            .WithImpersonation(imp)
            .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl))
        {
            outer.ExecutionPlane.Should().Be(AuditExecutionPlane.Control);
            outer.OrganizationId.Should().Be("company-hq-1");
            outer.Impersonation.Should().Be(imp);
            outer.SecurityClassification.Should().Be(AuditSecurityClassification.PrivilegedControl);

            // Nested conflicting impersonation must throw by default (INV-IMPERSONATION-01)
            using (var nested = AuditScope.Begin())
            {
                var conflictingImp = AuditImpersonation.ForSupportSession("sup-lead-2", "SUP-999", "Nested attempt");
                Action nestedConflict = () => nested.WithImpersonation(conflictingImp);
                nestedConflict.Should().Throw<InvalidOperationException>()
                    .WithMessage("*Nested impersonation is prohibited*");

                // Explicit override allowed when allowOverride: true
                nested.WithImpersonation(conflictingImp, allowOverride: true);
                nested.EffectiveImpersonation.Should().Be(conflictingImp);
            }

            await logger.LogAsync(AuditAction.Update, new AuditResource("TenantConfig", "cfg-1"), AuditOutcome.Success);
        }

        innerStore.Count.Should().Be(1);
        var logged = innerStore.Records[0];
        logged.OccurredAt.Should().Be(fixedNow);
        logged.Context.ExecutionPlane.Should().Be(AuditExecutionPlane.Control);
        logged.Context.OrganizationId.Should().Be("company-hq-1");
        logged.Impersonation.Should().Be(imp);
        logged.SecurityClassification.Should().Be(AuditSecurityClassification.PrivilegedControl);

        alertSink.Count.Should().Be(1);
        alertSink.Alerts[0].AlertCode.Should().Be(SecurityAlertAuditStoreDecorator.ImpersonationAlertCode);

        // Metadata fallback resolution on AuditScope for ExecutionPlane and OrganizationId
        using (var metaScope = AuditScope.Begin()
            .WithMetadata("ExecutionPlane", "M2M")
            .WithMetadata("OrganizationId", "org-from-meta"))
        {
            metaScope.EffectiveExecutionPlane.Should().Be(AuditExecutionPlane.Service);
            metaScope.EffectiveOrganizationId.Should().Be("org-from-meta");

            var built = AuditRecordBuilder.Create()
                .WithTimeProvider(timeProvider)
                .WithActor(AuditActorType.Service, "svc-sync")
                .WithAction(AuditAction.Send)
                .WithResource("Webhook", "wh-1")
                .Build();

            built.OccurredAt.Should().Be(fixedNow);
            built.Context.ExecutionPlane.Should().Be(AuditExecutionPlane.Service);
            built.Context.OrganizationId.Should().Be("org-from-meta");
        }

        Action nullTimeProvider = () => AuditRecordBuilder.Create().WithTimeProvider(null!);
        nullTimeProvider.Should().Throw<ArgumentNullException>();

        Action nullEnableAlerts = () => AuditingServiceCollectionExtensions.EnableSecurityAlerts(null!);
        nullEnableAlerts.Should().Throw<ArgumentNullException>();

        Action nullAddSink = () => AuditingServiceCollectionExtensions.AddSecurityAlertSink<InMemoryAuditSecurityAlertSink>(null!);
        nullAddSink.Should().Throw<ArgumentNullException>();
    }
}
