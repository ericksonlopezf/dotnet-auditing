// Copyright © Erickson Lopez. MIT License.
using System;
using System.Data;
using System.Text.RegularExpressions;

namespace EricksonLopez.Auditing.Oracle;

/// <summary>Represents configuration options for <see cref="OracleAuditStore"/>.</summary>
public sealed partial class OracleAuditStoreOptions
{
    private string _schema = "AUDIT_USER";
    private string _table = "AUDIT_RECORDS";

    [GeneratedRegex("^[a-zA-Z_][a-zA-Z0-9_]*$")]
    private static partial Regex IdentifierRegex();

    /// <summary>
    /// Gets or sets the factory function that creates open database connections for executing audit commands.
    /// </summary>
    public Func<IDbConnection> ConnectionFactory { get; set; } = null!;

    /// <summary>Gets or sets the database schema or owner containing the audit table.</summary>
    /// <value>
    /// A valid SQL identifier matching <c>^[a-zA-Z_][a-zA-Z0-9_]*$</c>; assigning <see langword="null"/> or white-space clears the schema qualification.
    /// The default value is <c>AUDIT_USER</c>.
    /// </value>
    /// <exception cref="ArgumentException"><paramref name="value"/> is not a valid SQL identifier.</exception>
    public string Schema
    {
        get => _schema;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                _schema = string.Empty;
                return;
            }

            if (!IdentifierRegex().IsMatch(value))
                throw new ArgumentException($"Schema '{value}' is not a valid SQL identifier. It must match ^[a-zA-Z_][a-zA-Z0-9_]*$", nameof(value));
            _schema = value;
        }
    }

    /// <summary>Gets or sets the table name where audit records are stored.</summary>
    /// <value>
    /// A valid non-empty SQL identifier matching <c>^[a-zA-Z_][a-zA-Z0-9_]*$</c>. The default value is <c>AUDIT_RECORDS</c>.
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

    /// <summary>
    /// Gets or sets a value indicating whether extended multi-plane, organization, security classification, impersonation, metadata, and key identifier columns are persisted and projected.
    /// </summary>
    /// <value>
    /// <see langword="true"/> to persist and query the v3.0.0 extended security schema (<c>002_security_plane_and_impersonation.sql</c>); <see langword="false"/> only when targeting legacy v2.0 tables that have not yet run migration 002.
    /// The default value is <see langword="true"/>.
    /// </value>
    public bool IncludeExtendedSecurityColumns { get; set; } = true;
}
