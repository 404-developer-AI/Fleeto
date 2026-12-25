using System.Text;
using Npgsql;

namespace Fleeto.Workers.Common;

/// <summary>
/// Saves the work of many endpoints together, as long as every row can be stored. When the database refuses a value of one of them, the
/// batch is split until only that one is left out: a row of one endpoint never holds back the others, of other clients too.
/// <para>
/// Any other failure (the database is down, a conflict with another writer) is thrown as before, so the loop backs off and nothing is
/// given up that a later pass can still save.
/// </para>
/// </summary>
internal static class IsolatedBatch
{
    /// <summary>
    /// Runs <paramref name="save"/> for all items, and in halves when a value was refused. Every call of <paramref name="save"/> uses a
    /// context of its own and saves its items completely or not at all. <paramref name="refused"/> gets the item that cannot be stored.
    /// </summary>
    public static async Task RunAsync<T>(IReadOnlyList<T> items, Func<IReadOnlyList<T>, Task> save, Func<T, Exception, Task> refused)
    {
        if (items.Count == 0)
        {
            return;
        }

        try
        {
            await save(items);
            return;
        }
        catch (Exception ex) when (IsRefusedValue(ex))
        {
            if (items.Count == 1)
            {
                await refused(items[0], ex);
                return;
            }
        }

        var half = items.Count / 2;
        await RunAsync([.. items.Take(half)], save, refused);
        await RunAsync([.. items.Skip(half)], save, refused);
    }

    /// <summary>
    /// True when a value cannot be stored whatever is tried again: text that is no valid Unicode, or a data exception of PostgreSQL
    /// (class 22: an invalid byte sequence, a value too long or out of range).
    /// </summary>
    public static bool IsRefusedValue(Exception? exception)
    {
        for (var ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (ex is EncoderFallbackException || ex is PostgresException { SqlState: ['2', '2', ..] })
            {
                return true;
            }
        }

        return false;
    }
}
