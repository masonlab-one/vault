#if !NET11_0_OR_GREATER
using MasonLab.Vault.Database.Application;
using Microsoft.EntityFrameworkCore;
using MySql.Data.MySqlClient;

namespace MasonLab.Vault.Database.EntityFrameworkCore.Tests.Integration;

// MySql.EntityFrameworkCore runs over MySql.Data (not MySqlConnector), which sets no SQLSTATE on a rejected login: the
// generic hooks get a predicate of the app's own, the error 1045 anywhere in the exception chain. It has no EF Core 11
// release yet, so this runs on .NET 10 only.
public sealed class EfMySqlTests(MySqlVaultFixture fixture) : EfScenarios<MySqlVaultFixture>(fixture), IClassFixture<MySqlVaultFixture>
{
    private static readonly DbDriverHooks MySqlDataHooks = DbDriverHooks.Default with { IsAuthenticationFailure = AccessDenied };

    protected override DbDriverHooks Hooks => MySqlDataHooks;

    protected override void UseDatabase(DbContextOptionsBuilder options, string connectionString) => options.UseMySQL(connectionString);

    private static bool AccessDenied(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is MySqlException { Number: 1045 })
            {
                return true;
            }
        }

        return false;
    }
}
#endif
