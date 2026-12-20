using System.Net;
using MasonLab.Vault.Database.Domain;

namespace MasonLab.Vault.Database.Tests.Unit;

public sealed class AuthTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AppRole_signs_in_and_uses_the_client_token()
    {
        using var h = new Harness(o =>
        {
            o.AuthMethod = VaultAuthMethod.AppRole;
            o.Token = null;
            o.RoleId = "role-123";
            o.SecretId = "secret-456";
        });
        h.Vault.On("POST /v1/auth/approle/login", FakeVault.Login("approle-token", 3600));
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));

        await h.Provider.GetCredentialsAsync(Cancel);

        var login = Assert.Single(h.Vault.Requests, r => r.Route == "POST /v1/auth/approle/login");
        Assert.Equal("""{"role_id":"role-123","secret_id":"secret-456"}""", login.Body);
        Assert.Null(login.Token);
        Assert.Equal("approle-token", Assert.Single(h.Vault.Requests, r => r.Route == "GET " + Harness.StaticPath).Token);
    }

    [Fact]
    public async Task A_renewable_token_is_renewed_and_a_capped_one_replaced_by_a_new_sign_in()
    {
        using var h = new Harness(o =>
        {
            o.AuthMethod = VaultAuthMethod.AppRole;
            o.Token = null;
            o.RoleId = "role";
            o.SecretId = "secret";
            o.StaticRecheckInterval = TimeSpan.FromSeconds(50);
        });
        h.Vault.On("POST /v1/auth/approle/login", FakeVault.Login("t-1", 90));
        h.Vault.On("POST /v1/auth/token/renew-self", FakeVault.Login("t-1", 90));
        h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 3600));
        await h.Provider.GetCredentialsAsync(Cancel);

        // Token refresh at 60 s: renewed.
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        await h.Provider.GetCredentialsAsync(Cancel);
        await h.SettleAsync(_ => h.Vault.Count("GET " + Harness.StaticPath) == 2);
        Assert.Equal(1, h.Vault.Count("POST /v1/auth/token/renew-self"));
        Assert.Equal(1, h.Vault.Count("POST /v1/auth/approle/login"));

        // Renewal that does not extend the token (max TTL): sign in again.
        h.Vault.On("POST /v1/auth/token/renew-self", FakeVault.Login("t-1", 5));
        h.Vault.On("POST /v1/auth/approle/login", FakeVault.Login("t-2", 90));
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        await h.Provider.GetCredentialsAsync(Cancel);
        await h.SettleAsync(_ => h.Vault.Count("GET " + Harness.StaticPath) == 3);

        Assert.Equal(2, h.Vault.Count("POST /v1/auth/approle/login"));
        Assert.Equal("t-2", h.Vault.Requests.Last(r => r.Route == "GET " + Harness.StaticPath).Token);
    }

    [Fact]
    public async Task A_refused_token_triggers_one_new_sign_in()
    {
        using var h = new Harness(o =>
        {
            o.AuthMethod = VaultAuthMethod.AppRole;
            o.Token = null;
            o.RoleId = "role";
            o.SecretId = "secret";
        });
        var logins = 0;
        h.Vault.On("POST /v1/auth/approle/login", _ => FakeVault.Json(FakeVault.Login($"t-{++logins}", 3600)));
        h.Vault.On("GET " + Harness.StaticPath, r => r.Token == "t-1"
            ? FakeVault.Json("""{"errors":["permission denied"]}""", HttpStatusCode.Forbidden)
            : FakeVault.Json(FakeVault.StaticCreds("app_user", "pw-1", 300)));

        var login = await h.Provider.GetCredentialsAsync(Cancel);

        Assert.Equal("pw-1", login.Password);
        Assert.Equal(2, logins);
    }

    [Fact]
    public async Task Kubernetes_signs_in_with_the_service_account_token_file()
    {
        var jwtFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(jwtFile, "eyJ.jwt.sig\n", Cancel);
        try
        {
            using var h = new Harness(o =>
            {
                o.AuthMethod = VaultAuthMethod.Kubernetes;
                o.Token = null;
                o.KubernetesRole = "orders";
                o.KubernetesTokenFile = jwtFile;
                o.AuthMount = "k8s-prod";
            });
            h.Vault.On("POST /v1/auth/k8s-prod/login", FakeVault.Login("k8s-token", 3600));
            h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));

            await h.Provider.GetCredentialsAsync(Cancel);

            Assert.Equal("""{"role":"orders","jwt":"eyJ.jwt.sig"}""", Assert.Single(h.Vault.Requests, r => r.Route == "POST /v1/auth/k8s-prod/login").Body);
            Assert.Equal("k8s-token", h.Vault.Requests.Last().Token);
        }
        finally
        {
            File.Delete(jwtFile);
        }
    }

    [Fact]
    public async Task A_token_file_is_read_and_its_ttl_looked_up()
    {
        var tokenFile = Path.GetTempFileName();
        await File.WriteAllTextAsync(tokenFile, "file-token\n", Cancel);
        try
        {
            using var h = new Harness(o =>
            {
                o.Token = null;
                o.TokenFile = tokenFile;
            });
            h.Vault.On("GET /v1/auth/token/lookup-self", """{"data":{"ttl":120,"renewable":true}}""");
            h.Vault.On("GET " + Harness.StaticPath, FakeVault.StaticCreds("app_user", "pw-1", 300));

            await h.Provider.GetCredentialsAsync(Cancel);

            Assert.All(h.Vault.Requests, r => Assert.Equal("file-token", r.Token));
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task A_missing_secret_file_names_the_file_but_never_a_secret()
    {
        using var h = new Harness(o =>
        {
            o.AuthMethod = VaultAuthMethod.AppRole;
            o.Token = null;
            o.RoleId = "role";
            o.SecretIdFile = "/nonexistent/secret-id";
        });

        var failure = await Assert.ThrowsAsync<VaultCredentialException>(() => h.Provider.GetCredentialsAsync(Cancel).AsTask());

        Assert.Contains("/nonexistent/secret-id", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_login_reports_the_status_and_the_vault_error()
    {
        using var h = new Harness(o =>
        {
            o.AuthMethod = VaultAuthMethod.AppRole;
            o.Token = null;
            o.RoleId = "role";
            o.SecretId = "super-secret-id";
        });
        h.Vault.On("POST /v1/auth/approle/login", """{"errors":["invalid role or secret ID"]}""", HttpStatusCode.BadRequest);

        var failure = await Assert.ThrowsAsync<VaultCredentialException>(() => h.Provider.GetCredentialsAsync(Cancel).AsTask());

        Assert.Equal(400, failure.StatusCode);
        Assert.Contains("invalid role or secret ID", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-id", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreachable_vault_is_reported_by_kind()
    {
        var options = new Application.VaultDatabaseOptions
        {
            Address = new Uri("http://127.0.0.1:1"),
            Role = "app",
            Token = "t",
            RequestTimeout = TimeSpan.FromSeconds(2),
        };
        using var provider = new Infrastructure.VaultDatabaseCredentialProvider(options);

        var failure = await Assert.ThrowsAsync<VaultCredentialException>(() => provider.GetCredentialsAsync(Cancel).AsTask());

        Assert.Contains("could not reach the vault", failure.Message, StringComparison.Ordinal);
    }
}
