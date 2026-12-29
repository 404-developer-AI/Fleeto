using Fleeto.Core.Domain;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Integrations.Action1;

namespace Fleeto.Infrastructure.Integrations;

/// <summary>
/// The list of tenants of an external product as Fleeto keeps it (0.9.1). It comes from outside, so one odd entry must not fail everything
/// that is stored with it: an id that cannot be stored or that was named before is left out, and a name is cut to what fits.
/// </summary>
public static class ExternalTenants
{
    public const int MaxNameLength = 200;

    public static List<ExternalTenant> Clean(IEnumerable<ExternalTenant> tenants)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. tenants.Where(t => Action1AutomationInfo.IsId(t.Id) && seen.Add(t.Id)).Select(t => t with { Name = SafeText.Cut(t.Name ?? string.Empty, MaxNameLength) })];
    }
}
