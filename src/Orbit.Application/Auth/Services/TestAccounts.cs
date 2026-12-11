namespace Orbit.Application.Auth.Services;

/// <summary>
/// Reads the <c>TEST_ACCOUNTS</c> value: comma-separated <c>email:code</c> entries, each with an optional
/// <c>:pro</c> mark that gives the account lifetime Pro at sign-in. Only Development and Staging read the
/// value. Production startup refuses it. Apple asks for a demo account with full access to the paid features:
/// https://developer.apple.com/app-store/review/guidelines/#2.1
/// </summary>
public static class TestAccounts
{
    private const string ProMark = "pro";

    public static string? CodeFor(string email) => Find(email)?.Code;

    public static bool IsPro(string email) => Find(email)?.Pro == true;

    private static Entry? Find(string email)
    {
        var environmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        if (!string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(environmentName, "Staging", StringComparison.OrdinalIgnoreCase))
            return null;

        var wanted = email.Trim();
        foreach (var raw in (Environment.GetEnvironmentVariable("TEST_ACCOUNTS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = raw.Split(':', 3);
            if (parts.Length < 2 || !string.Equals(parts[0].Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                continue;
            var code = parts[1].Trim();
            if (code.Length != 6 || !code.All(char.IsAsciiDigit))
                continue;
            var pro = parts.Length == 3 && string.Equals(parts[2].Trim(), ProMark, StringComparison.OrdinalIgnoreCase);
            return new Entry(code, pro);
        }
        return null;
    }

    private sealed record Entry(string Code, bool Pro);
}
