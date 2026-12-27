namespace SqlServerMcp.Configuration;

public static class CommandLineOptions
{
    public static string GetConfigPath(string[] args) => GetConfigPath(args, out _);

    internal static string GetConfigPath(string[] args, out string[] command)
    {
        command = WithoutConfig(args, out var path)
            ?? throw V4Config.Invalid("Use --config once with a non-empty file path.");
        return path is null ? Path.Combine(AppContext.BaseDirectory, "sqlserver_mcp.json") : Path.GetFullPath(path);
    }

    // Null means malformed options. An empty command selects stdio.
    internal static string[]? WithoutConfig(string[] args, out string? path)
    {
        path = null;
        var index = Array.FindIndex(args, arg => arg.Equals("--config", StringComparison.OrdinalIgnoreCase));
        if (index < 0) return args;
        if (index + 1 >= args.Length || !IsValue(args[index + 1]) ||
            args.Skip(index + 2).Contains("--config", StringComparer.OrdinalIgnoreCase))
            return null;

        path = args[index + 1];
        return [.. args[..index], .. args[(index + 2)..]];
    }

    internal static bool IsValue(string value) =>
        !string.IsNullOrWhiteSpace(value) && !value.StartsWith("--", StringComparison.Ordinal) &&
        !value.Any(char.IsControl);
}
