using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using MongoDB.Bson;
using MongoDB.EntityFrameworkCore.Extensions;

namespace MasonLab.Vault.Database.MongoDB.EntityFrameworkCore.Tests;

public sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options)
{
    public DbSet<Probe> Probes => Set<Probe>();

    /// <summary>The client the MongoDB provider was given for this context.</summary>
    public global::MongoDB.Driver.IMongoClient? Client =>
        this.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptions>().FindExtension<MongoOptionsExtension>()?.MongoClient;

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Probe>().ToCollection("efprobes");

    public sealed class Probe
    {
        public ObjectId Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }
}
