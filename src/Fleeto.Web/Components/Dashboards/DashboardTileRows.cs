using Fleeto.Core.Dashboards;

namespace Fleeto.Web.Components.Dashboards;

/// <summary>
/// How many rows a list tile reads: what fits its height, so a taller tile shows more without a read of everything. The lists of endpoints
/// in a state (offline, agent out of date) read up to <see cref="Max"/> and scroll: a counter tile shows how many there are, and a list that
/// silently stops earlier contradicts it.
/// </summary>
public static class DashboardTileRows
{
    public const int Max = 50;

    public static int For(DashboardTile tile) => tile.Type is DashboardTiles.OfflineList or DashboardTiles.OutOfDateList
        ? Max
        : Math.Clamp(tile.H * 2 - 1, 3, Max);
}
