// Copyright © Erickson Lopez. MIT License.
using System.Threading;
using System.Threading.Tasks;

namespace EricksonLopez.Auditing;

/// <summary>
/// Defines an asynchronous sink for dispatching real-time security alerts (such as <c>GENESIS</c>, <c>BreakGlass</c>, or delegated support impersonation activity) to SIEM, SOC, or incident-response channels.
/// </summary>
public interface IAuditSecurityAlertSink
{
    /// <summary>
    /// Emits a structured security alert asynchronously.
    /// </summary>
    /// <param name="alert">The immutable security alert payload.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the asynchronous operation.</param>
    /// <returns>A <see cref="ValueTask"/> representing the asynchronous (or synchronously completed) alert dispatch operation.</returns>
    ValueTask EmitAlertAsync(AuditSecurityAlert alert, CancellationToken cancellationToken = default);
}
