using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace MasonLab.Vault.Database.Testing;

/// <summary>An in-memory ADO.NET driver: a login is accepted when <see cref="Accept"/> says so; records opens and pool clears.</summary>
public sealed class FakeDbFactory : DbProviderFactory
{
    public Func<string?, string?, bool> Accept { get; set; } = (_, _) => true;

    public ConcurrentQueue<string> Opened { get; } = new();

    public ConcurrentQueue<string> Cleared { get; } = new();

    public override DbConnection CreateConnection() => new FakeDbConnection(this);

    public override DbConnectionStringBuilder CreateConnectionStringBuilder() => new();

    public void ClearPool(DbConnection connection) => Cleared.Enqueue(connection.ConnectionString);
}

public sealed class FakeDbConnection(FakeDbFactory factory) : DbConnection
{
    private ConnectionState state = ConnectionState.Closed;

    [AllowNull]
    public override string ConnectionString { get; set; } = string.Empty;

    public override string Database => "fake";

    public override string DataSource => "fake";

    public override string ServerVersion => "1";

    public override ConnectionState State => state;

    protected override DbProviderFactory DbProviderFactory => factory;

    public override void Open()
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = ConnectionString };
        var user = builder.TryGetValue("User ID", out var u) ? u as string : null;
        var password = builder.TryGetValue("Password", out var p) ? p as string : null;
        if (!factory.Accept(user, password))
        {
            throw new FakeLoginException();
        }

        factory.Opened.Enqueue(ConnectionString);
        state = ConnectionState.Open;
    }

    public override void Close() => state = ConnectionState.Closed;

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

    protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
}

public sealed class FakeLoginException() : DbException("password authentication failed")
{
    public override string? SqlState => "28P01";
}
