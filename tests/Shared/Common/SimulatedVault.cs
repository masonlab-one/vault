using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;

namespace MasonLab.Vault.Database.Testing;

/// <summary>
/// The vault database secrets engine API answered in process, for a database neither Vault nor OpenBao ships a plugin for
/// (Oracle's plugin is a separate binary that needs Oracle Instant Client). Logins are real: static roles are database
/// users whose password <see cref="RotateAsync"/> changes, dynamic roles create a user per lease (6 s, at most 12 s) and
/// revoking drops it. The package under test cannot tell it from a vault.
/// </summary>
public sealed class SimulatedVault(VaultDatabaseFixture fixture) : HttpMessageHandler
{
    public static readonly Uri Address = new("http://simulated-vault:8200");
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan MaxLease = TimeSpan.FromSeconds(12);

    private readonly ConcurrentDictionary<string, string> passwords = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string User, DateTimeOffset End)> leases = new(StringComparer.Ordinal);
    private int issued;

    public HttpClient Client => new(this, disposeHandler: false);

    public void AddStatic(string name, string password) => passwords[name] = password;

    public async Task RotateAsync(string name)
    {
        var password = NewPassword();
        await fixture.SetPasswordAsync(name, password);
        passwords[name] = password;
    }

    public async Task RevokeAsync(string leaseId)
    {
        if (leases.TryRemove(leaseId, out var lease))
        {
            try
            {
                await fixture.DropLoginAsync(lease.User);
            }
            catch (DbException)
            {
                // Like the vault, keep a lease whose revocation failed so that a later revoke can retry it.
                leases[leaseId] = lease;
                throw;
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        const string staticPrefix = "/v1/database/static-creds/";
        if (request.Method == HttpMethod.Get && path == "/v1/auth/token/lookup-self")
        {
            return Json("""{"data":{"ttl":0,"renewable":false}}""");
        }

        if (request.Method == HttpMethod.Get && path.StartsWith(staticPrefix, StringComparison.Ordinal))
        {
            var name = path[staticPrefix.Length..];
            return passwords.TryGetValue(name, out var password)
                ? Json(JsonSerializer.Serialize(new { lease_id = "", renewable = false, lease_duration = 0, data = new { username = name, password, ttl = 3600 } }))
                : Json("""{"errors":["unknown role"]}""", HttpStatusCode.BadRequest);
        }

        if (request.Method == HttpMethod.Get && path == "/v1/database/creds/" + VaultDatabaseFixture.DynamicRole)
        {
            var user = $"v_dyn_{Interlocked.Increment(ref issued)}_{Guid.NewGuid().ToString("N")[..6]}";
            var password = NewPassword();
            await fixture.CreateLoginAsync(user, password);
            var leaseId = $"database/creds/dynamic/{Guid.NewGuid():N}";
            leases[leaseId] = (user, DateTimeOffset.UtcNow + MaxLease);
            return Json(JsonSerializer.Serialize(new { lease_id = leaseId, renewable = true, lease_duration = (int)Lease.TotalSeconds, data = new { username = user, password } }));
        }

        if (request.Method == HttpMethod.Put && path == "/v1/sys/leases/renew")
        {
            var leaseId = JsonElement.Parse(body).GetProperty("lease_id").GetString()!;
            if (!leases.TryGetValue(leaseId, out var lease))
            {
                return Json("""{"errors":["lease not found"]}""", HttpStatusCode.BadRequest);
            }

            var left = lease.End - DateTimeOffset.UtcNow;
            var granted = (int)Math.Max(0, Math.Min(Lease.TotalSeconds, left.TotalSeconds));
            return Json(JsonSerializer.Serialize(new { lease_id = leaseId, renewable = true, lease_duration = granted }));
        }

        if (request.Method == HttpMethod.Put && path == "/v1/sys/leases/revoke")
        {
            try
            {
                await RevokeAsync(JsonElement.Parse(body).GetProperty("lease_id").GetString()!);
            }
            catch (DbException e)
            {
                // The vault answers a failed revocation with 500.
                return Json(JsonSerializer.Serialize(new { errors = new[] { e.Message } }), HttpStatusCode.InternalServerError);
            }

            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        return Json("""{"errors":["no route"]}""", HttpStatusCode.NotFound);
    }

    private static string NewPassword() => "P" + Guid.NewGuid().ToString("N")[..20] + "x9";

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
