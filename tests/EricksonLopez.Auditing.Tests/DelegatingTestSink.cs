// Copyright © Erickson Lopez. MIT License.
using System;
using Serilog.Core;
using Serilog.Events;

namespace EricksonLopez.Auditing.Tests;

/// <summary>
/// Minimal in-memory Serilog <see cref="ILogEventSink"/> capturing structured log events during tests.
/// </summary>
public sealed class DelegatingTestSink : ILogEventSink
{
    private readonly Action<LogEvent> _onEmit;

    public DelegatingTestSink(Action<LogEvent> onEmit)
    {
        _onEmit = onEmit ?? throw new ArgumentNullException(nameof(onEmit));
    }

    public void Emit(LogEvent logEvent) => _onEmit(logEvent);
}
