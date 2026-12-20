using System.Collections.Concurrent;
using System.Diagnostics;
using MasonLab.Vault.Database.Infrastructure;

namespace MasonLab.Vault.Database.Npgsql;

/// <summary>
/// Invalidates a provider's login when PostgreSQL rejects a password (SQLSTATE 28P01) on a physical open of a watched
/// Npgsql data source. Npgsql's connection-open span is the one failure signal every consumer of a data source passes
/// through, including EF Core and code that opens connections itself, so the next open reads a fresh login. One listener
/// serves the process; providers are held weakly, so a disposed one is not kept alive.
/// </summary>
internal static class RejectedLoginListener
{
    private const string NpgsqlSourceName = "Npgsql";
    private const string ConnectPrefix = "CONNECT ";
    private const string RejectedLoginState = "28P01";

    private static readonly ConcurrentDictionary<string, WeakReference<VaultDatabaseCredentialProvider>> Watched = new(StringComparer.Ordinal);
    private static readonly Lazy<ActivityListener> Listener = new(Start, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Invalidates <paramref name="provider"/>'s login on a rejected password on the data source with this name.</summary>
    public static void Watch(string dataSourceName, VaultDatabaseCredentialProvider provider)
    {
        Watched[dataSourceName] = new WeakReference<VaultDatabaseCredentialProvider>(provider);
        _ = Listener.Value;
    }

    private static ActivityListener Start()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NpgsqlSourceName,
            // Npgsql tags the span only when all data is requested; other spans keep whatever the app's tracer chose.
            Sample = (ref ActivityCreationOptions<ActivityContext> creation) => creation.Name.StartsWith(ConnectPrefix, StringComparison.Ordinal)
                ? ActivitySamplingResult.AllData
                : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (activity.OperationName.StartsWith(ConnectPrefix, StringComparison.Ordinal)
                    && activity.GetTagItem("db.response.status_code") as string == RejectedLoginState
                    && activity.GetTagItem("db.npgsql.data_source") is string name
                    && Watched.TryGetValue(name, out var weak)
                    && weak.TryGetTarget(out var provider))
                {
                    provider.Invalidate();
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }
}
