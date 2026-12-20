using System.Text.RegularExpressions;
using Fleeto.Infrastructure.Settings;
using Fleeto.Infrastructure.StatusPages;
using Fleeto.StatusPages;

namespace Fleeto.Infrastructure.Tests;

/// <summary>What instance health says about the status host (0.9.0).</summary>
public class StatusHostHealthTests
{
    [Fact]
    public void The_version_Fleeto_offers_is_the_one_of_the_status_host_in_this_repository()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Fleeto.slnx")))
        {
            root = root.Parent!;
        }

        var project = File.ReadAllText(Path.Combine(root.FullName, "src", "Fleeto.StatusHost", "Fleeto.StatusHost.csproj"));
        Assert.Equal(StatusProtocol.HostVersion, Regex.Match(project, "<Version>(.+)</Version>").Groups[1].Value);
    }

    [Theory]
    [InlineData("0.0.9", true)]
    [InlineData(StatusProtocol.HostVersion + "-alpha.1", true)]
    [InlineData(StatusProtocol.HostVersion, false)]
    [InlineData("99.0.0", false)]
    [InlineData("<b>newest</b>", false)]
    [InlineData(null, false)]
    public void An_older_status_host_is_reported(string? version, bool outdated) =>
        Assert.Equal(outdated, StatusHostHealth.IsOutdated(new StatusHostState { Version = version }));
}
