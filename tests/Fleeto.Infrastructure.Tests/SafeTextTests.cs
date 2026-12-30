using System.Text;
using System.Text.RegularExpressions;
using Fleeto.Core.Domain;
using Fleeto.Infrastructure.Email;

namespace Fleeto.Infrastructure.Tests;

/// <summary>Text that is stored fits its column and holds nothing PostgreSQL refuses, and no source file cuts stored text by itself.</summary>
public sealed partial class SafeTextTests
{
    private const string Emoji = "\U0001F600";

    [Theory]
    [InlineData("abc", 5, "abc")]
    [InlineData("abcdef", 3, "abc")]
    [InlineData("abc", 0, "")]
    [InlineData("a\0b\0c", 3, "abc")]
    [InlineData("ab" + Emoji, 3, "ab")]
    [InlineData("ab" + Emoji, 4, "ab" + Emoji)]
    [InlineData(Emoji, 1, "")]
    [InlineData(Emoji + Emoji, 3, Emoji)]
    public void A_cut_keeps_whole_characters_and_leaves_out_NUL(string value, int max, string expected) => Assert.Equal(expected, SafeText.Cut(value, max));

    [Fact]
    public void Half_a_character_becomes_the_replacement_character_and_everything_encodes()
    {
        var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
        // Built here: an attribute or a constant cannot hold half a character.
        foreach (var value in new[] { "a" + Emoji[0], Emoji[1] + "a", $"{Emoji[0]}{Emoji[0]}{Emoji[1]}", $"{Emoji[0]}\0{Emoji[1]}" })
        {
            for (var max = 0; max <= value.Length; max++)
            {
                var cut = SafeText.Cut(value, max);
                Assert.True(cut.Length <= max);
                Assert.Equal(cut, strict.GetString(strict.GetBytes(cut)));
            }
        }

        Assert.Equal("a\uFFFD", SafeText.Cut("a" + Emoji[0], 10));
    }

    [Fact]
    public void The_subject_of_an_email_never_ends_in_half_a_character()
    {
        for (var position = 240; position <= 250; position++)
        {
            var subject = EmailTemplates.Subject(new string('a', position) + Emoji + new string('b', 20));
            Assert.True(subject.Length <= 250);
            Assert.DoesNotContain('\uFFFD', subject);
            _ = new UTF8Encoding(false, true).GetBytes(subject);
        }
    }

    [Fact]
    public void No_source_file_cuts_text_to_a_length_by_itself()
    {
        // Text that is only shown, compared or turned into another form, never stored as it is.
        string[] allowed = ["SafeText.cs", "InputText.cs", "ScannerPatterns.cs", "StatusPageRules.cs", "PublicApiEndpoints.cs", "PerfDatabaseTab.razor"];
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(Path.Combine(root.FullName, "src", "Fleeto.Core")))
        {
            root = root.Parent ?? throw new InvalidOperationException("The source tree was not found above the test output.");
        }

        var separator = Path.DirectorySeparatorChar;
        var found = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".cs", StringComparison.Ordinal) || f.EndsWith(".razor", StringComparison.Ordinal))
            .Where(f => !f.Contains($"{separator}obj{separator}") && !f.Contains($"{separator}bin{separator}") && !allowed.Contains(Path.GetFileName(f)))
            .SelectMany(f => File.ReadLines(f).Where(l => PlainCut().IsMatch(l)).Select(l => $"{Path.GetFileName(f)}: {l.Trim()}"))
            .ToList();

        Assert.True(found.Count == 0, "Use SafeText.Cut for:\n" + string.Join('\n', found));
    }

    [GeneratedRegex(@"(\w[\w.]*)!?\.Length (<=|>) [\w.]+ \?.*\b\1\[\.\.[\w.(]")]
    private static partial Regex PlainCut();
}
