// Copyright © Erickson Lopez. MIT License.
using System.Threading.Tasks;
using Dapper;
using Oracle.ManagedDataAccess.Client;
using Testcontainers.Oracle;
using Xunit;

namespace EricksonLopez.Auditing.IntegrationTests;

public sealed class OracleFixture : IAsyncLifetime
{
    public OracleContainer Container { get; } = new OracleBuilder("gvenzl/oracle-xe:21-slim-faststart").Build();

    public async Task InitializeAsync()
    {
        await Container.StartAsync();

        var appCsb = new OracleConnectionStringBuilder(Container.GetConnectionString());
        var sysCsb = new OracleConnectionStringBuilder(Container.GetConnectionString())
        {
            UserID = "SYS",
            DBAPrivilege = "SYSDBA"
        };

        await using (var sysConn = new OracleConnection(sysCsb.ConnectionString))
        {
            await sysConn.OpenAsync();
            await sysConn.ExecuteAsync($"GRANT EXECUTE ON SYS.DBMS_RLS TO {appCsb.UserID}");
        }

        await using var conn = new OracleConnection(Container.GetConnectionString());
        await conn.OpenAsync();

        foreach (var stmt in MigrationScriptLoader.SplitOracleStatements(
                     MigrationScriptLoader.Load("EricksonLopez.Auditing.Oracle", "001_initial_schema.sql")))
        {
            await conn.ExecuteAsync(stmt);
        }

        foreach (var stmt in MigrationScriptLoader.SplitOracleStatements(
                     MigrationScriptLoader.Load("EricksonLopez.Auditing.Oracle", "002_security_plane_and_impersonation.sql")))
        {
            await conn.ExecuteAsync(stmt);
        }
    }

    public async Task DisposeAsync()
    {
        await Container.DisposeAsync();
    }
}
