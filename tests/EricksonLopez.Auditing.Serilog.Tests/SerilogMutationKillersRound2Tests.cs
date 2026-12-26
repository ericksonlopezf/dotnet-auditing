// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace EricksonLopez.Auditing.Serilog.Tests;

public sealed class SerilogMutationKillersRound2Tests
{
    private static readonly string[] _shortTupleNames = { "OnlyFirst" };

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

    [AttributeUsage(AttributeTargets.Property)]
    private sealed class AuditSensitive : Attribute { }

    [AttributeUsage(AttributeTargets.Property)]
    private sealed class SensitiveData : Attribute { }

    [AttributeUsage(AttributeTargets.Property)]
    private sealed class NotLogged : Attribute { }

    [AttributeUsage(AttributeTargets.Property)]
    private sealed class NotAudited : Attribute { }

    [AttributeUsage(AttributeTargets.Property, Inherited = true)]
    private sealed class Pii : Attribute { }

    private sealed class ShortNameAttributesPoco
    {
        [@AuditSensitive]
        public string A1 { get; init; } = "s1";

        [SensitiveData]
        public string A2 { get; init; } = "s2";

        [NotLogged]
        public string A3 { get; init; } = "s3";

        [NotAudited]
        public string A4 { get; init; } = "s4";

        [Pii]
        public string A5 { get; init; } = "s5";
    }

    private sealed class PropertiesOnlySensitivePoco
    {
        [AuditSensitiveAttribute]
        public string PinCode { get; init; } = "1234";

        public string PublicName { get; init; } = "visible";
    }

    private sealed class WriteOnlyAndIndexerPoco
    {
        private string? _lastWrite;

        [AuditSensitiveAttribute]
        public string Pin { get; init; } = "1234";

        public string WriteOnlyProp { set { _lastWrite = value; _ = _lastWrite; } }

        public string this[int index] => $"idx-{index}";
    }

    private sealed class ChildSecretPoco
    {
        [AuditSensitiveAttribute]
        public string SecretCode { get; init; } = "child-secret-99";

        public override string ToString() => "LEAKED:" + SecretCode;
    }

    private sealed class ChildKeyPoco
    {
        public string Label { get; init; } = "key-label";

        [AuditSensitiveAttribute]
        public string KeySecret { get; init; } = "key-secret";

        public override string ToString() => "KEY_TO_STRING";
    }

    private sealed class ParentWithNestedPocoAndTuple
    {
        [AuditSensitiveAttribute]
        public string TopPin { get; init; } = "9999";

        public ChildSecretPoco Child { get; init; } = new();

        public (string SafeName, ChildSecretPoco NestedChild) NamedChild { get; init; } = ("ok", new ChildSecretPoco());
    }

    private sealed class CustomDenylistPoco
    {
        public string XyzCustomField { get; init; } = "hidden-xyz";
    }

    private sealed class SecretEnumerable : IEnumerable<int>
    {
        private static readonly int[] _items = { 1, 2 };

        public string Password { get; init; } = "enum-secret";
        public IEnumerator<int> GetEnumerator() => ((IEnumerable<int>)_items).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class NullYieldingReadOnlyDictionary : IReadOnlyDictionary<string, object?>
    {
        private readonly Dictionary<string, object?> _inner = new()
        {
            ["Safe"] = "ok",
            ["Password"] = "ro-secret"
        };

        public object? this[string key] => _inner[key];
        public IEnumerable<string> Keys => _inner.Keys;
        public IEnumerable<object?> Values => _inner.Values;
        public int Count => _inner.Count;
        public bool ContainsKey(string key) => _inner.ContainsKey(key);
        public bool TryGetValue(string key, out object? value) => _inner.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _inner.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator()
        {
            yield return null;
            foreach (var kvp in _inner)
            {
                yield return kvp;
            }
        }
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
        public bool TryGetValue(string key, out object? value) => _inner.TryGetValue(key, out value);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _inner.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => _inner.GetEnumerator();
    }

    private class BaseTupleClass
    {
        public virtual (string Safe, string Password) Pair => ("ok", "inherited-secret");
    }

    private sealed class DerivedRawTupleClass : BaseTupleClass
    {
        public override ValueTuple<string, string> Pair => ("ok", "inherited-secret");
    }

    private class BaseInheritedAttrClass
    {
        [Pii]
        public virtual string TaxId { get; set; } = "999-99-9999";
    }

    private sealed class DerivedInheritedAttrClass : BaseInheritedAttrClass
    {
        public override string TaxId { get; set; } = "999-99-9999";
    }

    private static object CreateDynamicTuplePropertyInstance(string typeName, string[] tupleNames, bool includePasswordProp)
    {
        var asmName = new AssemblyName("DynamicSerilogRound2_" + typeName);
        var asmBuilder = AssemblyBuilder.DefineDynamicAssembly(asmName, AssemblyBuilderAccess.Run);
        var modBuilder = asmBuilder.DefineDynamicModule("Main");
        var typeBuilder = modBuilder.DefineType(typeName, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);

        var tupleType = typeof(ValueTuple<string, string>);
        var propBuilder = typeBuilder.DefineProperty("Pair", PropertyAttributes.None, tupleType, null);
        var getMethod = typeBuilder.DefineMethod(
            "get_Pair",
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            tupleType,
            Type.EmptyTypes);

        var il = getMethod.GetILGenerator();
        il.Emit(OpCodes.Ldstr, "v1");
        il.Emit(OpCodes.Ldstr, "v2");
        il.Emit(OpCodes.Newobj, tupleType.GetConstructor(new[] { typeof(string), typeof(string) })!);
        il.Emit(OpCodes.Ret);
        propBuilder.SetGetMethod(getMethod);

        var attrCtor = typeof(TupleElementNamesAttribute).GetConstructor(new[] { typeof(string[]) })!;
        propBuilder.SetCustomAttribute(new CustomAttributeBuilder(attrCtor, new object[] { tupleNames }));

        if (includePasswordProp)
        {
            var pwProp = typeBuilder.DefineProperty("Password", PropertyAttributes.None, typeof(string), null);
            var pwGet = typeBuilder.DefineMethod(
                "get_Password",
                MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
                typeof(string),
                Type.EmptyTypes);
            var pwIl = pwGet.GetILGenerator();
            pwIl.Emit(OpCodes.Ldstr, "pw-secret");
            pwIl.Emit(OpCodes.Ret);
            pwProp.SetGetMethod(pwGet);
        }

        var createdType = typeBuilder.CreateType()!;
        return Activator.CreateInstance(createdType)!;
    }

    /// <summary>
    /// Verifies short-form sensitivity attribute names, custom denylist configuration, empty-key safety, and scalar exclusions.
    /// </summary>
    [Fact]
    public void TryDestructure_ShortAttributeNamesCustomConfigEmptyKeyAndScalars_AreHandledCorrectly()
    {
        var policy = new SensitiveDataDestructuringPolicy();
        var factory = new DummyFactory();

        // Short attribute names without "Attribute" suffix + exact redacted property preservation
        policy.TryDestructure(new ShortNameAttributesPoco(), factory, out var attrResult).Should().BeTrue();
        var attrStruct = attrResult.Should().BeOfType<StructureValue>().Subject;
        attrStruct.Properties.Should().HaveCount(5);
        foreach (var prop in attrStruct.Properties)
        {
            prop.Value.Should().BeOfType<ScalarValue>().Which.Value.Should().Be(AuditSensitivityPipeline.RedactedLiteral);
        }

        // Empty key in KeyValuePair must NOT be treated as sensitive
        policy.TryDestructure(new KeyValuePair<string, object?>("", "non-sensitive-empty-key"), factory, out var emptyKeyKvp).Should().BeTrue();
        var emptyStruct = emptyKeyKvp.Should().BeOfType<StructureValue>().Subject;
        emptyStruct.TypeTag.Should().Be("KeyValuePair");
        emptyStruct.Properties.Single(p => p.Name == "Value").Value.Should().BeOfType<ScalarValue>()
            .Which.Value.Should().Be("non-sensitive-empty-key");

        // Custom configuration with a non-default denylist field name (no "Secret" substring) + scalar exclusion
        var customConfig = new AuditConfiguration();
        customConfig.GlobalFieldDenylist.Add("XyzCustomField");
        customConfig.GlobalFieldDenylist.Add("Ticks");
        customConfig.GlobalFieldDenylist.Add("Host");
        var customPolicy = new SensitiveDataDestructuringPolicy(customConfig);

        customPolicy.TryDestructure(new CustomDenylistPoco(), factory, out var customObjResult).Should().BeTrue();
        customObjResult.Should().BeOfType<StructureValue>().Subject.Properties
            .Single(p => p.Name == "XyzCustomField").Value
            .Should().BeOfType<ScalarValue>().Which.Value.Should().Be(AuditSensitivityPipeline.RedactedLiteral);

        customPolicy.TryDestructure(new KeyValuePair<string, object?>("XyzCustomField", "hidden-xyz"), factory, out var customKvpResult).Should().BeTrue();
        customKvpResult!.ToString().Should().Contain("[REDACTED]").And.NotContain("hidden-xyz");

        // Scalars remain excluded even when their property names (Ticks, Host) are in GlobalFieldDenylist
        object[] scalars =
        {
            TimeSpan.FromSeconds(5),
            DateTime.UtcNow,
            DateTimeOffset.UtcNow,
            new Uri("https://example.com")
        };
        foreach (var scalar in scalars)
        {
            customPolicy.TryDestructure(scalar, factory, out var scalarOut).Should().BeFalse();
            scalarOut.Should().BeNull();
        }
    }

    /// <summary>
    /// Verifies recursive destructuring across nested POCOs, KeyValuePair, IReadOnlyDictionary, and named/unnamed tuples.
    /// </summary>
    [Fact]
    public void TryDestructure_NestedDestructureObjectsTrueAndReadOnlyNullItem_PreserveRecursiveRedaction()
    {
        var sink = new CapturingSink();
        using var logger = new LoggerConfiguration()
            .Destructure.With(new SensitiveDataDestructuringPolicy())
            .WriteTo.Sink(sink)
            .CreateLogger();

        // 1. Nested POCO and named tuple property destructuring
        logger.Information("Parent {@Parent}", new ParentWithNestedPocoAndTuple());
        var parentStruct = sink.LastEvent!.Properties["Parent"].Should().BeOfType<StructureValue>().Subject;
        parentStruct.Properties.Single(p => p.Name == "TopPin").Value
            .Should().BeOfType<ScalarValue>().Which.Value.Should().Be(AuditSensitivityPipeline.RedactedLiteral);

        var renderedParent = parentStruct.ToString();
        renderedParent.Should().Contain("[REDACTED]");
        renderedParent.Should().NotContain("LEAKED:");
        renderedParent.Should().NotContain("child-secret-99");

        // 2. KeyValuePair with POCO Key and POCO Value
        var kvp = new KeyValuePair<ChildKeyPoco, ChildSecretPoco>(new ChildKeyPoco(), new ChildSecretPoco());
        logger.Information("Kvp {@Kvp}", kvp);
        var kvpStruct = sink.LastEvent!.Properties["Kvp"].Should().BeOfType<StructureValue>().Subject;
        kvpStruct.TypeTag.Should().Be("KeyValuePair");
        kvpStruct.Properties.Single(p => p.Name == "Key").Value.Should().BeOfType<StructureValue>();
        kvpStruct.Properties.Single(p => p.Name == "Value").Value.Should().BeOfType<StructureValue>();
        var renderedKvp = kvpStruct.ToString();
        renderedKvp.Should().NotContain("KEY_TO_STRING");
        renderedKvp.Should().NotContain("LEAKED:");
        renderedKvp.Should().Contain("key-label");
        renderedKvp.Should().Contain("[REDACTED]");

        // 3. IReadOnlyDictionary with POCO value
        var roDict = new ReadOnlyOnlyDictionary(new Dictionary<string, object?>
        {
            ["Profile"] = new ChildSecretPoco()
        });
        logger.Information("Ro {@Ro}", roDict);
        var renderedRo = sink.LastEvent!.Properties["Ro"].ToString();
        renderedRo.Should().NotContain("LEAKED:");
        renderedRo.Should().Contain("[REDACTED]");

        // 4. Unnamed tuple with POCO element
        logger.Information("Seq {@Seq}", (new ChildSecretPoco(), "safe-elem"));
        var seqProp = sink.LastEvent!.Properties["Seq"].Should().BeOfType<SequenceValue>().Subject;
        seqProp.Elements.Should().HaveCount(2);
        var renderedSeq = seqProp.ToString();
        renderedSeq.Should().NotContain("LEAKED:");
        renderedSeq.Should().Contain("[REDACTED]");
        renderedSeq.Should().Contain("safe-elem");

        // Direct SequenceValue element count check
        var policy = new SensitiveDataDestructuringPolicy();
        var factory = new DummyFactory();
        policy.TryDestructure(("first", "second"), factory, out var directSeq).Should().BeTrue();
        var seqVal = directSeq.Should().BeOfType<SequenceValue>().Subject;
        seqVal.Elements.Should().HaveCount(2);
        seqVal.Elements[0].Should().BeOfType<ScalarValue>().Which.Value.Should().Be("first");
        seqVal.Elements[1].Should().BeOfType<ScalarValue>().Which.Value.Should().Be("second");

        // IReadOnlyDictionary yielding null item via non-generic IEnumerable
        policy.TryDestructure(new NullYieldingReadOnlyDictionary(), factory, out var nullYieldResult).Should().BeTrue();
        var dictVal = nullYieldResult.Should().BeOfType<DictionaryValue>().Subject;
        dictVal.Elements.Should().ContainKey(new ScalarValue("Safe"));
        dictVal.Elements[new ScalarValue("Password")].Should().BeOfType<ScalarValue>()
            .Which.Value.Should().Be(AuditSensitivityPipeline.RedactedLiteral);
    }

    /// <summary>
    /// Verifies Plan building rules: IEnumerable exclusion, properties-only sensitive POCOs, write-only/indexer skipping, inheritance, and tuple metadata edge cases.
    /// </summary>
    [Fact]
    public void TryDestructure_BuildPlanEdgeCasesAndInheritance_BehaveCorrectly()
    {
        var policy = new SensitiveDataDestructuringPolicy();
        var factory = new DummyFactory();

        // IEnumerable with a sensitive property must still be skipped by BuildPlan
        policy.TryDestructure(new SecretEnumerable(), factory, out _).Should().BeFalse();

        // Properties-only sensitive POCO (no public fields) must be intercepted and redacted
        policy.TryDestructure(new PropertiesOnlySensitivePoco(), factory, out var propsOnly).Should().BeTrue();
        var propsStruct = propsOnly.Should().BeOfType<StructureValue>().Subject;
        propsStruct.Properties.Single(p => p.Name == "PinCode").Value
            .Should().BeOfType<ScalarValue>().Which.Value.Should().Be(AuditSensitivityPipeline.RedactedLiteral);

        // Write-only properties and indexers are skipped without producing [UNREADABLE] entries
        policy.TryDestructure(new WriteOnlyAndIndexerPoco(), factory, out var skippedResult).Should().BeTrue();
        var skippedStruct = skippedResult.Should().BeOfType<StructureValue>().Subject;
        skippedStruct.Properties.Select(p => p.Name).Should().Equal("Pin");

        // Inherited TupleElementNamesAttribute on overridden ValueTuple property
        policy.TryDestructure(new DerivedRawTupleClass(), factory, out var derivedTupleResult).Should().BeTrue();
        var derivedTupleStruct = derivedTupleResult.Should().BeOfType<StructureValue>().Subject;
        var pairStruct = derivedTupleStruct.Properties.Single(p => p.Name == "Pair").Value.Should().BeOfType<StructureValue>().Subject;
        pairStruct.Properties.Single(p => p.Name == "Safe").Value.Should().BeOfType<ScalarValue>().Which.Value.Should().Be("ok");
        pairStruct.Properties.Single(p => p.Name == "Password").Value.Should().BeOfType<ScalarValue>()
            .Which.Value.Should().Be(AuditSensitivityPipeline.RedactedLiteral);

        // Inherited sensitivity attribute via MemberInfo.GetCustomAttributes(inherit: true)
        policy.TryDestructure(new DerivedInheritedAttrClass(), factory, out var inheritedAttrResult).Should().BeTrue();
        inheritedAttrResult.Should().BeOfType<StructureValue>().Subject.Properties
            .Single(p => p.Name == "TaxId").Value
            .Should().BeOfType<ScalarValue>().Which.Value.Should().Be(AuditSensitivityPipeline.RedactedLiteral);

        // Dynamic types testing empty and partial TupleElementNamesAttribute metadata
        var emptyTupleAttrOnly = CreateDynamicTuplePropertyInstance("EmptyTupleOnly", Array.Empty<string>(), includePasswordProp: false);
        policy.TryDestructure(emptyTupleAttrOnly, factory, out _).Should().BeFalse();

        var emptyTupleAttrWithSecret = CreateDynamicTuplePropertyInstance("EmptyTupleWithSecret", Array.Empty<string>(), includePasswordProp: true);
        policy.TryDestructure(emptyTupleAttrWithSecret, factory, out var emptyTupleWithSecretRes).Should().BeTrue();
        emptyTupleWithSecretRes.Should().BeOfType<StructureValue>().Subject.Properties
            .Single(p => p.Name == "Pair").Value.Should().BeOfType<SequenceValue>();

        var shortTupleAttr = CreateDynamicTuplePropertyInstance("ShortTupleAttr", _shortTupleNames, includePasswordProp: false);
        policy.TryDestructure(shortTupleAttr, factory, out var shortTupleRes).Should().BeTrue();
        var shortPair = shortTupleRes.Should().BeOfType<StructureValue>().Subject.Properties
            .Single(p => p.Name == "Pair").Value.Should().BeOfType<StructureValue>().Subject;
        shortPair.Properties.Select(p => p.Name).Should().Equal("OnlyFirst", "Item2");
    }
}
