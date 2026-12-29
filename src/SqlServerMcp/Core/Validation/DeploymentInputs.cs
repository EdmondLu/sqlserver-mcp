namespace SqlServerMcp.Core.Validation;

public sealed record DeploymentModuleInput(
    string Name,
    string FilePath,
    string Schema = "dbo");

public sealed record DeploymentTableInput(
    string Name,
    string FilePath,
    string Schema = "dbo",
    bool IncludeDescriptions = false);

public sealed record DeploymentConfigPatchInput(string FilePath, string? Profile = null);
