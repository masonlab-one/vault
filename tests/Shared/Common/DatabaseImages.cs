namespace MasonLab.Vault.Database.Testing;

/// <summary>
/// The database server images the integration tests start. The defaults are the newest releases; CI runs the
/// integration tests a second time with each variable set to the oldest supported release (see .github/workflows).
/// </summary>
public static class DatabaseImages
{
    public static string Postgres => Image("POSTGRES_IMAGE", "postgres:19");

    public static string SqlServer => Image("SQLSERVER_IMAGE", "mcr.microsoft.com/mssql/server:2025-latest");

    public static string MySql => Image("MYSQL_IMAGE", "mysql:9.7");

    public static string MongoDB => Image("MONGODB_IMAGE", "mongo:9.0");

    private static string Image(string variable, string newest) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } image ? image : newest;
}
