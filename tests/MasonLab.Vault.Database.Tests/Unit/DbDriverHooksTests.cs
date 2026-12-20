using System.Data.Common;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;
using Npgsql;

namespace MasonLab.Vault.Database.Tests.Unit;

public sealed class DbDriverHooksTests
{
    private static readonly DatabaseCredentials Login = TestLogins.Static("app_user", "p;w=1");

    [Fact]
    public void The_login_is_written_with_the_drivers_own_builder_and_its_synonyms()
    {
        var written = DbDriverHooks.Default.WithCredentials("Host=db;Username=old;Password=old", Login, NpgsqlFactory.Instance);

        var builder = new NpgsqlConnectionStringBuilder(written);
        Assert.Equal("app_user", builder.Username);
        Assert.Equal("p;w=1", builder.Password);
        Assert.Equal("db", builder.Host);
    }

    [Fact]
    public void A_null_login_removes_the_user_and_password()
    {
        var written = DbDriverHooks.Default.WithCredentials("Host=db;User ID=old;Password=secret", null, NpgsqlFactory.Instance);

        Assert.DoesNotContain("old", written, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_factory_a_plain_builder_and_the_configured_keys_are_used()
    {
        var hooks = DbDriverHooks.Default with { UsernameKey = "uid", PasswordKey = "pwd" };

        var written = hooks.WithCredentials("Server=db", Login);

        var builder = new DbConnectionStringBuilder { ConnectionString = written };
        Assert.Equal("app_user", builder["uid"]);
        Assert.Equal("p;w=1", builder["pwd"]);
    }

    [Fact]
    public void The_generic_failure_test_reads_the_sqlstate()
    {
        Assert.True(DbDriverHooks.IsSqlStateAuthenticationFailure(new FakeLoginException()));
        Assert.True(DbDriverHooks.Default.IsAuthenticationFailure(new PostgresException("denied", "FATAL", "FATAL", "28000")));
        Assert.False(DbDriverHooks.Default.IsAuthenticationFailure(new PostgresException("gone", "FATAL", "FATAL", "3D000")));
        Assert.False(DbDriverHooks.Default.IsAuthenticationFailure(new TimeoutException()));
    }

    [Fact]
    public void Hooks_are_records_so_presets_compare_and_copy()
    {
        Assert.Equal(DbDriverHooks.Default, new DbDriverHooks());
        Assert.NotEqual(DbDriverHooks.Default, DbDriverHooks.Default with { PasswordKey = "pwd" });
    }
}
