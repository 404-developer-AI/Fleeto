using System.Globalization;
using System.Text;
using Fleeto.Core.Domain;

namespace Fleeto.Infrastructure.Notifications;

/// <summary>
/// Lines of a message about more than one thing (0.9.1). Names come from endpoints and users: one is always one line, so it never looks
/// like a line Fleeto wrote, and a message that is too long loses whole lines from its end, which are counted, never the count itself.
/// </summary>
public static class MessageLines
{
    /// <summary>The most characters of the text of a chat message. Slack refuses a text of more than 3,000.</summary>
    public const int MaxText = 2000;

    /// <summary>The most characters of one line, so a long name never takes the room of the others.</summary>
    public const int MaxLine = 200;

    /// <summary>The most characters of a name in a line.</summary>
    public const int MaxName = 60;

    /// <summary>
    /// The value on one line: line breaks and other control characters become a space, characters that change the direction of text or are not
    /// shown go away, and what is longer than <paramref name="max"/> ends in "…".
    /// </summary>
    public static string OneLine(string? value, int max = int.MaxValue)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            switch (Rune.GetUnicodeCategory(rune))
            {
                case UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator:
                    if (builder.Length > 0 && builder[^1] != ' ')
                    {
                        builder.Append(' ');
                    }

                    break;
                case UnicodeCategory.Format:
                    break;
                default:
                    builder.Append(rune.ToString());
                    break;
            }
        }

        var line = builder.ToString().Trim();
        return line.Length <= max ? line : SafeText.Cut(line, max - 1).TrimEnd() + "…";
    }

    /// <summary>
    /// The lines that fit in <see cref="MaxText"/>, most important first, each cut at <see cref="MaxLine"/>, and what
    /// <paramref name="rest"/> says about the number of the <paramref name="total"/> that is not in it.
    /// </summary>
    public static string Join(IReadOnlyList<string> lines, int total, string separator, Func<int, string> rest)
    {
        var text = new StringBuilder();
        var shown = 0;
        var reserved = separator.Length + rest(total).Length;
        foreach (var line in lines.Select(l => OneLine(l, MaxLine)))
        {
            var needed = (shown == 0 ? 0 : separator.Length) + line.Length;
            var last = shown + 1 == total;
            if (text.Length + needed + (last ? 0 : reserved) > MaxText)
            {
                break;
            }

            text.Append(shown == 0 ? string.Empty : separator).Append(line);
            shown++;
        }

        if (shown < total)
        {
            text.Append(shown == 0 ? string.Empty : separator).Append(rest(total - shown));
        }

        return text.ToString();
    }
}
