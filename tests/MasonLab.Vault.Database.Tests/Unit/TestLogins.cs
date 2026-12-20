using MasonLab.Vault.Database.Domain;

namespace MasonLab.Vault.Database.Tests.Unit;

internal static class TestLogins
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    public static DatabaseCredentials Static(string user, string password) =>
        new(VaultRoleKind.Static, user, password, null, false, TimeSpan.FromHours(1), Now, Now.AddMinutes(1), Now.AddHours(1));
}
