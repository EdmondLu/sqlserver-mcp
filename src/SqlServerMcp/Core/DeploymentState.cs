namespace SqlServerMcp.Core;

internal static class DeploymentState
{
    internal static string Aggregate(IEnumerable<string> states)
    {
        var values = states.Where(state => !string.IsNullOrWhiteSpace(state)).ToArray();
        if (values.Length == 0)
        {
            return "inconclusive";
        }

        if (values.Any(state => state.Equals("inconclusive", StringComparison.OrdinalIgnoreCase)))
        {
            return "inconclusive";
        }

        if (values.Any(state => state.Equals("definition_mismatch", StringComparison.OrdinalIgnoreCase)))
        {
            return "definition_mismatch";
        }

        if (values.All(state => state is "deployed" or "equivalent"))
        {
            return "deployed";
        }

        if (values.All(state => state.Equals("not_deployed", StringComparison.OrdinalIgnoreCase)))
        {
            return "not_deployed";
        }

        return "partially_deployed";
    }
}
