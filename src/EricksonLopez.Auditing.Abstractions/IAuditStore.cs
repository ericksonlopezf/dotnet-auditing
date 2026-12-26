// Copyright © Erickson Lopez. MIT License.
namespace EricksonLopez.Auditing;

/// <summary>Defines the persistence store contract for appending and querying immutable audit records.</summary>
public interface IAuditStore : IAuditRecordWriter, IAuditRecordReader
{
}
