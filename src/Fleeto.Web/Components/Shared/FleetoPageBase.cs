using Fleeto.Core.Performance;
using Fleeto.Infrastructure.Performance;
using Fleeto.Web.Performance;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.AspNetCore.Components;
using MudBlazor;

namespace Fleeto.Web.Components.Shared;

/// <summary>
/// Base for interactive pages: resolves the <see cref="Security.Caller"/>, runs service calls with one consistent snackbar
/// and error handling (cause and next step; exceptions are logged, never shown), and re-renders when the browser time
/// zone becomes known. Every load is measured by the performance monitor (0.7.0) as an interaction of the page's route template.
/// </summary>
public abstract class FleetoPageBase : ComponentBase, IDisposable
{
    [Inject] protected CurrentUser CurrentUser { get; set; } = default!;
    [Inject] protected ISnackbar Snackbar { get; set; } = default!;
    [Inject] protected TimeDisplay Time { get; set; } = default!;
    [Inject] protected NavigationManager Navigation { get; set; } = default!;
    [Inject] private ILoggerFactory LoggerFactory { get; set; } = default!;
    [Inject] private PerfRecorder PerfRecorder { get; set; } = default!;
    [Inject] private PageRoutes PageRoutes { get; set; } = default!;

    protected Caller? Caller { get; private set; }

    /// <summary>True when loading the page data failed; the page shows a calm error with the next step.</summary>
    protected bool LoadFailed { get; private set; }

    protected bool Loading { get; set; } = true;

    /// <summary>The caller holds the permission (0.6.0). Hides what the services refuse anyway.</summary>
    protected bool Can(string permission) => Caller?.Has(permission) == true;

    private ILogger Logger => LoggerFactory.CreateLogger(GetType());

    protected override void OnInitialized()
    {
        // Idempotent: a page that calls this twice must still be unsubscribed by the one call in Dispose (0.6.0).
        Time.ZoneChanged -= OnZoneChanged;
        Time.ZoneChanged += OnZoneChanged;
    }

    /// <summary>
    /// The caller with the rights it has now, for every read and every change: a page that stays open never goes on with the roles and
    /// groups the user had when it opened. Resolved again after a few seconds (<see cref="CurrentUser"/>); nobody when that fails.
    /// </summary>
    protected async Task<Caller> CurrentCallerAsync()
    {
        try
        {
            return Caller = await CurrentUser.GetAsync();
        }
        catch
        {
            Caller = null;
            throw;
        }
    }

    /// <summary>Resolves the caller and runs the page's load. Errors are logged and shown as a load failure.</summary>
    protected async Task LoadAsync(Func<Caller, Task> load)
    {
        var measured = PerfRecorder.Collects(PerfCollector.Interactions);
        var route = measured ? PageRoutes.Of(GetType(), Navigation.Uri) : string.Empty;
        var scope = measured ? PerfContext.Begin(PerfCircuitHandler.SourceOf(route)) : null;
        try
        {
            await load(await CurrentCallerAsync());
            LoadFailed = false;
        }
        catch (AccessDeniedException)
        {
            Navigation.NavigateTo("/access-denied");
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Loading {Page} failed", GetType().Name);
            LoadFailed = true;
        }
        finally
        {
            Loading = false;
            if (scope is not null)
            {
                PerfRecorder.Complete(PerfCollector.Interactions, PerfKind.Interaction, route, "load", scope, LoadFailed);
            }
        }
    }

    /// <summary>
    /// Runs a mutating service call. Shows <paramref name="successMessage"/> on success, the service's problem text on refusal,
    /// and the generic message when an exception occurs. Returns true on success.
    /// </summary>
    protected async Task<bool> RunAsync(Func<Caller, Task<ServiceResult>> action, string? successMessage)
    {
        try
        {
            var result = await action(await CurrentCallerAsync());
            if (result.Success)
            {
                if (successMessage is not null)
                {
                    Snackbar.Add(successMessage, Severity.Success);
                }

                return true;
            }

            Snackbar.Add(result.Problem ?? ServiceSupport.GenericProblem, Severity.Warning);
            return false;
        }
        catch (AccessDeniedException)
        {
            Snackbar.Add(ServiceResult.ForbiddenProblem, Severity.Warning);
            return false;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "An action on {Page} failed", GetType().Name);
            Snackbar.Add(ServiceSupport.GenericProblem, Severity.Error);
            return false;
        }
    }

    /// <summary>Runs a service call that returns a value, when only success matters.</summary>
    protected Task<bool> RunAsync<T>(Func<Caller, Task<ServiceResult<T>>> action, string? successMessage) =>
        RunAsync(async caller => (ServiceResult)await action(caller), successMessage);

    /// <summary>Like <see cref="RunAsync(Func{Caller, Task{ServiceResult}}, string?)"/> for calls that return a value.</summary>
    protected async Task<ServiceResult<T>?> RunForValueAsync<T>(Func<Caller, Task<ServiceResult<T>>> action, string? successMessage)
    {
        ServiceResult<T>? captured = null;
        var success = await RunAsync(async caller =>
        {
            captured = await action(caller);
            return (ServiceResult)captured;
        }, successMessage);
        return success ? captured : null;
    }

    private Func<Task>? _pendingCreate;
    private string? _pendingCreatePermission;

    /// <summary>
    /// Remembers that the page was opened with <c>?new=true</c> (the Create menu in the navigation), so its create dialog opens
    /// once the page has loaded, for a caller with <paramref name="permission"/>. Call from <c>OnParametersSet</c>.
    /// </summary>
    protected void OpenCreateFromQuery(bool requested, string permission, Func<Task> create)
    {
        if (requested)
        {
            _pendingCreate = create;
            _pendingCreatePermission = permission;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender) => await RunPendingCreateAsync();

    /// <summary>Opens a remembered create dialog after loading and removes <c>new</c> from the address.</summary>
    protected async Task RunPendingCreateAsync()
    {
        if (_pendingCreate is null || Loading || Caller is null)
        {
            return;
        }

        var create = _pendingCreate;
        _pendingCreate = null;
        Navigation.NavigateTo(Navigation.GetUriWithQueryParameter("new", (string?)null), new NavigationOptions { ReplaceHistoryEntry = true });
        if (_pendingCreatePermission is { } permission && Can(permission))
        {
            await create();
        }
    }

    private void OnZoneChanged() => InvokeAsync(StateHasChanged);

    /// <summary>
    /// Unsubscribes from the time zone. A page that also implements <see cref="IAsyncDisposable"/> gets only its DisposeAsync
    /// called by Blazor, so it must call this itself, in a finally block.
    /// </summary>
    public virtual void Dispose()
    {
        Time.ZoneChanged -= OnZoneChanged;
        GC.SuppressFinalize(this);
    }
}
