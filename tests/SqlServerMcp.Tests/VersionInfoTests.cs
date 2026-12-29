using SqlServerMcp.Features.Diagnostics;

namespace SqlServerMcp.Tests;

public sealed class VersionInfoTests
{
    [Fact]
    public void GetServerVersion_ReturnsAssemblyVersion()
    {
        var expected = typeof(HealthCheckService).Assembly.GetName().Version?.ToString();

        Assert.NotNull(expected);
        Assert.Equal(expected, HealthCheckService.GetServerVersion());
        Assert.Equal("4.0.0.0", expected);
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", HealthCheckService.GetServerVersion());
    }
}
