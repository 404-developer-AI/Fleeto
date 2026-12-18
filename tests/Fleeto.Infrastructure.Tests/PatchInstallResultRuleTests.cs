using Fleeto.Core.Domain;
using Fleeto.Core.Entities;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// How an installation by Fleeto that failed on an endpoint is told (decided 2026-11-30): "Partly installed" when some of its updates were
/// installed, derived from the history and never stored, and a message that counts the updates that failed.
/// </summary>
public sealed class PatchInstallResultRuleTests
{
    [Fact]
    public void A_failed_installation_by_Fleeto_with_an_installed_update_is_partly_installed()
    {
        Assert.True(PatchRules.IsPartlyInstalled(PatchEngine.Fleeto, PatchDeploymentTargetState.Failed, ["Succeeded", "Failed"]));
        Assert.False(PatchRules.IsPartlyInstalled(PatchEngine.Fleeto, PatchDeploymentTargetState.Failed, ["Failed", "Held"]));
        Assert.False(PatchRules.IsPartlyInstalled(PatchEngine.Fleeto, PatchDeploymentTargetState.Failed, []));
        Assert.False(PatchRules.IsPartlyInstalled(PatchEngine.Fleeto, PatchDeploymentTargetState.Succeeded, ["Succeeded"]));
        Assert.False(PatchRules.IsPartlyInstalled(PatchEngine.Fleeto, PatchDeploymentTargetState.Unknown, ["Succeeded"]));
    }

    [Fact]
    public void The_history_of_Action1_never_makes_a_deployment_partly_installed()
    {
        Assert.False(PatchRules.IsPartlyInstalled(PatchEngine.Action1, PatchDeploymentTargetState.Failed, ["Succeeded", "Success"]));
    }

    [Fact]
    public void The_message_counts_the_failed_updates_and_falls_back_to_the_error_of_the_job()
    {
        PatchRules.InstallLine Line(string status) => new(status, "id", "title");

        Assert.Equal("4 of 22 updates could not be installed. The output of the job says why.",
            PatchRules.FailureMessage([.. Enumerable.Repeat(Line("installed"), 18), .. Enumerable.Repeat(Line("failed"), 4)], null));
        Assert.Equal("1 of 2 updates could not be installed. The disk is full (0x80070070).",
            PatchRules.FailureMessage([Line("installed"), Line("failed")], "The disk is full (0x80070070)."));
        Assert.Equal("1 of 1 update could not be installed. The output of the job says why.", PatchRules.FailureMessage([Line("failed")], null));
        Assert.Equal("The installation timed out.", PatchRules.FailureMessage([Line("installed")], "The installation timed out."));
        Assert.Equal("An update could not be installed. The output of the job says why.", PatchRules.FailureMessage([], null));
    }
}
