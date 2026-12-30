using Fleeto.Core.Domain;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using MudBlazor;

namespace Fleeto.Web.Components.Dialogs;

/// <summary>
/// Opens <see cref="FollowTemplateDialog"/> for one client (0.9.0), from the client workspace and from Settings, Client templates, so both
/// ask and run it the same way.
/// </summary>
public static class FollowTemplateFlow
{
    /// <summary>Which users are offered Follow client template: the permissions <see cref="ClientService.FollowTemplateAsync"/> needs.</summary>
    public static bool MayOffer(Func<string, bool> can) =>
        can(Permissions.ClientsEdit) && can(Permissions.LinksEdit) && can(Permissions.ClientTemplatesView);

    /// <summary>True when the client now follows a client template.</summary>
    /// <param name="run">The page's way to run a service call and show its result (<c>FleetoPageBase.RunAsync</c>).</param>
    public static async Task<bool> ShowAsync(IDialogService dialogs, Func<Task<Caller>> caller, ClientService clients, IReadOnlyList<ClientTemplateListItem> templates,
        ClientOption client, Func<Func<Caller, Task<ServiceResult>>, string, Task<bool>> run)
    {
        if (templates.Count == 0)
        {
            return false;
        }

        var parameters = new DialogParameters<FollowTemplateDialog>
        {
            { d => d.ClientCode, client.Code },
            { d => d.Templates, templates },
            {
                d => d.LoadPreview, async templateId =>
                {
                    var result = await clients.PreviewFollowTemplateAsync(await caller(), client.Id, templateId);
                    return result.Success ? (result.Value, null) : (null, result.Problem);
                }
            },
            {
                d => d.OnSubmit, (preview, replace) => run(c => clients.FollowTemplateAsync(c, client.Id, preview.TemplateId, replace, preview.Fingerprint),
                    $"Client {client.Code} now follows the client template.")
            }
        };
        var dialog = await dialogs.ShowAsync<FollowTemplateDialog>(null, parameters, new DialogOptions { MaxWidth = MaxWidth.Medium, FullWidth = true });
        var result = await dialog.Result;
        return result is { Canceled: false };
    }
}
