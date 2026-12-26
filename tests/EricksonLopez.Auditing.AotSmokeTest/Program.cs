// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using EricksonLopez.Auditing;
using EricksonLopez.Auditing.OpenTelemetry;
using EricksonLopez.Auditing.Outbox;
using EricksonLopez.Auditing.Testing;

Console.WriteLine("=================================================");
Console.WriteLine(" EricksonLopez.Auditing NativeAOT Test Suite     ");
Console.WriteLine("=================================================");

int passedTests = 0;

void Assert([DoesNotReturnIf(false)] bool condition, string testName)
{
    if (!condition)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine($"[FAIL] {testName}");
        Console.ResetColor();
        Environment.Exit(1);
    }
    passedTests++;
    Console.ForegroundColor = ConsoleColor.Green;
    Console.WriteLine($"[PASS] {testName}");
    Console.ResetColor();
}

// 1. AuditRecord & Enums Invariants
Console.WriteLine("\n--- 1. AuditRecord & Actor Invariants ---");

var actor = new AuditActor(AuditActorType.User, "user-123", "Alice");
Assert(actor.Type == AuditActorType.User, "Actor type is User");
Assert(actor.Id == "user-123", "Actor Id matches");
Assert(actor.DisplayName == "Alice", "Actor DisplayName matches");

var action = AuditAction.Create;
Assert(action.Code == "Create", "AuditAction.Create has code 'Create'");

var resource = new AuditResource("Account", "acc-999");
Assert(resource.Type == "Account", "AuditResource.Type matches");
Assert(resource.Id == "acc-999", "AuditResource.Id matches");

// 2. AuditRecordBuilder & In-Memory Store
Console.WriteLine("\n--- 2. AuditStore & Record Builder ---");

var record = EricksonLopez.Auditing.Testing.AuditRecordBuilder.BuildDefault(
    tenantId: "tenant-corp",
    actorId: "user-123",
    resourceType: "Invoice",
    resourceId: "inv-001");

Assert(record.Context.TenantId == "tenant-corp", "AuditRecord tenant matches");
Assert(record.Actor.Id == "user-123", "AuditRecord actor matches");
Assert(record.Resource.Type == "Invoice", "AuditRecord resource matches");

var store = new InMemoryAuditStore();
await store.AppendAsync(record);

Assert(store.Count == 1, "InMemoryAuditStore appended 1 record");
var tenantRecords = store.ForTenant("tenant-corp");
Assert(tenantRecords.Count == 1, "store.ForTenant retrieves matching record");

// 3. Multi-Plane Security, Impersonation & Merkle Root (AOT Verification)
var supportImpersonation = AuditImpersonation.ForSupportSession("sup-aot-1", "SUP-AOT-100", "AOT support verification");
var controlRecord = EricksonLopez.Auditing.Testing.AuditRecordBuilder.Create()
    .WithTenant("tenant-corp")
    .WithActor(AuditActorType.User, "user-123")
    .WithExecutionPlane(AuditExecutionPlane.Control)
    .WithOrganizationId("company-aot-1")
    .WithImpersonation(supportImpersonation)
    .WithSecurityClassification(AuditSecurityClassification.PrivilegedControl)
    .Build();

await store.AppendAsync(controlRecord);
Assert(store.ForPlane(AuditExecutionPlane.Control).Count == 1, "store.ForPlane retrieves CONTROL plane record");
Assert(store.ForImpersonator("sup-aot-1").Count == 1, "store.ForImpersonator retrieves delegated record");

var merkleLeaves = new System.Collections.Generic.List<string> { "a1b2c3", "d4e5f6", "001122" };
var merkleRoot = AuditMerkleTree.ComputeRoot(merkleLeaves);
Assert(merkleRoot is not null && AuditMerkleTree.VerifyRoot(merkleLeaves, merkleRoot), "AuditMerkleTree root computation and verification succeeds");

// 4. Integrity, Sensitivity, Buffered, Outbox & OpenTelemetry under NativeAOT
Console.WriteLine("\n--- 4. Decorators, Encryption, Outbox & OpenTelemetry (AOT) ---");

var cryptoKeys = new InMemoryCryptoKeyProvider();
var encryptor = new AesGcmAuditFieldEncryptor(cryptoKeys);
var config = new AuditConfiguration();
config.EncryptedFields.Add("Email");
var pipeline = new AuditSensitivityPipeline(config, cryptoKeys, encryptor);

var sensitiveRecord = EricksonLopez.Auditing.Testing.AuditRecordBuilder.Create()
    .WithTenant("tenant-aot")
    .WithChanges(new[] { new AuditChange("Email", "a@b.com", "c@d.com") })
    .Build();

var sanitized = await pipeline.SanitizeAsync(sensitiveRecord);
Assert(sanitized.Changes![0].NewValue!.StartsWith(AesGcmAuditFieldEncryptor.EnvelopePrefix, StringComparison.Ordinal), "AES-GCM field encryption works under NativeAOT");
var decrypted = await encryptor.DecryptAsync(sanitized.Changes[0].NewValue!, "tenant-aot", sensitiveRecord.Actor.Id, sensitiveRecord.Id, "Email");
Assert(decrypted == "c@d.com", "AES-GCM field decryption round-trip succeeds under NativeAOT");

var integrityService = new HmacAuditIntegrityService(new TestAuditIntegrityProvider(), new HmacSha256AuditHashAlgorithm());
var otelInner = new InMemoryAuditStore();
await using var bufferedStore = new BufferedAuditStoreDecorator(otelInner, new BufferedAuditStoreOptions { BatchSize = 2, FlushInterval = TimeSpan.FromMilliseconds(50) });
using var otelDecorator = new OpenTelemetryAuditStoreDecorator(bufferedStore, new AuditingOpenTelemetryOptions { IncludeTenantIdInMetrics = false });
var integrityDecorator = new IntegrityAuditStoreDecorator(otelDecorator, integrityService);

await integrityDecorator.AppendAsync(sanitized);
await bufferedStore.DisposeAsync();
Assert(otelInner.Count == 1 && integrityService.Verify(otelInner.ForTenant("tenant-aot")[0]), "Integrity + OpenTelemetry + Buffered pipeline works under NativeAOT");

var outboxMessages = new InMemoryOutboxMessageStore();
var outboxTarget = new InMemoryAuditStore();
var outboxStore = new OutboxAuditStore(outboxMessages, outboxTarget);
await outboxStore.AppendAsync(sanitized);
await using var processor = new OutboxBackgroundProcessor(outboxMessages, outboxTarget, batchSize: 10, pollInterval: TimeSpan.FromMilliseconds(50), reader: outboxTarget);
var processed = await processor.ProcessPendingBatchAsync();
Assert(processed == 1 && outboxTarget.Count == 1, "OutboxAuditStore + OutboxBackgroundProcessor JSON source-gen works under NativeAOT");

Console.WriteLine("\n=================================================");
Console.WriteLine($" ALL {passedTests} NATIVE AOT SUITE TESTS PASSED SUCCESSFULLY! ");
Console.WriteLine("=== AOT Validator: OK ===");
Console.WriteLine("=================================================");



