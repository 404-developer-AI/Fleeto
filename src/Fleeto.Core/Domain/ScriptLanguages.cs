using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Fleeto.Core.Entities;

namespace Fleeto.Core.Domain;

/// <summary>Script languages per platform, normalization and hashing (0.2.0).</summary>
public static class ScriptLanguages
{
    /// <summary>The endpoint platforms (OsPlatform) a language runs on.</summary>
    public static IReadOnlyList<string> Platforms(ScriptLanguage language) => language switch
    {
        ScriptLanguage.PowerShell or ScriptLanguage.Batch => ["windows"],
        _ => ["linux", "darwin"]
    };

    public static bool RunsOn(ScriptLanguage language, string? osPlatform) =>
        osPlatform is not null && Platforms(language).Contains(osPlatform, StringComparer.OrdinalIgnoreCase);

    public static string Label(ScriptLanguage language) => language switch
    {
        ScriptLanguage.PowerShell => "PowerShell",
        ScriptLanguage.Batch => "Batch",
        ScriptLanguage.Shell => "sh",
        _ => "bash"
    };

    public static string PlatformLabel(ScriptLanguage language) =>
        language is ScriptLanguage.PowerShell or ScriptLanguage.Batch ? "Windows" : "Linux";

    /// <summary>
    /// The body as stored and signed: Batch uses CRLF line endings (cmd.exe misreads labels otherwise), every other language LF.
    /// A trailing line break is kept as entered.
    /// </summary>
    public static string Normalize(ScriptLanguage language, string body)
    {
        var lf = WithoutByteOrderMark(body).Replace("\r\n", "\n").Replace('\r', '\n');
        return language == ScriptLanguage.Batch ? lf.Replace("\n", "\r\n") : lf;
    }

    public static string Sha256(string body) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    /// <summary>Returns a problem (cause and next step), or null when the body can be saved.</summary>
    public static string? Validate(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "Enter the script.";
        }

        if (body.Length > ScriptRules.MaxBodyLength || Encoding.UTF8.GetByteCount(body) > ScriptRules.MaxBodyLength)
        {
            return $"A script can be at most {ScriptRules.MaxBodyLength / 1024} KiB. Split it into smaller scripts.";
        }

        if (body.Contains('\0'))
        {
            return "The script contains a null character. Remove it and try again.";
        }

        // Somebody approves the script by reading it, so what it does must be what they see.
        var text = WithoutByteOrderMark(body);
        var line = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
            else if (text[i] != EmojiPresentation && HiddenAt(text, i) is { } hidden)
            {
                return $"Line {line} of the script contains a character that is not visible or changes the order in which text is shown ({hidden}). Remove it, or write it as an escape sequence of the script language.";
            }
        }

        return null;
    }

    /// <summary>
    /// The text with every character a reader cannot see, or that reorders what they see, written as its code point. For versions stored before
    /// <see cref="Validate"/> refused them. <paramref name="found"/> says whether there was one.
    /// </summary>
    public static string ShowHidden(string body, out bool found)
    {
        found = false;
        var shown = new StringBuilder(body.Length);
        for (var i = 0; i < body.Length; i++)
        {
            if (HiddenAt(body, i) is not { } hidden)
            {
                shown.Append(body[i]);
                continue;
            }

            found = true;
            shown.Append('\u27E6').Append(hidden).Append('\u27E7');
            if (char.IsHighSurrogate(body[i]) && i + 1 < body.Length && char.IsLowSurrogate(body[i + 1]))
            {
                i++;
            }
        }

        return shown.ToString();
    }

    /// <summary>A byte order mark at the start is a mark of the file the text came from, not part of the script.</summary>
    private static string WithoutByteOrderMark(string body) => body.StartsWith('\uFEFF') ? body[1..] : body;

    /// <summary>
    /// Follows many emoji and asks for their colored form. It is not visible, so whoever approves the script sees its code, but refusing it would
    /// refuse ordinary text.
    /// </summary>
    private const char EmojiPresentation = '\uFE0F';

    /// <summary>The code point (U+202E) when the character at this place is hidden, otherwise null. A low surrogate goes with its high one.</summary>
    private static string? HiddenAt(string text, int index)
    {
        var c = text[index];
        if (c is '\t' or '\n' or '\r' || (c >= ' ' && c < '\u007F'))
        {
            return null;
        }

        if (char.IsLowSurrogate(c) && index > 0 && char.IsHighSurrogate(text[index - 1]))
        {
            return null;
        }

        if (!Rune.TryGetRuneAt(text, index, out var rune))
        {
            return $"U+{(int)c:X4}"; // half a character
        }

        var hidden = Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                         or UnicodeCategory.ParagraphSeparator ||
                     // Every space but the ordinary one: it looks the same and a shell reads it as a letter.
                     Rune.GetUnicodeCategory(rune) is UnicodeCategory.SpaceSeparator ||
                     // Letters and marks without a shape, the empty Braille pattern and the variation selectors.
                     rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F) or 0x2800 or 0x3164
                         or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or (>= 0xE0000 and <= 0xE0FFF);
        return hidden ? $"U+{rune.Value:X4}" : null;
    }
}
