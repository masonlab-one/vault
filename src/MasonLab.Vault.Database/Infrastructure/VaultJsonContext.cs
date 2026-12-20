using System.Text.Json;
using System.Text.Json.Serialization;

namespace MasonLab.Vault.Database.Infrastructure;

/// <summary>Source-generated JSON for the vault API (snake_case names, nulls left out).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(VaultResponse<CredentialData>))]
[JsonSerializable(typeof(VaultResponse<TokenLookupData>))]
[JsonSerializable(typeof(VaultResponse<JsonElement>))]
[JsonSerializable(typeof(AppRoleLogin))]
[JsonSerializable(typeof(KubernetesLogin))]
[JsonSerializable(typeof(LeaseRequest))]
[JsonSerializable(typeof(VaultErrors))]
internal sealed partial class VaultJsonContext : JsonSerializerContext;
