using Fleeto.Core.Domain;

namespace Fleeto.Gateway.Data;

/// <summary>
/// Makes agent-supplied text safe to store: PostgreSQL text and jsonb reject NUL characters, and every column has a
/// length limit. Agents are authenticated but not trusted with the database schema.
/// </summary>
internal static class DbText
{
    public static string Clean(string? value, int maxLength) => string.IsNullOrEmpty(value) ? string.Empty : SafeText.Cut(value, maxLength);

    public static int ClampToInt(ulong value) => value > int.MaxValue ? int.MaxValue : (int)value;

    public static long ClampToLong(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;
}
