// Copyright © Erickson Lopez. MIT License.
using System;
using System.Data;
using System.Text.RegularExpressions;

namespace EricksonLopez.Auditing.Dapper;

/// <summary>Represents configuration options for <see cref="DapperAuditStore"/>.</summary>
public sealed partial class DapperAuditStoreOptions
{
    private string _table = "audit_records";

    [GeneratedRegex("^[a-zA-Z_][a-zA-Z0-9_]*$")]
    private static partial Regex IdentifierRegex();

    /// <summary>
    /// Gets or sets the factory function that creates open database connections for executing audit commands.
    /// </summary>
    public Func<IDbConnection> ConnectionFactory { get; set; } = null!;

    /// <summary>
    /// Gets or sets a value indicating whether extended multi-plane, organization, security classification, impersonation, metadata, and key identifier columns are persisted and projected.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to persist and query the v3.0.0 extended security schema (<c>002_security_plane_and_impersonation.sql</c>); <see langword="false"/> when targeting legacy v2.0 tables.
    /// The default value is <see langword="true"/>.
    /// </value>
    public bool IncludeExtendedSecurityColumns { get; set; } = true;

    /// <summary>
    /// Gets or sets the SQL pagination dialect emitted for row-limiting queries.
    /// </summary>
    /// <value>
    /// The SQL pagination dialect (<see cref="DapperSqlDialect.AnsiFetchFirst"/> for ANSI SQL:2008 targets).
    /// The default value is <see cref="DapperSqlDialect.StandardLimit"/>.
    /// </value>
    public DapperSqlDialect Dialect { get; set; } = DapperSqlDialect.StandardLimit;

    /// <summary>Gets or sets the database table name where audit records are stored.</summary>
    /// <value>
    /// A valid SQL identifier matching <c>^[a-zA-Z_][a-zA-Z0-9_]*$</c>; assigning <see langword="null"/> or white-space resets the value to <c>audit_records</c>.
    /// The default value is <c>audit_records</c>.
    /// </value>
    /// <exception cref="ArgumentException"><paramref name="value"/> is not a valid SQL identifier.</exception>
    public string Table
    {
        get => _table;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                _table = "audit_records";
                return;
            }

            if (!IdentifierRegex().IsMatch(value))
                throw new ArgumentException($"Table '{value}' is not a valid SQL identifier. It must match ^[a-zA-Z_][a-zA-Z0-9_]*$", nameof(value));
            _table = value;
        }
    }
}
