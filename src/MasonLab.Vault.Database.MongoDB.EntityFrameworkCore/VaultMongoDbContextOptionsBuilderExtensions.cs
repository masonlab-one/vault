using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace MasonLab.Vault.Database.MongoDB.EntityFrameworkCore;

/// <summary>Points the MongoDB EF Core provider at the vault's current login.</summary>
public static class VaultMongoDbContextOptionsBuilderExtensions
{
    /// <summary>
    /// Configures the MongoDB EF Core provider with <paramref name="client"/>'s current <c>MongoClient</c>, read now. A
    /// context keeps the client it was built with, so build options per context: with dependency injection, use
    /// <c>AddDbContext&lt;TContext&gt;((sp, o) =&gt; o.UseVaultMongoDB(sp.GetRequiredService&lt;VaultMongoClient&gt;(), "app"))</c>
    /// (options are built per scope) or <c>AddDbContextFactory</c> with <c>ServiceLifetime.Scoped</c>.
    /// The MongoDB provider builds a new EF Core internal service provider for every new client, so this method also sets
    /// one internal service provider per <see cref="VaultMongoClient"/> (unless the builder already has one, set with
    /// <c>UseInternalServiceProvider</c>): a rotation then costs no new model or query cache. Contexts sharing a holder
    /// must agree on the options EF Core keeps per internal service provider, such as <c>EnableSensitiveDataLogging</c>,
    /// and cannot use <c>ReplaceService</c>; build your own internal provider with <c>AddEntityFrameworkMongoDB()</c> and
    /// pass it with <c>UseInternalServiceProvider</c> for that. Further MongoDB provider options go through
    /// <c>new MongoDbContextOptionsBuilder(builder)</c>.
    /// </summary>
    /// <param name="builder">The options builder.</param>
    /// <param name="client">The holder of the current login's client.</param>
    /// <param name="databaseName">The database the context reads and writes.</param>
    /// <returns>The builder.</returns>
    public static DbContextOptionsBuilder UseVaultMongoDB(this DbContextOptionsBuilder builder, VaultMongoClient client, string databaseName)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        if (builder.Options.FindExtension<CoreOptionsExtension>()?.InternalServiceProvider is null)
        {
            builder.UseInternalServiceProvider(VaultMongoInternalServices.For(client));
        }

        return builder.UseMongoDB(client.Current, databaseName);
    }

    /// <summary>
    /// Configures the MongoDB EF Core provider with <paramref name="client"/>'s current <c>MongoClient</c>, read now; see
    /// <see cref="UseVaultMongoDB(DbContextOptionsBuilder, VaultMongoClient, string)"/>.
    /// </summary>
    /// <typeparam name="TContext">The context type.</typeparam>
    /// <param name="builder">The options builder.</param>
    /// <param name="client">The holder of the current login's client.</param>
    /// <param name="databaseName">The database the context reads and writes.</param>
    /// <returns>The builder.</returns>
    public static DbContextOptionsBuilder<TContext> UseVaultMongoDB<TContext>(this DbContextOptionsBuilder<TContext> builder, VaultMongoClient client, string databaseName)
        where TContext : DbContext =>
        (DbContextOptionsBuilder<TContext>)UseVaultMongoDB((DbContextOptionsBuilder)builder, client, databaseName);
}
