// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using EricksonLopez.Auditing.Serilog;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace EricksonLopez.Auditing.Serilog.Tests;

public sealed class SensitiveDataDestructuringPolicyTests
{
    private sealed class CapturingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = new();
        public LogEvent? LastEvent => Events.Count > 0 ? Events[^1] : null;
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed class DummyFactory : ILogEventPropertyValueFactory
    {
        public LogEventPropertyValue CreatePropertyValue(object? value, bool destructureObjects = false)
            => value is null ? new ScalarValue(null) : new ScalarValue(value);
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    private sealed class SensitiveDataAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    private sealed class NotLoggedAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    private sealed class NotAuditedAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    private sealed class PiiAttribute : Attribute { }

    private sealed class PayloadWithFieldsAndCard
    {
        public string PublicOrderId = "ORD-123";
        public string CardNumber = "4111-1111-1111-4242";
        [AuditSensitive]
        public string SecretPin = "1234";
        public (string SafeName, string ApiKey) PairWithSensitiveName { get; init; } = ("ok", "secret-api-key");
    }

    private sealed class AllAttributesAndEdgeMembers
    {
        [SensitiveData]
        public string AttrSensitiveData { get; init; } = "secret-1";

        [NotLogged]
        public string AttrNotLogged { get; init; } = "secret-2";

        [NotAudited]
        public string AttrNotAudited { get; init; } = "secret-3";

        [Pii]
        public string AttrPii { get; init; } = "secret-4";

        public string OtpAuthUri { get; init; } = "otpauth://totp/secret";
        public string ManualEntryKey { get; init; } = "JBSWY3DPEHPK3PXP";
        public string Cvv { get; init; } = "999";

        private string? _lastWrite;

        public string ThrowingProp => Cvv.Length >= 0 ? throw new InvalidOperationException("Boom") : string.Empty;
        public string WriteOnlyProp { set { _lastWrite = value; _ = _lastWrite; } }
        public string this[int index] => $"idx-{index}";

        public (string Alpha, string Password, string) PartialTuple { get; init; } = ("v-alpha", "v-pass", "v-unnamed");

        public (string Tag, string Secret) TupleField = ("tag-1", "field-secret");
    }

    private sealed class NonSensitiveCleanPoco
    {
        public string Name { get; init; } = "clean";
        public int Count { get; init; } = 3;
    }

    private sealed class EmptyPoco
    {
    }

    private sealed class PublicFieldOnlyPoco
    {
        public string DisplayLabel = "only-field";
    }

    private sealed class ReadOnlyOnlyDictionary : IReadOnlyDictionary<string, object?>
    {
        private readonly Dictionary<string, object?> _inner;
        public ReadOnlyOnlyDictionary(Dictionary<string, object?> inner) => _inner = inner;
        public object? this[string key] => _inner[key];
        public IEnumerable<string> Keys => _inner.Keys;
        public IEnumerable<object?> Values => _inner.Values;
        public int Count => _inner.Count;
        public bool ContainsKey(string key) => _inner.ContainsKey(key);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _inner.GetEnumerator();
        public bool TryGetValue(string key, out object? value) => _inner.TryGetValue(key, out value);
        IEnumerator IEnumerable.GetEnumerator() => _inner.GetEnumerator();
    }

    private sealed class NestedContainer
    {
        public Dictionary<string, object?> Tags { get; init; } = new();
        public List<KeyValuePair<string, object?>> Items { get; init; } = new();
    }

    [Fact]
    public void TryDestructure_RedactsDictionaryEntriesAndCardNumber()
    {
        var sink = new CapturingSink();
        using var logger = new LoggerConfiguration()
            .Destructure.With(new SensitiveDataDestructuringPolicy())
            .WriteTo.Sink(sink)
            .CreateLogger();

        var dict = new Dictionary<string, object?>
        {
            ["OrderId"] = "ORD-99",
            ["Password"] = "hunter2",
            ["CardNumber"] = "4532-0151-1283-0366",
            ["Nested"] = new Dictionary<string, string>
            {
                ["RefreshToken"] = "rt_secret",
                ["Region"] = "us-east-1"
            }
        };

        logger.Information("Event {@Payload}", dict);

        sink.LastEvent.Should().NotBeNull();
        var rendered = sink.LastEvent!.Properties["Payload"].ToString();
        rendered.Should().Contain("ORD-99");
        rendered.Should().Contain("us-east-1");
        rendered.Should().NotContain("hunter2");
        rendered.Should().NotContain("4532-0151-1283-0366");
        rendered.Should().NotContain("rt_secret");
    }

    [Fact]
    public void TryDestructure_RedactsPublicFieldsValueTupleElementsAndNestedEnumerables()
    {
        var sink = new CapturingSink();
        using var logger = new LoggerConfiguration()
            .Destructure.With(new SensitiveDataDestructuringPolicy())
            .WriteTo.Sink(sink)
            .CreateLogger();

        var container = new NestedContainer
        {
            Tags = new Dictionary<string, object?>
            {
                ["ClientSecret"] = "cs-12345",
                ["TraceId"] = "trace-1"
            },
            Items = new List<KeyValuePair<string, object?>>
            {
                new("Ssn", "123-45-6789"),
                new("Note", "hello")
            }
        };

        logger.Information("Tuple {@Obj} and {@Container}", new PayloadWithFieldsAndCard(), container);

        var renderedObj = sink.LastEvent!.Properties["Obj"].ToString();
        renderedObj.Should().Contain("ORD-123");
        renderedObj.Should().NotContain("4111-1111-1111-4242");
        renderedObj.Should().NotContain("1234");
        renderedObj.Should().NotContain("secret-api-key");

        var renderedContainer = sink.LastEvent.Properties["Container"].ToString();
        renderedContainer.Should().Contain("trace-1");
        renderedContainer.Should().Contain("hello");
        renderedContainer.Should().NotContain("cs-12345");
        renderedContainer.Should().NotContain("123-45-6789");
    }

    [Fact]
    public void TryDestructure_CoversAllAttributesDefaultsReadOnlyDictionariesTuplesScalarsAndEdgeMembers()
    {
        var policy = new SensitiveDataDestructuringPolicy();
        var factory = new DummyFactory();

        // Argument guards
        Action nullValue = () => policy.TryDestructure(null!, factory, out _);
        nullValue.Should().Throw<ArgumentNullException>();
        Action nullFactory = () => policy.TryDestructure(new PayloadWithFieldsAndCard(), null!, out _);
        nullFactory.Should().Throw<ArgumentNullException>();

        // Primitives, enums & scalar types return false
        object[] scalars =
        {
            42,
            AuditOutcome.Success,
            "plain",
            12.34m,
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            DateTime.UtcNow,
            TimeSpan.FromSeconds(5),
            new Uri("https://example.com"),
            new byte[] { 1, 2 },
        };
        foreach (var scalar in scalars)
        {
            policy.TryDestructure(scalar, factory, out var outScalar).Should().BeFalse();
            outScalar.Should().BeNull();
        }

        // Plain IEnumerable, EmptyPoco, and clean non-sensitive POCO return false
        policy.TryDestructure(new List<int> { 1, 2 }, factory, out _).Should().BeFalse();
        policy.TryDestructure(new EmptyPoco(), factory, out _).Should().BeFalse();
        policy.TryDestructure(new NonSensitiveCleanPoco(), factory, out _).Should().BeFalse();

        // Public-field-only POCO returns true
        policy.TryDestructure(new PublicFieldOnlyPoco(), factory, out var fieldResult).Should().BeTrue();
        fieldResult!.ToString().Should().Contain("only-field");

        // Direct ValueTuple returns SequenceValue
        policy.TryDestructure(("first", "second"), factory, out var seqVal).Should().BeTrue();
        seqVal.Should().BeOfType<SequenceValue>();

        // Direct KeyValuePair redacts sensitive keys and preserves safe keys
        policy.TryDestructure(new KeyValuePair<string, object?>("Password", "raw-pw"), factory, out var kvpSecret).Should().BeTrue();
        kvpSecret!.ToString().Should().Contain("[REDACTED]").And.NotContain("raw-pw");
        policy.TryDestructure(new KeyValuePair<string, object?>("Region", "eu-west"), factory, out var kvpSafe).Should().BeTrue();
        kvpSafe!.ToString().Should().Contain("eu-west");

        // Non-IDictionary IReadOnlyDictionary<,>
        var roDict = new ReadOnlyOnlyDictionary(new Dictionary<string, object?>
        {
            ["ApiKey"] = "ak-secret",
            ["Tenant"] = "t-ro",
        });
        policy.TryDestructure(roDict, factory, out var roResult).Should().BeTrue();
        roResult.Should().BeOfType<DictionaryValue>();
        roResult!.ToString().Should().Contain("[REDACTED]").And.Contain("t-ro").And.NotContain("ak-secret");

        // All attributes + default denylist + ThrowingProp + WriteOnlyProp + Indexer + PartialTuple + TupleField + Cache hit
        var sink = new CapturingSink();
        using var logger = new LoggerConfiguration()
            .Destructure.With(policy)
            .WriteTo.Sink(sink)
            .CreateLogger();

        logger.Information("First {@Edge}", new AllAttributesAndEdgeMembers());
        logger.Information("Cached {@Edge}", new AllAttributesAndEdgeMembers());

        var rendered = sink.LastEvent!.Properties["Edge"].ToString();
        rendered.Should().NotContain("secret-1");
        rendered.Should().NotContain("secret-2");
        rendered.Should().NotContain("secret-3");
        rendered.Should().NotContain("secret-4");
        rendered.Should().NotContain("otpauth://");
        rendered.Should().NotContain("JBSWY3DPEHPK3PXP");
        rendered.Should().NotContain("999");
        rendered.Should().Contain("[UNREADABLE]");
        rendered.Should().Contain("v-alpha");
        rendered.Should().NotContain("v-pass");
        rendered.Should().Contain("Item3");
        rendered.Should().Contain("v-unnamed");
        rendered.Should().Contain("tag-1");
        rendered.Should().NotContain("field-secret");

        // Custom configuration ctor also works
        var customConfig = new AuditConfiguration();
        customConfig.GlobalFieldDenylist.Add("CustomSecretProp");
        var customPolicy = new SensitiveDataDestructuringPolicy(customConfig);
        customPolicy.TryDestructure(new KeyValuePair<string, object?>("CustomSecretProp", "hidden"), factory, out var customVal).Should().BeTrue();
        customVal!.ToString().Should().Contain("[REDACTED]").And.NotContain("hidden");
    }
}
