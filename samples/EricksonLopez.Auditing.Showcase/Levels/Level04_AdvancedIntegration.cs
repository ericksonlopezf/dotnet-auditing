// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EricksonLopez.Auditing.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace EricksonLopez.Auditing.Showcase.Levels;

public sealed class Level04_AdvancedIntegration : ILevel
{
    public int LevelNumber => 4;
    public string Title => "Advanced Integration (Ambient AuditScope, Security Planes & Analyzers)";

    Task ILevel.RunAsync() => RunAsync();

    public static async Task RunAsync()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n================================================================================");
        Console.WriteLine(" [LEVEL 4] — ADVANCED INTEGRATION: AUDITSCOPE & AMBIENT CONTEXT");
        Console.WriteLine("================================================================================\n");
        Console.ResetColor();

        var services = new ServiceCollection();
        services.AddAuditing()
                .UseStore<InMemoryAuditStore>();

        var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();

        Console.WriteLine("1. Creating Parent Scope (Main Transaction)");
        using (var parentScope = AuditScope.Begin(new Dictionary<string, string>
        {
            ["WorkflowId"] = "wf-order-fulfillment-880",
            ["TriggeredBy"] = "ScheduleWorker"
        }))
        {
            parentScope
                .WithMetadata("Environment", "Production")
                .WithTenant("tenant-enterprise")
                .WithTenant(new TenantId("tenant-enterprise"))
                .WithCorrelationId("wf-order-fulfillment-880")
                .WithCausationId("cmd-start-fulfillment-01")
                .WithActor(new AuditActor(AuditActorType.Service, "workflow-orchestrator", "Workflow Engine"))
                .WithExecutionPlane(AuditExecutionPlane.Tenant)
                .WithOrganizationId("org-latam-01")
                .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl);

            Console.WriteLine($"   • Active Parent Scope: Tenant={parentScope.EffectiveTenantId}, Plane={parentScope.EffectiveExecutionPlane}, Org={parentScope.EffectiveOrganizationId}, Class={parentScope.EffectiveSecurityClassification}");

            // Create record within parent scope
            var parentRecord = new AuditRecord
            {
                Id = AuditId.NewId(),
                OccurredAt = DateTimeOffset.UtcNow,
                Actor = AuditActor.System,
                Action = AuditAction.Create,
                Resource = new AuditResource("WorkflowInstance", "wf-order-fulfillment-880"),
                Outcome = AuditOutcome.Success,
                Context = new AuditContext(
                    TenantId: "tenant-enterprise",
                    Source: "WorkflowEngine",
                    CorrelationId: AuditScope.Current?.Metadata["WorkflowId"])
            };
            await store.AppendAsync(parentRecord);
            Console.WriteLine("   ✓ Record created under Parent Scope.");

            Console.WriteLine("\n2. Creating Nested Child Scope (Payment Sub-operation)");
            // Nested child scope with delegated support impersonation
            var supportImpersonation = AuditImpersonation.ForSupportSession(
                impersonatorId: "support-eng-42",
                ticketReference: "INC-2026-9910",
                justification: "Investigate stuck payment gateway settlement",
                sessionId: "sess-imp-77",
                impersonatorDisplayName: "Support Engineer 42");
            supportImpersonation.ValidateTarget(
                new AuditActor(AuditActorType.User, "usr-customer-11"),
                AuditSecurityClassification.Standard);

            using (var childScope = AuditScope.Begin(new Dictionary<string, string>
            {
                ["SubStep"] = "CapturePayment",
                ["PaymentProcessor"] = "Stripe"
            }))
            {
                childScope
                    .WithMetadata("Attempt", "1")
                    .WithImpersonation(supportImpersonation);
                Console.WriteLine($"   • Active Child Scope: SubStep={AuditScope.Current?.Metadata["SubStep"]}, Impersonator={AuditScope.Current?.EffectiveImpersonation?.ImpersonatorId}, EffectiveCorrelation={AuditScope.Current?.EffectiveCorrelationId}");

                var childRecord = new AuditRecord
                {
                    Id = AuditId.NewId(),
                    OccurredAt = DateTimeOffset.UtcNow,
                    Actor = AuditActor.System,
                    Action = CustomDomainActions.ProcessPayment,
                    Resource = new AuditResource("PaymentTransaction", "tx-stripe-9941"),
                    Outcome = AuditOutcome.Success,
                    Context = new AuditContext(
                        TenantId: "tenant-enterprise",
                        Source: "PaymentWorker",
                        CorrelationId: parentScope.Metadata["WorkflowId"],
                        CausationId: parentRecord.Id.ToString())
                };
                await store.AppendAsync(childRecord);
                Console.WriteLine("   ✓ Record created under Child Scope.");
            }

            Console.WriteLine("\n3. Verifying Parent Scope Restoration after Child Scope Dispose");
            Console.WriteLine($"   • Restored Scope: WorkflowId={AuditScope.Current?.Metadata["WorkflowId"]} (SubStep exists: {AuditScope.Current?.Metadata.ContainsKey("SubStep")})");
        }

        Console.WriteLine("\n4. Verification after Parent Scope Dispose:");
        Console.WriteLine($"   • AuditScope.Current is null: {AuditScope.Current is null}");
        Console.WriteLine("   • Compile-Time Roslyn Analyzers (EricksonLopez.Auditing.Analyzers):");
        Console.WriteLine("     - AUD001 (AuditScopeUsageAnalyzer): Enforces deterministic 'using' disposal on AuditScope.Begin().");
        Console.WriteLine("     - AUD004 (SyncOverAsyncAnalyzer): Prevents .Result/.Wait()/.GetAwaiter().GetResult() on async auditing APIs.\n");
    }
}
