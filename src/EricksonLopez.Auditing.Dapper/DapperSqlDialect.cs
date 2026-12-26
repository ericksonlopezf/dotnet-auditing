// Copyright © Erickson Lopez. MIT License.

namespace EricksonLopez.Auditing.Dapper;

/// <summary>Specifies the SQL pagination syntax dialect emitted by <see cref="DapperAuditStore"/> and <see cref="DapperAuditIntegrityVerifier"/>.</summary>
public enum DapperSqlDialect
{
    /// <summary>Standard <c>LIMIT @Limit</c> syntax (PostgreSQL, MySQL, MariaDB, SQLite).</summary>
    StandardLimit = 0,

    /// <summary>ANSI SQL:2008 <c>FETCH FIRST @Limit ROWS ONLY</c> syntax (PostgreSQL, SQL Server 2012+, Oracle 12c+, DB2).</summary>
    AnsiFetchFirst = 1
}
