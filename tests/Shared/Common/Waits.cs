namespace MasonLab.Vault.Database.Testing;

public static class Waits
{
    public static Task ForAsync(Func<bool> condition) => ForAsync(() => Task.FromResult(condition()), TimeSpan.FromSeconds(5));

    public static async Task ForAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < until, "The condition did not hold in time.");
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}
