// Copyright © Erickson Lopez. MIT License.
namespace EricksonLopez.Auditing;

internal interface IAuditStoreDecorator
{
    IAuditStore InnerStore { get; }
}
