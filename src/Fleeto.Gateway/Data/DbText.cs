using Fleeto.Core.Domain;
using Fleeto.Infrastructure.Security;

namespace Fleeto.Gateway.Data;

/// <summary>
/// Makes agent-supplied text safe to store: PostgreSQL text and jsonb reject NUL characters, and every column has a
/// length limit. Agents are authenticated but not trusted with the database schema.
/// </summary>
internal static class DbText
{
    public static string Clean(string? value, int maxLength) => string.IsNullOrEmpty(value) ? string.Empty : SafeText.Cut(value, maxLength);

    /// <summary>
    /// A name of the endpoint or of what a check looks at, as enrollment cleans it: one line of printable characters. It becomes part of
    /// alert titles and of messages about more than one client, where a line break would let it look like a line of Fleeto.
    /// </summary>
    public static string Name(string? value, int maxLength) => InputText.Clean(value, maxLength);

    public static int ClampToInt(ulong value) => value > int.MaxValue ? int.MaxValue : (int)value;

    public static long ClampToLong(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;
}
