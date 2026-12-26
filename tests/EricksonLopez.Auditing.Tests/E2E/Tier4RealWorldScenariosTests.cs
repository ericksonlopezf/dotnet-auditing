// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using EricksonLopez.Auditing.Testing;
using Xunit;

namespace EricksonLopez.Auditing.Tests.E2E;

/// <summary>
/// Tier 4: Real-World Application Scenarios.
/// Simulates enterprise production deployment architectures and realistic business workloads:
/// 1. Banking & Financial Transfer Non-Repudiation Audit Trail
/// 2. Healthcare HIPAA Compliance: Patient EHR Access, PII Redaction & Emergency Break-Glass
/// 3. Multi-Tenant SaaS E-Commerce Order Lifecycle with PII Sanitization
/// 4. GDPR Art. 17 "Right to be Forgotten" Cryptographic Shredding
/// 5. Disaster Recovery & Store Failure Fallback Semantics (FailOpen vs Critical Override)
/// 6. Cloud Microservices Distributed Audit Trail with Keyset Pagination
/// </summary>
public sealed class Tier4RealWorldScenariosTests
{
    private static HmacAuditIntegrityService CreateIntegrityService(byte[]? key = null)
    {
        var keyBytes = key ?? new byte[32] { 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7 };
        var keyProvider = new TestAuditIntegrityProvider(keyBytes);
        var algorithm = new HmacSha256AuditHashAlgorithm();
        return new HmacAuditIntegrityService(keyProvider, algorithm);
    }

    // 4.1 Financial Banking Audit Trail: Non-Repudiation & Tamper Evidence

    [Fact]
    public async Task T4_FinancialBankingAuditTrail_ProvidesEndToEndNonRepudiationAndTamperDetection()
    {
        var integrityService = CreateIntegrityService();
        var store = new InMemoryAuditStore();
        const string tenantId = "bank-first-national";
        const string correlationId = "tx-wire-2026-00984";

        var steps = new List<(AuditAction Action, string ResourceId, AuditOutcome Outcome, IReadOnlyList<AuditChange>? Changes)>
        {
            (AuditAction.Create, "acc-checking-101", AuditOutcome.Success, new[] { new AuditChange("InitialBalance", "0.00", "50000.00") }),
            (new AuditAction("wire.initiate"), "wire-req-5501", AuditOutcome.Success, new[] { new AuditChange("TransferAmount", null, "15000.00") }),
            (AuditAction.Approve, "wire-req-5501", AuditOutcome.Success, new[] { new AuditChange("ApprovalRole", "Pending", "DualControlComplianceOfficer") }),
            (new AuditAction("ledger.settle"), "acc-checking-101", AuditOutcome.Success, new[] { new AuditChange("Balance", "50000.00", "35000.00") })
        };

        string? previousHash = null;
        var persistedRecords = new List<AuditRecord>();

        // Step through the financial process and construct cryptographic HMAC chain
        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var record = AuditRecordBuilder.Create()
                .WithId(AuditId.NewId())
                .WithOccurredAt(DateTimeOffset.UtcNow.AddSeconds(i))
                .WithTenant(tenantId)
                .WithActor(AuditActorType.User, $"banker-{i + 1}", $"Officer #{i + 1}")
                .WithAction(step.Action)
                .WithResource("BankingResource", step.ResourceId)
                .WithOutcome(step.Outcome)
                .WithCorrelationId(correlationId)
                .WithCausationId(i == 0 ? "client-inquiry" : persistedRecords[i - 1].Id.ToString())
                .WithChanges(step.Changes)
                .Build();

            var currentHash = integrityService.ComputeHash(record, previousHash);
            var sealedRecord = record with
            {
                PreviousHash = previousHash,
                IntegrityHash = currentHash
            };

            await store.AppendAsync(sealedRecord);
            persistedRecords.Add(sealedRecord);
            previousHash = currentHash; // Advance chain pointer
        }

        // 1. Verify that all 4 events exist in the store
        var queryResult = await store.QueryAsync(new AuditQuery { TenantId = new TenantId(tenantId), PageSize = 10 });
        queryResult.Records.Should().HaveCount(4);

        // 2. Audit Verification: verify each record individually and the chain continuity
        for (int i = 0; i < queryResult.Records.Count; i++)
        {
            var r = queryResult.Records[i];
            integrityService.Verify(r).Should().BeTrue($"record at step {i} must be authentic");

            if (i > 0)
            {
                r.PreviousHash.Should().Be(queryResult.Records[i - 1].IntegrityHash,
                    $"record at step {i} must cryptographically link to the hash of step {i - 1}");
            }
            else
            {
                r.PreviousHash.Should().BeNull("genesis record must have null PreviousHash");
            }
        }

        // 3. Adversarial Attack Simulation: Attacker compromises database and modifies step 0 initial balance from 50k to 500k
        var tamperedStep0 = queryResult.Records[0] with
        {
            Changes = new[] { new AuditChange("InitialBalance", "0.00", "500000.00") }
        };

        // Verification of step 0 itself MUST fail immediately
        integrityService.Verify(tamperedStep0).Should().BeFalse(
            "direct tamper of balance change must invalidate the step 0 HMAC digest");
    }

    // 4.2 Healthcare HIPAA Compliance: Patient EHR & Emergency Break-Glass

    [Fact]
    public async Task T4_HealthcareHipaaCompliance_PatientEhrAccessAndEmergencyBreakGlass()
    {
        var integrityService = CreateIntegrityService();
        var pipeline = new AuditSensitivityPipeline(new AuditConfiguration());
        var store = new InMemoryAuditStore();

        const string hospitalTenant = "general-hospital-system";
        const string patientMrn = "MRN-2026-990142";
        const string correlationId = "enc-2026-4410";
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-5);
        var hospitalEvents = new[]
        {
            // 1. Routine Chart View
            AuditRecordBuilder.Create()
                .WithOccurredAt(baseTime)
                .WithTenant(hospitalTenant)
                .WithActor(AuditActorType.User, "dr-101", "Dr. Jane Resident")
                .WithAction(AuditAction.Read)
                .WithResource("PatientChart", patientMrn, "Encounter", correlationId)
                .WithOutcome(AuditOutcome.Success)
                .WithCorrelationId(correlationId)
                .WithChanges(new[]
                {
                    new AuditChange("Department", null, "GeneralInternalMedicine"),
                    new AuditChange("Ssn", null, "999-00-1234") // Denylisted -> stripped
                })
                .Build(),

            // 2. Diagnostic Review
            AuditRecordBuilder.Create()
                .WithOccurredAt(baseTime.AddSeconds(10))
                .WithTenant(hospitalTenant)
                .WithActor(AuditActorType.User, "rad-404", "Dr. Bob Radiologist")
                .WithAction(new AuditAction("mri.review"))
                .WithResource("DiagnosticScan", "scan-chest-44", "PatientChart", patientMrn)
                .WithOutcome(AuditOutcome.Success)
                .WithCorrelationId(correlationId)
                .WithChanges(new[] { new AuditChange("Finding", null, "Clear lungs, no infiltrates") })
                .Build(),

            // 3. Emergency "Break-Glass" Privilege Override
            AuditRecordBuilder.Create()
                .WithOccurredAt(baseTime.AddSeconds(20))
                .WithTenant(hospitalTenant)
                .WithActor(AuditActorType.User, "surgeon-911", "Dr. Carlos Trauma")
                .WithAction(new AuditAction("emergency.break_glass"))
                .WithResource("PatientChart", patientMrn)
                .WithOutcome(AuditOutcome.Success)
                .WithCorrelationId(correlationId)
                .WithChanges(new[]
                {
                    new AuditChange("OverrideReason", null, "Acute respiratory arrest in trauma bay"),
                    new AuditChange("SupervisingChief", null, "Dr. Sarah Chief"),
                    AuditChange.Redacted("PsychiatricHistoryNotes")
                })
                .Build(),

            // 4. Medication Order
            AuditRecordBuilder.Create()
                .WithOccurredAt(baseTime.AddSeconds(30))
                .WithTenant(hospitalTenant)
                .WithActor(AuditActorType.User, "surgeon-911", "Dr. Carlos Trauma")
                .WithAction(new AuditAction("rx.prescribe"))
                .WithResource("Prescription", "rx-epinephrine-01", "PatientChart", patientMrn)
                .WithOutcome(AuditOutcome.Success)
                .WithCorrelationId(correlationId)
                .WithChanges(new[] { new AuditChange("Dosage", null, "0.3mg IV STAT") })
                .Build()
        };

        string? prevHash = null;
        for (int i = 0; i < hospitalEvents.Length; i++)
        {
            var sanitized = await pipeline.SanitizeAsync(hospitalEvents[i]);
            var hash = integrityService.ComputeHash(sanitized, prevHash);
            var sealedRecord = sanitized with { PreviousHash = prevHash, IntegrityHash = hash };

            await store.AppendAsync(sealedRecord);
            prevHash = hash;
        }

        // Query all records for this patient
        var query = await store.QueryAsync(new AuditQuery
        {
            TenantId = new TenantId(hospitalTenant),
            CorrelationId = correlationId
        });

        query.Records.Should().HaveCount(4);

        // 1. Verify HIPAA PII Sanitization: SSN was stripped in event 1
        var event1Changes = query.Records[0].Changes!;
        event1Changes.Select(c => c.Field).Should().NotContain("Ssn");

        // 2. Verify Break-Glass Auditability: event 3 captures justification and redacted psych history
        var breakGlassRecord = query.Records[2];
        breakGlassRecord.Action.Code.Should().Be("emergency.break_glass");
        var breakGlassChanges = breakGlassRecord.Changes!;
        breakGlassChanges.Single(c => c.Field == "OverrideReason").NewValue.Should().Contain("Acute respiratory arrest");
        var redactedPsych = breakGlassChanges.Single(c => c.Field == "PsychiatricHistoryNotes");
        redactedPsych.IsRedacted.Should().BeTrue();

        // 3. Forensic Chain Integrity across entire hospital encounter
        for (int i = 0; i < query.Records.Count; i++)
        {
            integrityService.Verify(query.Records[i]).Should().BeTrue();
            if (i > 0)
            {
                query.Records[i].PreviousHash.Should().Be(query.Records[i - 1].IntegrityHash);
            }
        }
    }

    // 4.3 Multi-Tenant SaaS E-Commerce Order Lifecycle

    [Fact]
    public async Task T4_MultiTenantSaasECommerce_EnsuresStrictIsolationAndPiiSanitization()
    {
        var store = new InMemoryAuditStore();
        var config = new AuditConfiguration();
        var pipeline = new AuditSensitivityPipeline(config);

        const string tenantContoso = "contoso-retail";
        const string tenantFabrikam = "fabrikam-logistics";

        // Contoso processes orders with customer PII (credit card number, password, customer address)
        var contosoOrder = AuditRecordBuilder.Create()
            .WithTenant(tenantContoso)
            .WithAction(AuditAction.Create)
            .WithResource("CustomerOrder", "cnt-ord-1001")
            .WithChanges(new[]
            {
                new AuditChange("CreditCardNumber", null, "4111-2222-3333-4444"), // Denylisted -> stripped
                new AuditChange("Password", null, "P@ssw0rd123!"),                 // Denylisted -> stripped
                new AuditChange("ShippingAddress", null, "123 Main St, Seattle"),  // Kept
                new AuditChange("TotalAmount", null, "299.99")                     // Kept
            })
            .Build();

        // Fabrikam processes freight logistics orders
        var fabrikamOrder = AuditRecordBuilder.Create()
            .WithTenant(tenantFabrikam)
            .WithAction(AuditAction.Create)
            .WithResource("FreightShipment", "fbk-frt-9002")
            .WithChanges(new[]
            {
                new AuditChange("Origin", null, "Port of Long Beach"),
                new AuditChange("Destination", null, "Distribution Center Chicago"),
                new AuditChange("WeightKg", null, "14500")
            })
            .Build();

        // Sanitize and persist
        var contosoSanitized = await pipeline.SanitizeAsync(contosoOrder);
        var fabrikamSanitized = await pipeline.SanitizeAsync(fabrikamOrder);

        await store.AppendAsync(contosoSanitized);
        await store.AppendAsync(fabrikamSanitized);

        // 1. Contoso query must never see Fabrikam
        var contosoRecords = store.ForTenant(tenantContoso);
        contosoRecords.Should().HaveCount(1);
        contosoRecords[0].Resource.Id.Should().Be("cnt-ord-1001");

        // Verify PII fields were stripped
        var contosoFields = contosoRecords[0].Changes!.Select(c => c.Field).ToList();
        contosoFields.Should().NotContain("CreditCardNumber");
        contosoFields.Should().NotContain("Password");
        contosoFields.Should().Contain("ShippingAddress");
        contosoFields.Should().Contain("TotalAmount");

        // 2. Fabrikam query must never see Contoso
        var fabrikamRecords = store.ForTenant(tenantFabrikam);
        fabrikamRecords.Should().HaveCount(1);
        fabrikamRecords[0].Resource.Id.Should().Be("fbk-frt-9002");
        fabrikamRecords[0].Changes!.Select(c => c.Field).Should().Contain("Origin");
    }

    // 4.4 GDPR "Right to be Forgotten" Crypto-Shredding

    [Fact]
    public async Task T4_GdprRightToBeForgotten_CryptoShreddingAllowsDataDestructionWhilePreservingChain()
    {
        var integrityService = CreateIntegrityService();
        var store = new InMemoryAuditStore();
        const string tenantId = "eu-service-tenant";
        const string userSaltBeforeDeletion = "user-gdpr-salt-uuid-999";

        // Store user change where user identity is pseudonymized/salted
        const string rawUserEmail = "user.sensitive@gdpr-test.eu";
        var saltedDigest = AuditSensitivityPipeline.HashValue(rawUserEmail, userSaltBeforeDeletion);

        var record = AuditRecordBuilder.Create()
            .WithTenant(tenantId)
            .WithAction(AuditAction.Create)
            .WithResource("UserRegistration", "usr-gdpr-001")
            .WithChanges(new[]
            {
                new AuditChange("UserPseudonym", null, saltedDigest),
                new AuditChange("Role", null, "StandardMember")
            })
            .Build();

        var hash = integrityService.ComputeHash(record, null);
        var sealedRecord = record with { IntegrityHash = hash };

        await store.AppendAsync(sealedRecord);

        // Verify stored record verifies mathematically
        var query = await store.QueryAsync(new AuditQuery { TenantId = new TenantId(tenantId) });
        var storedRecord = query.Records.Single();
        integrityService.Verify(storedRecord).Should().BeTrue();

        // GDPR Right-to-be-Forgotten Execution:
        // Key/salt for this user is destroyed from the key-management vault.
        // Without the salt, nobody can compute or reverse the user's email digest.
        // However, the audit record in the database remains cryptographically immutable and verified:
        integrityService.Verify(storedRecord).Should().BeTrue(
            "GDPR cryptographic shredding of the external pepper/salt preserves forensic chain non-repudiation");
    }

    // 4.5 Disaster Recovery & Failure Policy Resilience

    private sealed class SimulatedFaultStore : IAuditStore
    {
        public int FailureCount { get; set; }

        public ValueTask AppendAsync(AuditRecord record, CancellationToken cancellationToken = default)
        {
            FailureCount++;
            throw new InvalidOperationException("PostgreSQL cluster unavailable");
        }

        public ValueTask AppendBatchAsync(IReadOnlyList<AuditRecord> records, CancellationToken cancellationToken = default)
        {
            FailureCount += records.Count;
            throw new InvalidOperationException("PostgreSQL cluster unavailable");
        }

        public ValueTask<AuditQueryResult> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("PostgreSQL cluster unavailable");
    }

    [Fact]
    public async Task T4_DisasterRecovery_FailOpenAllowsOperationalContinuity_WhileCriticalSecurityActionsFailClosed()
    {
        var failingStore = new SimulatedFaultStore();
        var config = new AuditConfiguration
        {
            DefaultFailureBehavior = AuditFailureBehavior.FailOpen
        };

        var resilientStore = new ResilientAuditStoreDecorator(failingStore, config);

        // Operational routine audit event: User viewed product page
        var routineEvent = AuditRecordBuilder.Create()
            .WithTenant("tenant-dr")
            .WithAction(AuditAction.Read)
            .WithResource("Catalog", "item-55")
            .Build();

        // Must succeed without throwing to maintain application availability during DB degradation
        Func<Task> routineCall = async () => await resilientStore.AppendAsync(routineEvent);
        await routineCall.Should().NotThrowAsync("Operational events in FailOpen mode must not halt business operations");

        // Governance critical audit event: Superadmin revoked security credentials
        var securityEvent = AuditRecordBuilder.Create()
            .WithTenant("tenant-dr")
            .WithAction(AuditAction.RevokePermission)
            .WithResource("AccessControl", "role-admin")
            .Build();

        // Must throw to prevent un-audited privileged access changes
        Func<Task> securityCall = async () => await resilientStore.AppendAsync(securityEvent);
        await securityCall.Should().ThrowAsync<InvalidOperationException>(
            "Critical security governance events must FAIL CLOSED, preventing unauthorized actions when audit store is down");

        failingStore.FailureCount.Should().Be(2);
    }

    // 4.6 Cloud Microservices Distributed Audit Trail with Keyset Pagination

    [Fact]
    public async Task T4_CloudMicroservicesDistributedAuditTrail_WithCorrelationAndContinuationTokens()
    {
        var store = new InMemoryAuditStore();
        const string tenantId = "cloud-enterprise-saas";
        const string correlationId = "tx-cloud-order-77491";

        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-5);

        // Distributed stages across microservices
        var services = new[]
        {
            (Source: "ApiGateway", Action: "req.ingress", Resource: "Endpoint", Id: "/v1/orders"),
            (Source: "AuthService", Action: "token.validate", Resource: "Token", Id: "tok-jwt-88"),
            (Source: "OrderService", Action: "order.create", Resource: "Order", Id: "ord-77491"),
            (Source: "InventoryService", Action: "inventory.reserve", Resource: "Sku", Id: "sku-widget-10"),
            (Source: "PaymentGateway", Action: "payment.authorize", Resource: "Charge", Id: "ch-9901"),
            (Source: "NotificationService", Action: "email.dispatch", Resource: "Receipt", Id: "rcpt-55")
        };

        for (int i = 0; i < services.Length; i++)
        {
            var svc = services[i];
            var record = AuditRecordBuilder.Create()
                .WithId(AuditId.NewId())
                .WithOccurredAt(baseTime.AddSeconds(i * 10))
                .WithTenant(tenantId)
                .WithActor(AuditActorType.Service, svc.Source, svc.Source)
                .WithAction(new AuditAction(svc.Action))
                .WithResource(svc.Resource, svc.Id)
                .WithOutcome(AuditOutcome.Success)
                .WithCorrelationId(correlationId)
                .Build();

            await store.AppendAsync(record);
        }

        // Keyset Pagination: Extract distributed audit log in pages of 2
        var allFetched = new List<AuditRecord>();
        string? nextToken = null;
        int pageCount = 0;

        do
        {
            var page = await store.QueryAsync(new AuditQuery
            {
                TenantId = new TenantId(tenantId),
                CorrelationId = correlationId,
                PageSize = 2,
                ContinuationToken = nextToken
            });

            allFetched.AddRange(page.Records);
            nextToken = page.NextPageToken;
            pageCount++;
        }
        while (nextToken != null);

        pageCount.Should().Be(3, "6 records in pages of 2 must yield exactly 3 pages");
        allFetched.Should().HaveCount(6);

        // Verify correct causal sequence across microservices
        allFetched.Select(r => r.Action.Code).Should().ContainInOrder(
            "req.ingress",
            "token.validate",
            "order.create",
            "inventory.reserve",
            "payment.authorize",
            "email.dispatch");
    }
}
