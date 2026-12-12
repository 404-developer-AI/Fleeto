using Bunit;
using Fleeto.Web.Components.Dialogs;
using Fleeto.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;

namespace Fleeto.Web.Tests;

/// <summary>The dialog Move to another client (0.9.0): nothing to confirm before a site is chosen, and the notes stay behind unless asked.</summary>
public class MoveToClientDialogTests
{
    [Fact]
    public async Task A_client_with_one_site_is_ready_to_move_and_notes_are_not_moved_by_default()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        context.Render<MudPopoverProvider>();
        var provider = context.Render<MudDialogProvider>();
        var site = new SiteOption(Guid.NewGuid(), "Main");
        var target = new MoveTargetClient(Guid.NewGuid(), "BETA", "Beta", [site]);
        MoveToClientChoice? chosen = null;
        var parameters = new DialogParameters<MoveToClientDialog>
        {
            { d => d.Options, new MoveToClientOptions(Guid.NewGuid(), "SRV-01", "ACME", "Acme", 2, [target]) },
            { d => d.OnSubmit, choice => { chosen = choice; return Task.FromResult(true); } }
        };
        await provider.InvokeAsync(() => context.Services.GetRequiredService<IDialogService>().ShowAsync<MoveToClientDialog>(null, parameters));

        Assert.Contains("SRV-01", provider.Markup);
        Assert.Contains("2 notes", provider.Markup);
        IRenderedComponent<MudButton> Move() => provider.FindComponents<MudButton>().Single(b => b.Markup.Contains("Move endpoint", StringComparison.Ordinal));
        Assert.True(Move().Instance.Disabled);

        var clients = provider.FindComponent<MudAutocomplete<MoveTargetClient>>();
        await provider.InvokeAsync(() => clients.Instance.ValueChanged.InvokeAsync(target));
        Assert.False(Move().Instance.Disabled);
        await Move().Find("button").ClickAsync(new());
        Assert.Equal(new MoveToClientChoice(site.Id, false), chosen);
    }
}
