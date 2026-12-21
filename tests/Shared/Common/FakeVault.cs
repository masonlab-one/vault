using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace MasonLab.Vault.Database.Testing;

/// <summary>An in-memory vault: answers by "METHOD path" and records every request.</summary>
public sealed class FakeVault : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Func<Recorded, HttpResponseMessage>> routes = new(StringComparer.Ordinal);

    public ConcurrentQueue<Recorded> Requests { get; } = new();

    public TaskCompletionSource? Gate { get; set; }

    public void On(string route, Func<Recorded, HttpResponseMessage> answer) => routes[route] = answer;

    public void On(string route, string json, HttpStatusCode status = HttpStatusCode.OK) => On(route, _ => Json(json, status));

    public int Count(string route) => Requests.Count(r => r.Route == route);

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static string StaticCreds(string username, string password, int ttl) =>
        $$$"""{"lease_id":"","renewable":false,"lease_duration":0,"data":{"username":"{{{username}}}","password":"{{{password}}}","ttl":{{{ttl}}},"rotation_period":3600}}""";

    public static string DynamicCreds(string username, string password, string leaseId, int leaseDuration) =>
        $$$"""{"lease_id":"{{{leaseId}}}","renewable":true,"lease_duration":{{{leaseDuration}}},"data":{"username":"{{{username}}}","password":"{{{password}}}"}}""";

    public static string KeyValue(string fields, int version = 1) =>
        """{"lease_id":"","renewable":false,"lease_duration":0,"data":{"data":""" + fields
        + ""","metadata":{"version":""" + version.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + ""","deletion_time":"","destroyed":false}}}""";

    public static string Lease(string leaseId, int leaseDuration) =>
        $$$"""{"lease_id":"{{{leaseId}}}","renewable":true,"lease_duration":{{{leaseDuration}}},"data":null}""";

    public static string Login(string token, int ttl, bool renewable = true) =>
        $$$"""{"auth":{"client_token":"{{{token}}}","renewable":{{{(renewable ? "true" : "false")}}},"lease_duration":{{{ttl}}}}}""";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var route = $"{request.Method} {request.RequestUri!.AbsolutePath}";
        var recorded = new Recorded(
            route,
            request.Headers.TryGetValues("X-Vault-Token", out var tokens) ? tokens.Single() : null,
            request.Headers.TryGetValues("X-Vault-Namespace", out var namespaces) ? namespaces.Single() : null,
            body);
        Requests.Enqueue(recorded);
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        return routes.TryGetValue(route, out var answer)
            ? answer(recorded)
            : Json("""{"errors":["no route"]}""", HttpStatusCode.NotFound);
    }

    public sealed record Recorded(string Route, string? Token, string? Namespace, string Body);
}
