using Fleeto.Core.Domain;
using Fleeto.Core.Entities;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// Guarantees that a script does what somebody who approves it reads (0.9.1): characters that are not visible or that change the order in
/// which text is shown are refused, and shown as their code in a version that was stored before.
/// </summary>
public sealed class ScriptTextRuleTests
{
    [Theory]
    [InlineData("\u202E", "U+202E")]
    [InlineData("\u2066", "U+2066")]
    [InlineData("\u200B", "U+200B")]
    [InlineData("\u00AD", "U+00AD")]
    [InlineData("\u001B", "U+001B")]
    [InlineData("\u0085", "U+0085")]
    [InlineData("\u2028", "U+2028")]
    [InlineData("\u3164", "U+3164")]
    [InlineData("\U000E0041", "U+E0041")]
    [InlineData("\uFEFF", "U+FEFF")]
    [InlineData("\u034F", "U+034F")]
    [InlineData("\u17B4", "U+17B4")]
    [InlineData("\u180B", "U+180B")]
    [InlineData("\u180F", "U+180F")]
    [InlineData("\u2800", "U+2800")]
    [InlineData("\uFE00", "U+FE00")]
    [InlineData("\uFE0E", "U+FE0E")]
    [InlineData("\u00A0", "U+00A0")]
    [InlineData("\u3000", "U+3000")]
    public void A_character_a_reader_does_not_see_is_refused_with_its_line_and_shown_by_its_code(string character, string code)
    {
        var body = "Write-Output 'one'\nWrite-Output '" + character + "two'";
        var problem = ScriptLanguages.Validate(body);
        Assert.Contains("Line 2", problem);
        Assert.Contains(code, problem);
        Assert.Equal("Write-Output 'one'\nWrite-Output '\u27E6" + code + "\u27E7two'", ScriptLanguages.ShowHidden(body, out var found));
        Assert.True(found);
    }

    [Fact]
    public void Ordinary_text_in_any_language_is_accepted_and_shown_as_it_is()
    {
        const string body = "if ($x) {\r\n\tWrite-Output 'Été, größe, 日本, עברית, 😀'\r\n}\r\n";
        Assert.Null(ScriptLanguages.Validate(body));
        Assert.Equal(body, ScriptLanguages.ShowHidden(body, out var found));
        Assert.False(found);
    }

    [Fact]
    public void The_mark_of_an_emoji_is_accepted_and_shown_by_its_code()
    {
        const string body = "echo '\u26A0\uFE0F disk full'";
        Assert.Null(ScriptLanguages.Validate(body));
        Assert.Equal("echo '\u26A0\u27E6U+FE0F\u27E7 disk full'", ScriptLanguages.ShowHidden(body, out var found));
        Assert.True(found);
    }

    [Fact]
    public void The_mark_at_the_start_of_a_file_is_left_out()
    {
        Assert.Null(ScriptLanguages.Validate("\uFEFFecho 1"));
        Assert.Equal("echo 1", ScriptLanguages.Normalize(ScriptLanguage.Bash, "\uFEFFecho 1"));
    }

    [Fact]
    public void Half_a_character_is_refused() => Assert.Contains("U+D83D", ScriptLanguages.Validate("echo '" + '\uD83D' + "'"));
}
