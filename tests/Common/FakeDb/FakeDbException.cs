// Copyright © Erickson Lopez. MIT License.
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace EricksonLopez.Auditing.Tests.Common;

[ExcludeFromCodeCoverage]
internal sealed class FakeDbException : DbException
{
    public FakeDbException(string message) : base(message)
    {
    }
}
