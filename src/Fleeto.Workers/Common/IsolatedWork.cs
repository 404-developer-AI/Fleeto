using System.Data.Common;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Fleeto.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.Common;

/// <summary>
/// For a loop that handles the tasks or policies of all clients one after another with one context: an item whose own data makes the work
/// fail is left out, and the others go on. A database that is down still ends the pass, so the loop backs off.
/// </summary>
internal static class IsolatedWork
{
    /// <summary>True when the failure comes from the item itself: anything but a stop of the workers or a failure to reach the database.</summary>
    public static bool IsFaultOfItem(Exception exception)
    {
        if (IsolatedBatch.IsRefusedValue(exception))
        {
            return true;
        }

        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is OperationCanceledException or DbException or SocketException or IOException or (TimeoutException and not RegexMatchTimeoutException))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Forgets what the failed item changed, so it is not saved with the next one.</summary>
    public static void DropChanges(FleetoDbContext db)
    {
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).ToList())
        {
            entry.State = EntityState.Detached;
        }
    }
}
