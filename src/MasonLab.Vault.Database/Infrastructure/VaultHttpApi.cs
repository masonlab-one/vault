using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MasonLab.Vault.Database.Application;
using MasonLab.Vault.Database.Domain;

namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>
/// The vault HTTP API (Vault and OpenBao share it) over a plain <see cref="HttpClient"/>. Every failure becomes a
/// <see cref="VaultCredentialException"/> whose message names the step and status, never a token, secret or password.
/// </summary>
internal sealed class VaultHttpApi(HttpClient http, VaultDatabaseOptions options) : IVaultApi
{
    private const int MaxErrorLength = 200;

    private readonly Uri root = new(options.Address!.AbsoluteUri.TrimEnd('/') + "/v1/");

    public async Task<(string Token, bool Renewable, TimeSpan? Ttl)> LoginAsync(CancellationToken cancellationToken)
    {
        switch (options.AuthMethod)
        {
            case VaultAuthMethod.Token:
                {
                    var token = options.Token is { Length: > 0 } given ? given.Trim() : await ReadFileAsync(options.TokenFile!, "token file", cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var lookup = await SendAsync(HttpMethod.Get, "auth/token/lookup-self", token, null, VaultJsonContext.Default.VaultResponseTokenLookupData, "token lookup", cancellationToken).ConfigureAwait(false);
                        return (token, lookup.Data?.Renewable ?? false, Seconds(lookup.Data?.Ttl ?? 0));
                    }
                    catch (VaultCredentialException exception) when (exception.StatusCode == 403)
                    {
                        // A policy without lookup-self: use the token as it is, without renewing it.
                        return (token, false, null);
                    }
                }

            case VaultAuthMethod.AppRole:
                {
                    var secretId = options.SecretId is { Length: > 0 } given ? given : await ReadFileAsync(options.SecretIdFile!, "secret ID file", cancellationToken).ConfigureAwait(false);
                    var body = JsonContent.Create(new AppRoleLogin(options.RoleId!, secretId), VaultJsonContext.Default.AppRoleLogin);
                    return await LoginWithAsync(body, "AppRole login", cancellationToken).ConfigureAwait(false);
                }

            case VaultAuthMethod.Kubernetes:
                {
                    var jwt = await ReadFileAsync(options.KubernetesTokenFile, "Kubernetes service account token file", cancellationToken).ConfigureAwait(false);
                    var body = JsonContent.Create(new KubernetesLogin(options.KubernetesRole!, jwt), VaultJsonContext.Default.KubernetesLogin);
                    return await LoginWithAsync(body, "Kubernetes login", cancellationToken).ConfigureAwait(false);
                }

            default:
                throw new VaultCredentialException($"AuthMethod {options.AuthMethod} is not supported.");
        }
    }

    public async Task<(bool Renewable, TimeSpan? Ttl)> RenewTokenAsync(string token, CancellationToken cancellationToken)
    {
        using var body = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        var answer = await SendAsync(HttpMethod.Post, "auth/token/renew-self", token, body, VaultJsonContext.Default.VaultResponseJsonElement, "token renewal", cancellationToken).ConfigureAwait(false);
        return (answer.Auth?.Renewable ?? false, Seconds(answer.Auth?.LeaseDuration ?? 0));
    }

    public async Task<VaultSecret> ReadCredentialsAsync(string token, CancellationToken cancellationToken)
    {
        if (options.RoleKind == VaultRoleKind.KeyValue)
        {
            return await ReadKeyValueAsync(token, cancellationToken).ConfigureAwait(false);
        }

        var isStatic = options.RoleKind == VaultRoleKind.Static;
        var path = $"{Segments(options.Mount)}/{(isStatic ? "static-creds" : "creds")}/{Uri.EscapeDataString(options.Role!)}";
        var answer = await SendAsync(HttpMethod.Get, path, token, null, VaultJsonContext.Default.VaultResponseCredentialData, "database credentials read", cancellationToken).ConfigureAwait(false);
        if (answer.Data is not { Username: { Length: > 0 } username, Password: { Length: > 0 } password })
        {
            throw new VaultCredentialException($"The vault holds no database login at {path}.");
        }

        var duration = TimeSpan.FromSeconds(isStatic ? answer.Data.Ttl ?? 0 : answer.LeaseDuration);
        return new VaultSecret(username, password, answer.LeaseId, answer.Renewable, duration);
    }

    private async Task<VaultSecret> ReadKeyValueAsync(string token, CancellationToken cancellationToken)
    {
        var path = $"{Segments(options.Mount)}/data/{Segments(options.Role!)}";
        var answer = await SendAsync(HttpMethod.Get, path, token, null, VaultJsonContext.Default.VaultResponseJsonElement, "key-value secret read", cancellationToken).ConfigureAwait(false);
        var secret = answer.Data.ValueKind == JsonValueKind.Object && answer.Data.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Object
            ? inner
            : throw new VaultCredentialException($"The vault holds no KV v2 secret at {path} (a deleted or destroyed version, or a KV v1 mount).");

        // Key names are given by the caller and safe to show; values never are.
        var username = options.KeyValueUsername is { Length: > 0 } fixedName
            ? fixedName
            : StringAt(secret, options.KeyValueUsernameKey) ?? throw new VaultCredentialException($"The KV v2 secret at {path} has no text value under the user name key '{options.KeyValueUsernameKey}'.");
        var password = StringAt(secret, options.KeyValuePasswordKey)
            ?? throw new VaultCredentialException($"The KV v2 secret at {path} has no text value under the password key '{options.KeyValuePasswordKey}'.");
        return new VaultSecret(username, password, null, false, TimeSpan.Zero);
    }

    private static string? StringAt(JsonElement secret, string key) =>
        secret.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    public async Task<TimeSpan> RenewLeaseAsync(string token, string leaseId, TimeSpan increment, CancellationToken cancellationToken)
    {
        using var body = JsonContent.Create(new LeaseRequest(leaseId, (long)increment.TotalSeconds), VaultJsonContext.Default.LeaseRequest);
        var answer = await SendAsync(HttpMethod.Put, "sys/leases/renew", token, body, VaultJsonContext.Default.VaultResponseJsonElement, "lease renewal", cancellationToken).ConfigureAwait(false);
        return TimeSpan.FromSeconds(answer.LeaseDuration);
    }

    public async Task RevokeLeaseAsync(string token, string leaseId, CancellationToken cancellationToken)
    {
        using var body = JsonContent.Create(new LeaseRequest(leaseId, null), VaultJsonContext.Default.LeaseRequest);
        using var response = await SendRawAsync(HttpMethod.Put, "sys/leases/revoke", token, body, "lease revocation", cancellationToken).ConfigureAwait(false);
    }

    private static TimeSpan? Seconds(long seconds) => seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;

    private static string Segments(string path) =>
        string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    private static async Task<string> ReadFileAsync(string path, string what, CancellationToken cancellationToken)
    {
        try
        {
            var value = (await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)).Trim();
            return value.Length > 0 ? value : throw new VaultCredentialException($"The {what} {path} is empty.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new VaultCredentialException($"The {what} {path} cannot be read ({exception.GetType().Name}).", exception);
        }
    }

    private async Task<(string Token, bool Renewable, TimeSpan? Ttl)> LoginWithAsync(HttpContent body, string step, CancellationToken cancellationToken)
    {
        using (body)
        {
            var path = $"auth/{Segments(options.EffectiveAuthMount)}/login";
            var answer = await SendAsync(HttpMethod.Post, path, null, body, VaultJsonContext.Default.VaultResponseJsonElement, step, cancellationToken).ConfigureAwait(false);
            return answer.Auth is { ClientToken: { Length: > 0 } token } auth
                ? (token, auth.Renewable, Seconds(auth.LeaseDuration))
                : throw new VaultCredentialException($"The vault answered the {step} without a token.");
        }
    }

    private async Task<VaultResponse<TData>> SendAsync<TData>(
        HttpMethod method,
        string path,
        string? token,
        HttpContent? content,
        JsonTypeInfo<VaultResponse<TData>> typeInfo,
        string step,
        CancellationToken cancellationToken)
    {
        using var response = await SendRawAsync(method, path, token, content, step, cancellationToken).ConfigureAwait(false);
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                return await JsonSerializer.DeserializeAsync(stream, typeInfo, cancellationToken).ConfigureAwait(false)
                    ?? throw new VaultCredentialException($"The vault answered the {step} with an empty body.");
            }
        }
        catch (JsonException)
        {
            // The body is never echoed: it could hold a password.
            throw new VaultCredentialException($"The vault answered the {step} with a body that is not the expected JSON.");
        }
    }

    private async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string path, string? token, HttpContent? content, string step, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(root, path)) { Content = content };
        if (token is not null)
        {
            request.Headers.Add("X-Vault-Token", token);
        }

        if (!string.IsNullOrWhiteSpace(options.Namespace))
        {
            request.Headers.Add("X-Vault-Namespace", options.Namespace);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException exception)
        {
            throw new VaultCredentialException($"The {step} could not reach the vault at {root.GetLeftPart(UriPartial.Authority)}: connection failed ({exception.HttpRequestError}).", exception);
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new VaultCredentialException($"The {step} at {root.GetLeftPart(UriPartial.Authority)} timed out.", exception);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var detail = await ErrorsAsync(response, cancellationToken).ConfigureAwait(false);
            var meaning = response.StatusCode switch
            {
                HttpStatusCode.ServiceUnavailable => " (sealed or in standby)",
                HttpStatusCode.Forbidden => " (permission denied or the token is no longer valid)",
                _ => string.Empty,
            };
            throw new VaultCredentialException($"The vault refused the {step} at {path}: HTTP {status}{meaning}{detail}.", status);
        }
    }

    private static async Task<string> ErrorsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var errors = await response.Content.ReadFromJsonAsync(VaultJsonContext.Default.VaultErrors, cancellationToken).ConfigureAwait(false);
            if (errors?.Errors is not { Count: > 0 } list)
            {
                return string.Empty;
            }

            var text = string.Join("; ", list);
            return ": " + (text.Length > MaxErrorLength ? text[..MaxErrorLength] + "..." : text);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or HttpRequestException)
        {
            return string.Empty;
        }
    }
}
