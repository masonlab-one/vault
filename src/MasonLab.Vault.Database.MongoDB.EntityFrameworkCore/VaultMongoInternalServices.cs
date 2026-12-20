using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;

namespace MasonLab.Vault.Database.MongoDB.EntityFrameworkCore;

/// <summary>
/// One EF Core internal service provider per <see cref="VaultMongoClient"/>. The MongoDB provider compares the client by
/// reference when EF Core decides whether two contexts can share an internal service provider, so without this every
/// rotation would build (and cache for the life of the process) a new one, and the twenty-first would fail with
/// <c>ManyServiceProvidersCreatedWarning</c>. The provider reads the client from each context's own options, so sharing
/// one is safe. Held weakly: it goes with its holder.
/// </summary>
internal static class VaultMongoInternalServices
{
    private static readonly ConditionalWeakTable<VaultMongoClient, IServiceProvider> Providers = [];

    public static IServiceProvider For(VaultMongoClient client) =>
        Providers.GetValue(client, static _ => new ServiceCollection().AddEntityFrameworkMongoDB().BuildServiceProvider());
}
