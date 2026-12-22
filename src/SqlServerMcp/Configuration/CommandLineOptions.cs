namespace SqlServerMcp.Configuration;

public static class CommandLineOptions
{
    public static IEnumerable<string> GetReadOnlyConfigPaths(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].Equals("--read-only-config", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException("--read-only-config requires a file path.");
            }

            yield return Path.GetFullPath(args[i]);
        }
    }

    public static string GetConfigPath(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--config", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return Path.GetFullPath(args[i + 1]);
            }
        }

        return Path.Combine(AppContext.BaseDirectory, "sqlserver_mcp.json");
    }
}
