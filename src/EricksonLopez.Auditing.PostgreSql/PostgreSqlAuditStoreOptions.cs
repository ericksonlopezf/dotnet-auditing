// Copyright © Erickson Lopez. MIT License.
using System;
using System.Data;
using System.Text.RegularExpressions;

namespace EricksonLopez.Auditing.PostgreSql;

/// <summary>Represents configuration options for <see cref="PostgreSqlAuditStore"/>.</summary>
public sealed partial class PostgreSqlAuditStoreOptions
{
    private string _schema = "audit";
    private string _table = "records";

    [GeneratedRegex("^[a-zA-Z_][a-zA-Z0-9_]*$")]
    private static partial Regex IdentifierRegex();

    /// <summary>
    /// Gets or sets the factory function that creates open database connections for executing audit commands.
    /// </summary>
    public Func<IDbConnection> ConnectionFactory { get; set; } = null!;

    /// <summary>
    /// Gets or sets a value indicating whether extended multi-plane (<c>execution_plane</c>), organization (<c>organization_id</c>),
    /// security classification (<c>security_classification</c>), delegated impersonation, <c>key_id</c>, and <c>metadata</c> JSONB columns and session GUCs are persisted and queried.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to persist and query the v3.0.0 extended security schema (<c>002_security_plane_and_impersonation.sql</c>); <see langword="false"/> only when targeting legacy v2.0 tables.
    /// The default value is <see langword="true"/>.
    /// </value>
    public bool IncludeExtendedSecurityColumns { get; set; } = true;

    /// <summary>Gets or sets the PostgreSQL schema containing the audit table.</summary>
    /// <value>
    /// A valid non-empty SQL identifier matching <c>^[a-zA-Z_][a-zA-Z0-9_]*$</c>. The default value is <c>audit</c>.
    /// </value>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/>, empty, white space, or not a valid SQL identifier.</exception>
    public string Schema
    {
        get => _schema;
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (!IdentifierRegex().IsMatch(value))
                throw new ArgumentException($"Schema '{value}' is not a valid SQL identifier. It must match ^[a-zA-Z_][a-zA-Z0-9_]*$", nameof(value));
            _schema = value;
        }
    }

    /// <summary>Gets or sets the table name where audit records are stored.</summary>
    /// <value>
    /// A valid non-empty SQL identifier matching <c>^[a-zA-Z_][a-zA-Z0-9_]*$</c>. The default value is <c>records</c>.
    /// </value>
    /// <exception cref="ArgumentException"><paramref name="value"/> is <see langword="null"/>, empty, white space, or not a valid SQL identifier.</exception>
    public string Table
    {
        get => _table;
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (!IdentifierRegex().IsMatch(value))
                throw new ArgumentException($"Table '{value}' is not a valid SQL identifier. It must match ^[a-zA-Z_][a-zA-Z0-9_]*$", nameof(value));
            _table = value;
        }
    }
}
