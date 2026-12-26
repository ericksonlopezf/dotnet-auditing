// Copyright © Erickson Lopez. MIT License.
using AwesomeAssertions;
using EricksonLopez.Auditing.Serilog;
using Serilog;
using Serilog.Events;
using Xunit;

namespace EricksonLopez.Auditing.Tests;

public sealed class SensitiveDataDestructuringPolicyTests
{
    [Fact]
    public void TryDestructure_RedactsSensitiveAttributesAndCredentialFieldsWhilePreservingSafeFields()
    {
        LogEvent? captured = null;
        using var logger = new LoggerConfiguration()
            .Destructure.With(new SensitiveDataDestructuringPolicy())
            .WriteTo.Sink(new DelegatingTestSink(e => captured = e))
            .CreateLogger();

        var record = new SampleSensitiveLogRecord("ORD-0001", "9988", "RCV-SECRET", "$argon2id$secret");
        logger.Information("Processing {@Record}", record);

        captured.Should().NotBeNull();
        var structure = (StructureValue)captured!.Properties["Record"];
        structure.Properties.Should().Contain(p => p.Name == "OrderNumber" && p.Value.ToString() == "\"ORD-0001\"");
        structure.Properties.Should().Contain(p => p.Name == "ApprovalSecretPin" && p.Value.ToString() == "\"[REDACTED]\"");
        structure.Properties.Should().Contain(p => p.Name == "RecoveryCode" && p.Value.ToString() == "\"[REDACTED]\"");
        structure.Properties.Should().Contain(p => p.Name == "PasswordHash" && p.Value.ToString() == "\"[REDACTED]\"");
    }
}
