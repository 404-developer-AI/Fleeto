using System.Text;

namespace Fleeto.Core.Domain;

/// <summary>
/// Makes text fit a column and safe to store. PostgreSQL refuses a NUL character and half a surrogate pair, and one refused value fails
/// everything that is saved with it. Text of an endpoint can hold both: a NUL in the output of a job, and a character outside the basic
/// plane exactly where a plain <c>value[..max]</c> cuts. So every cut of text that is stored goes through here.
/// </summary>
public static class SafeText
{
    /// <summary>
    /// The value without NUL characters, at most <paramref name="max"/> UTF-16 units and never ending in half a character. Half a
    /// character that was already in it becomes the replacement character.
    /// </summary>
    public static string Cut(string value, int max)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(max);
        if (value.Contains('\0'))
        {
            value = value.Replace("\0", string.Empty, StringComparison.Ordinal);
        }

        if (value.Length > max)
        {
            value = value[..(max > 0 && char.IsHighSurrogate(value[max - 1]) && char.IsLowSurrogate(value[max]) ? max - 1 : max)];
        }

        return IsWellFormed(value) ? value : ReplaceHalves(value);
    }

    private static bool IsWellFormed(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (!char.IsSurrogate(value[i]))
            {
                continue;
            }

            if (i + 1 >= value.Length || !char.IsSurrogatePair(value[i], value[i + 1]))
            {
                return false;
            }

            i++;
        }

        return true;
    }

    private static string ReplaceHalves(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            builder.Append(rune.ToString());
        }

        return builder.ToString();
    }
}
