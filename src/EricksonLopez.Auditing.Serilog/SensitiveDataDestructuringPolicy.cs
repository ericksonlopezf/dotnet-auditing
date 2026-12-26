// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using Serilog.Core;
using Serilog.Events;

namespace EricksonLopez.Auditing.Serilog;

/// <summary>
/// Provides a Serilog <see cref="IDestructuringPolicy"/> that automatically redacts properties, public fields, dictionaries,
/// key-value pairs, and named <see cref="ValueTuple"/> elements marked with <see cref="AuditSensitiveAttribute"/>,
/// <c>[SensitiveData]</c>, <c>[NotLogged]</c>, <c>[NotAudited]</c>, or <c>[Pii]</c>, as well as canonical credential field names.
/// </summary>
public sealed class SensitiveDataDestructuringPolicy : IDestructuringPolicy
{
    private static readonly HashSet<string> _recognizedSensitivityAttributeNames = new(StringComparer.Ordinal)
    {
        nameof(AuditSensitiveAttribute),
        "AuditSensitive",
        "SensitiveDataAttribute",
        "SensitiveData",
        "NotLoggedAttribute",
        "NotLogged",
        "NotAuditedAttribute",
        "NotAudited",
        "PiiAttribute",
        "Pii"
    };

    private sealed class MemberPlan
    {
        public required string Name { get; init; }
        public required bool IsRedacted { get; init; }
        public required Func<object, object?> Getter { get; init; }
        public IList<string?>? TupleElementNames { get; init; }
    }

    private readonly AuditSensitivityPipeline _sensitivityPipeline;
    private readonly ConcurrentDictionary<Type, MemberPlan[]?> _planCache = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="SensitiveDataDestructuringPolicy"/> class.
    /// </summary>
    /// <param name="configuration">Optional audit sensitivity configuration.</param>
    public SensitiveDataDestructuringPolicy(AuditConfiguration? configuration = null)
    {
        var effectiveConfig = configuration ?? new AuditConfiguration();
        _sensitivityPipeline = new AuditSensitivityPipeline(effectiveConfig);
    }

    /// <summary>
    /// Attempts to destructure an object into a Serilog <see cref="LogEventPropertyValue"/> while redacting sensitive properties, fields, dictionary entries, and named tuple elements.
    /// </summary>
    /// <param name="value">The object instance to destructure.</param>
    /// <param name="propertyValueFactory">The factory used to construct Serilog property values for nested non-sensitive members.</param>
    /// <param name="result">When this method returns <see langword="true"/>, contains the redacted <see cref="LogEventPropertyValue"/>; otherwise, <see langword="null"/>.</param>
    /// <returns>
    /// <see langword="true"/> if <paramref name="value"/> was intercepted and destructured with sensitivity redaction;
    /// otherwise, <see langword="false"/> to defer to Serilog's default destructuring.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> or <paramref name="propertyValueFactory"/> is <see langword="null"/>.</exception>
    public bool TryDestructure(
        object value,
        ILogEventPropertyValueFactory propertyValueFactory,
        [NotNullWhen(true)] out LogEventPropertyValue? result)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(propertyValueFactory);

        var type = value.GetType();
        if (type.IsPrimitive || type.IsEnum || value is string or DateTimeOffset or DateTime or TimeSpan or Uri or byte[])
        {
            result = null;
            return false;
        }

        if (value is IDictionary dictionary)
        {
            result = DestructureDictionary(dictionary, propertyValueFactory);
            return true;
        }

        if (TryDestructureKeyValuePair(value, type, propertyValueFactory, out result))
        {
            return true;
        }

        if (value is ITuple tuple)
        {
            result = DestructureTuple(tuple, tupleElementNames: null, propertyValueFactory);
            return true;
        }

        if (TryDestructureGenericReadOnlyDictionary(value, type, propertyValueFactory, out result))
        {
            return true;
        }

        var plans = _planCache.GetOrAdd(type, BuildPlan);
        if (plans is null)
        {
            result = null;
            return false;
        }

        var logProperties = new List<LogEventProperty>(plans.Length);
        for (var i = 0; i < plans.Length; i++)
        {
            var plan = plans[i];
            if (plan.IsRedacted)
            {
                logProperties.Add(new LogEventProperty(plan.Name, new ScalarValue(AuditSensitivityPipeline.RedactedLiteral)));
                continue;
            }

            object? memberVal;
            try
            {
                memberVal = plan.Getter(value);
            }
            catch
            {
                memberVal = "[UNREADABLE]";
            }

            LogEventPropertyValue propValue;
            if (memberVal is ITuple memberTuple)
            {
                propValue = DestructureTuple(memberTuple, plan.TupleElementNames, propertyValueFactory);
            }
            else
            {
                propValue = propertyValueFactory.CreatePropertyValue(memberVal, destructureObjects: true);
            }

            logProperties.Add(new LogEventProperty(plan.Name, propValue));
        }

        result = new StructureValue(logProperties, type.Name);
        return true;
    }

    private DictionaryValue DestructureDictionary(IDictionary dictionary, ILogEventPropertyValueFactory propertyValueFactory)
    {
        var entries = new List<KeyValuePair<ScalarValue, LogEventPropertyValue>>(dictionary.Count);
        var enumerator = dictionary.GetEnumerator();
        while (enumerator.MoveNext())
        {
            var keyObj = enumerator.Key;
            var keyStr = keyObj?.ToString();
            var scalarKey = new ScalarValue(keyObj);

            LogEventPropertyValue valProp = _sensitivityPipeline.IsSensitiveFieldName(keyStr)
                ? new ScalarValue(AuditSensitivityPipeline.RedactedLiteral)
                : propertyValueFactory.CreatePropertyValue(enumerator.Value, destructureObjects: true);

            entries.Add(new KeyValuePair<ScalarValue, LogEventPropertyValue>(scalarKey, valProp));
        }

        return new DictionaryValue(entries);
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:this argument does not satisfy 'DynamicallyAccessedMembersAttribute'",
        Justification = "Serilog IDestructuringPolicy inspects runtime KeyValuePair<,> properties dynamically.")]
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075:this argument does not satisfy 'DynamicallyAccessedMembersAttribute'",
        Justification = "Serilog IDestructuringPolicy inspects runtime KeyValuePair<,> properties dynamically.")]
    private bool TryDestructureKeyValuePair(
        object value,
        Type type,
        ILogEventPropertyValueFactory propertyValueFactory,
        [NotNullWhen(true)] out LogEventPropertyValue? result)
    {
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
        {
            var keyProp = type.GetProperty("Key");
            var valProp = type.GetProperty("Value");
            var k = keyProp?.GetValue(value);
            var v = valProp?.GetValue(value);

            var keyStr = k?.ToString();
            var renderedValue = _sensitivityPipeline.IsSensitiveFieldName(keyStr)
                ? new ScalarValue(AuditSensitivityPipeline.RedactedLiteral)
                : propertyValueFactory.CreatePropertyValue(v, destructureObjects: true);

            result = new StructureValue(new[]
            {
                new LogEventProperty("Key", propertyValueFactory.CreatePropertyValue(k, destructureObjects: true)),
                new LogEventProperty("Value", renderedValue)
            }, "KeyValuePair");
            return true;
        }

        result = null;
        return false;
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:this argument does not satisfy 'DynamicallyAccessedMembersAttribute'",
        Justification = "Serilog IDestructuringPolicy inspects runtime IReadOnlyDictionary<,> enumerators dynamically.")]
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075:this argument does not satisfy 'DynamicallyAccessedMembersAttribute'",
        Justification = "Serilog IDestructuringPolicy inspects runtime KeyValuePair<,> properties dynamically.")]
    private bool TryDestructureGenericReadOnlyDictionary(
        object value,
        Type type,
        ILogEventPropertyValueFactory propertyValueFactory,
        [NotNullWhen(true)] out LogEventPropertyValue? result)
    {
        if (value is not IEnumerable enumerable)
        {
            result = null;
            return false;
        }

        bool isReadOnlyDict = Array.Exists(
            type.GetInterfaces(),
            static iface => iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));

        if (!isReadOnlyDict)
        {
            result = null;
            return false;
        }

        var entries = new List<KeyValuePair<ScalarValue, LogEventPropertyValue>>();
        foreach (var item in enumerable)
        {
            if (item is null) continue;
            var itemType = item.GetType();
            var keyProp = itemType.GetProperty("Key");
            var valProp = itemType.GetProperty("Value");
            var k = keyProp?.GetValue(item);
            var v = valProp?.GetValue(item);

            var keyStr = k?.ToString();
            var renderedValue = _sensitivityPipeline.IsSensitiveFieldName(keyStr)
                ? new ScalarValue(AuditSensitivityPipeline.RedactedLiteral)
                : propertyValueFactory.CreatePropertyValue(v, destructureObjects: true);

            entries.Add(new KeyValuePair<ScalarValue, LogEventPropertyValue>(new ScalarValue(k), renderedValue));
        }

        result = new DictionaryValue(entries);
        return true;
    }

    private LogEventPropertyValue DestructureTuple(
        ITuple tuple,
        IList<string?>? tupleElementNames,
        ILogEventPropertyValueFactory propertyValueFactory)
    {
        if (tupleElementNames is { Count: > 0 })
        {
            var props = new List<LogEventProperty>(tuple.Length);
            for (int i = 0; i < tuple.Length; i++)
            {
                var name = i < tupleElementNames.Count && !string.IsNullOrWhiteSpace(tupleElementNames[i])
                    ? tupleElementNames[i]!
                    : $"Item{i + 1}";

                LogEventPropertyValue elementValue;
                if (_sensitivityPipeline.IsSensitiveFieldName(name))
                {
                    elementValue = new ScalarValue(AuditSensitivityPipeline.RedactedLiteral);
                }
                else
                {
                    elementValue = propertyValueFactory.CreatePropertyValue(tuple[i], destructureObjects: true);
                }

                props.Add(new LogEventProperty(name, elementValue));
            }

            return new StructureValue(props);
        }

        var elements = new List<LogEventPropertyValue>(tuple.Length);
        for (int i = 0; i < tuple.Length; i++)
        {
            elements.Add(propertyValueFactory.CreatePropertyValue(tuple[i], destructureObjects: true));
        }

        return new SequenceValue(elements);
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:this argument does not satisfy 'DynamicallyAccessedMembersAttribute'",
        Justification = "Serilog IDestructuringPolicy inspects runtime log event objects; unreferenced properties/fields trimmed under AOT cannot be logged.")]
    private MemberPlan[]? BuildPlan(Type type)
    {
        if (typeof(IEnumerable).IsAssignableFrom(type))
        {
            return null;
        }

        var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance);

        var shouldIntercept = fields.Length > 0;
        var plans = new List<MemberPlan>(props.Length + fields.Length);

        for (var i = 0; i < props.Length; i++)
        {
            var prop = props[i];
            if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
            {
                continue;
            }

            var tupleNames = prop.GetCustomAttribute<TupleElementNamesAttribute>(inherit: true)?.TransformNames;
            if (tupleNames is { Count: > 0 })
            {
                shouldIntercept = true;
            }

            var isRedacted = HasSensitivityAttribute(prop) || _sensitivityPipeline.IsSensitiveFieldName(prop.Name);
            if (isRedacted)
            {
                shouldIntercept = true;
            }

            plans.Add(new MemberPlan
            {
                Name = prop.Name,
                IsRedacted = isRedacted,
                Getter = prop.GetValue,
                TupleElementNames = tupleNames
            });
        }

        for (var i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            var tupleNames = field.GetCustomAttribute<TupleElementNamesAttribute>(inherit: false)?.TransformNames;
            var isRedacted = HasSensitivityAttribute(field) || _sensitivityPipeline.IsSensitiveFieldName(field.Name);

            plans.Add(new MemberPlan
            {
                Name = field.Name,
                IsRedacted = isRedacted,
                Getter = field.GetValue,
                TupleElementNames = tupleNames
            });
        }

        return shouldIntercept ? plans.ToArray() : null;
    }

    private static bool HasSensitivityAttribute(MemberInfo member)
    {
        var customAttributes = Attribute.GetCustomAttributes(member, inherit: true);
        for (var i = 0; i < customAttributes.Length; i++)
        {
            var attrTypeName = customAttributes[i].GetType().Name;
            if (_recognizedSensitivityAttributeNames.Contains(attrTypeName))
            {
                return true;
            }
        }

        return false;
    }
}
