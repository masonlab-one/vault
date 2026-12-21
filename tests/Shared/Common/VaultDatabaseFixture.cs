using System.Data.Common;
using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Infrastructure;

namespace MasonLab.Vault.Database.Testing;

/// <summary>
/// A database and a dev-mode vault (OpenBao by default; set VAULT_IMAGE=hashicorp/vault:2.x for Vault) on one Docker
/// network, with the database secrets engine, a dynamic role and AppRole auth set up. A fixture whose database has no
/// plugin in either vault (Oracle) uses <see cref="SimulatedVault"/> instead: the same HTTP API, answered in process and
/// backed by real logins in the database. Without Docker the tests skip locally and fail when CI=true.
/// </summary>
public abstract class VaultDatabaseFixture : IAsyncLifetime
{
    public const string RootToken = "dev-root-token";
    public const string DynamicRole = "dynamic";
    public const string KeyValueMount = "kv";
    protected const string DatabaseAlias = "db";

    private INetwork? network;
    private IContainer? vault;
    private SimulatedVault? simulated;

    public string? Unavailable { get; private set; }

    public Uri VaultAddress { get; private set; } = null!;

    public HttpClient Root { get; private set; } = null!;

    /// <summary>Host, port and database, without a login: the login comes from the vault.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>The same, with pooling off, so every open is a physical login.</summary>
    public string Unpooled => With(ConnectionString, "Pooling", "false");

    public string AdminConnectionString { get; private set; } = string.Empty;

    public string AppRoleId { get; private set; } = string.Empty;

    public string AppSecretId { get; private set; } = string.Empty;

    public bool IsSimulated => simulated is not null;

    /// <summary>The vault image; a fixture whose plugin is missing from OpenBao overrides it.</summary>
    public virtual string VaultImage => Environment.GetEnvironmentVariable("VAULT_IMAGE") is { Length: > 0 } image ? image : "openbao/openbao:2.7.4";

    /// <summary>True to answer the vault API in process instead of running a vault container.</summary>
    protected virtual bool UseSimulatedVault => false;

    public abstract DbProviderFactory Factory { get; }

    /// <summary>How a dynamic login's user name starts.</summary>
    public abstract string DynamicPrefix { get; }

    /// <summary>A query returning the user name of the session.</summary>
    public abstract string CurrentUserSql { get; }

    /// <summary>The name the database reports for a login created as <paramref name="name"/>.</summary>
    public virtual string NameOf(string name) => name;

    public static bool IsCi => string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);

    public async ValueTask InitializeAsync()
    {
        try
        {
            await StartAsync();
        }
        catch (Exception exception) when (!IsCi && exception is DockerUnavailableException)
        {
            Unavailable = $"Docker is not available ({exception.GetType().Name}: {exception.Message})";
        }
    }

    public void Require()
    {
        if (Unavailable is not null)
        {
            Assert.Skip(Unavailable + "; set CI=true to make this a failure.");
        }
    }

    /// <summary>A provider for <paramref name="role"/>, signed in with the root token.</summary>
    public VaultDatabaseCredentialProvider NewProvider(string role, Action<VaultDatabaseOptions>? configure = null)
    {
        var options = new VaultDatabaseOptions { Address = VaultAddress, Token = RootToken, Role = role };
        configure?.Invoke(options);
        return new VaultDatabaseCredentialProvider(options, simulated?.Client);
    }

    /// <summary>Applies the vault address (and, when simulated, nothing else is needed) to options built elsewhere.</summary>
    public HttpClient? VaultClient => simulated?.Client;

    /// <summary>A database login managed by a new static role of the same name.</summary>
    public async Task<string> CreateStaticRoleAsync(string name)
    {
        var password = "Init" + Guid.NewGuid().ToString("N")[..16] + "Aa1";
        await CreateLoginAsync(name, password);
        if (simulated is not null)
        {
            simulated.AddStatic(name, password);
        }
        else
        {
            await PostAsync($"database/static-roles/{name}", StaticRoleBody(name));
        }

        return name;
    }

    /// <summary>Writes a new version of a KV v2 secret under <see cref="KeyValueMount"/> (real vault only).</summary>
    public Task WriteKeyValueAsync(string path, object data) =>
        simulated is not null
            ? throw new NotSupportedException("The simulated vault has no KV v2 engine.")
            : PostAsync($"{KeyValueMount}/data/{path}", new { data });

    public Task RotateAsync(string staticRole) =>
        simulated is not null ? simulated.RotateAsync(staticRole) : PostAsync($"database/rotate-role/{staticRole}", new { });

    public Task RevokeLeaseAsync(string leaseId) =>
        simulated is not null ? simulated.RevokeAsync(leaseId) : PutAsync("sys/leases/revoke", new { lease_id = leaseId });

    public async Task<string> CurrentUserAsync(DbDataSource source)
    {
        var connection = await source.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using (connection)
        {
            return await CurrentUserAsync(connection);
        }
    }

    public async Task<string> CurrentUserAsync(DbConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = CurrentUserSql;
        return Convert.ToString(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken), System.Globalization.CultureInfo.InvariantCulture)!;
    }

    public abstract Task<bool> LoginExistsAsync(string name);

    public async ValueTask DisposeAsync()
    {
        Root?.Dispose();
        simulated?.Dispose();
        if (vault is not null)
        {
            await vault.DisposeAsync();
        }

        await DisposeDatabaseAsync();
        if (network is not null)
        {
            await network.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>Starts the database on the network under <see cref="DatabaseAlias"/>; returns an admin connection string.</summary>
    protected abstract Task<string> StartDatabaseAsync(INetwork network);

    protected abstract ValueTask DisposeDatabaseAsync();

    /// <summary>The body of <c>database/config/db</c>.</summary>
    protected abstract object PluginConfig();

    /// <summary>The body of <c>database/roles/dynamic</c>, without db_name and TTLs.</summary>
    protected abstract object DynamicStatements();

    protected abstract object StaticRoleBody(string name);

    /// <summary>Creates a login with a password as the admin.</summary>
    public abstract Task CreateLoginAsync(string name, string password);

    /// <summary>Sets a login's password as the admin.</summary>
    public abstract Task SetPasswordAsync(string name, string password);

    /// <summary>Drops a login as the admin, ending its sessions.</summary>
    public abstract Task DropLoginAsync(string name);

    public async Task ExecuteAdminAsync(string sql)
    {
        var connection = Factory.CreateConnection()!;
        await using (connection)
        {
            connection.ConnectionString = AdminConnectionString;
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    public async Task<object?> ScalarAdminAsync(string sql)
    {
        var connection = Factory.CreateConnection()!;
        await using (connection)
        {
            connection.ConnectionString = AdminConnectionString;
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return await command.ExecuteScalarAsync();
        }
    }

    protected string With(string connectionString, string key, string? value)
    {
        var builder = Factory.CreateConnectionStringBuilder()!;
        builder.ConnectionString = connectionString;
        if (value is null)
        {
            builder.Remove(key);
        }
        else
        {
            builder[key] = value;
        }

        return builder.ConnectionString;
    }

    private async Task StartAsync()
    {
        network = new NetworkBuilder().Build();
        await network.CreateAsync();
        var databaseTask = StartDatabaseAsync(network);
        if (UseSimulatedVault)
        {
            AdminConnectionString = await databaseTask;
            ConnectionString = DbDriverHooks.Default.WithCredentials(AdminConnectionString, null, Factory);
            simulated = new SimulatedVault(this);
            VaultAddress = SimulatedVault.Address;
            Root = new HttpClient();
            return;
        }

        vault = new ContainerBuilder(VaultImage)
            .WithNetwork(network)
            .WithEnvironment("BAO_DEV_ROOT_TOKEN_ID", RootToken)
            .WithEnvironment("BAO_DEV_LISTEN_ADDRESS", "0.0.0.0:8200")
            .WithEnvironment("VAULT_DEV_ROOT_TOKEN_ID", RootToken)
            .WithEnvironment("VAULT_DEV_LISTEN_ADDRESS", "0.0.0.0:8200")
            .WithEnvironment("SKIP_SETCAP", "true")
            .WithCommand("server", "-dev")
            .WithPortBinding(8200, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8200).ForPath("/v1/sys/health")))
            .Build();
        await Task.WhenAll(databaseTask, vault.StartAsync());
        AdminConnectionString = await databaseTask;
        ConnectionString = DbDriverHooks.Default.WithCredentials(AdminConnectionString, null, Factory);
        VaultAddress = new Uri($"http://{vault.Hostname}:{vault.GetMappedPublicPort(8200)}");
        Root = new HttpClient { BaseAddress = new Uri(VaultAddress, "/v1/") };
        Root.DefaultRequestHeaders.Add("X-Vault-Token", RootToken);

        await PostAsync("sys/mounts/database", new { type = "database" });
        await PostAsync($"sys/mounts/{KeyValueMount}", new { type = "kv", options = new { version = "2" } });
        await PostAsync($"database/config/{DatabaseAlias}", PluginConfig());
        var role = JsonSerializer.SerializeToNode(DynamicStatements())!.AsObject();
        role["db_name"] = DatabaseAlias;
        role["default_ttl"] = "6s";
        role["max_ttl"] = "12s";
        await PostAsync($"database/roles/{DynamicRole}", role);

        await PostAsync("sys/auth/approle", new { type = "approle" });
        await PutAsync("sys/policies/acl/app", new
        {
            policy = """
                path "database/static-creds/*" { capabilities = ["read"] }
                path "database/creds/*" { capabilities = ["read"] }
                path "kv/data/*" { capabilities = ["read"] }
                path "sys/leases/renew" { capabilities = ["update"] }
                path "sys/leases/revoke" { capabilities = ["update"] }
                """,
        });
        await PostAsync("auth/approle/role/app", new { token_policies = new[] { "app" }, token_ttl = "1h", token_max_ttl = "4h" });
        AppRoleId = (await GetAsync("auth/approle/role/app/role-id")).GetProperty("data").GetProperty("role_id").GetString()!;
        using var secret = await Root.PostAsync("auth/approle/role/app/secret-id", JsonContent.Create(new { }));
        secret.EnsureSuccessStatusCode();
        AppSecretId = (await secret.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("secret_id").GetString()!;
    }

    private async Task<JsonElement> GetAsync(string path)
    {
        using var response = await Root.GetAsync(path);
        await EnsureAsync(response, path);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task PostAsync(string path, object body)
    {
        using var response = await Root.PostAsync(path, JsonContent.Create(body));
        await EnsureAsync(response, path);
    }

    private async Task PutAsync(string path, object body)
    {
        using var response = await Root.PutAsync(path, JsonContent.Create(body));
        await EnsureAsync(response, path);
    }

    private static async Task EnsureAsync(HttpResponseMessage response, string path)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Vault set-up {path} failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
    }
}
