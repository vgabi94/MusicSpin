using System.Text;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;

namespace MusicSpin.Tests.Ui;

/// <summary>
/// The app draws its text in the bundled IBM Plex Sans on every OS. A character it lacks falls back to bundled Inter
/// and then a system font, and Linux CI has none for some of them (the mockup's "＋" drew as a box there), so a symbol
/// IBM Plex Sans can't draw is an icon (Icons/IconsResource.axaml), or allowed below when the usual fallback fonts of
/// all three OSes have it. This checks every non-ASCII character in the views' text and the app's strings.
/// </summary>
public sealed class FontCoverageTests
{
    /// <summary>View attributes that show text.</summary>
    private static readonly HashSet<string> TextAttributes = new(StringComparer.Ordinal)
    {
        "Text", "Content", "Watermark", "PlaceholderText", "Tip", "Header", "Title",
    };

    /// <summary>Characters IBM Plex Sans lacks that the app shows anyway, each with its reason.</summary>
    private static readonly Dictionary<Rune, string> Allowed = new()
    {
        [new Rune('♪')] = "Now Playing's current track; Segoe UI Symbol, Apple's fonts and DejaVu Sans all have it.",
    };

    [AvaloniaFact]
    public void The_shell_uses_bundled_IBM_Plex_Sans_on_every_OS()
    {
        var family = Assert.IsType<FontFamily>(Application.Current!.FindResource("AppFontFamily"));
        var fonts = FontManager.Current;
        foreach (var weight in new[] { FontWeight.Regular, FontWeight.Medium, FontWeight.SemiBold, FontWeight.Bold })
        {
            Assert.True(fonts.TryGetGlyphTypeface(new Typeface(family, FontStyle.Normal, weight), out var face), $"No face for {weight}");
            Assert.StartsWith("IBM Plex Sans", face.FamilyName, StringComparison.Ordinal);
        }
    }

    [AvaloniaFact]
    public void Bundled_font_draws_every_character_the_app_shows()
    {
        var missing = AppCharacters()
            .Where(c => !AppFontHas(c.Rune) && !Allowed.ContainsKey(c.Rune))
            .Select(c => $"U+{c.Rune.Value:X4} '{c.Rune}' in {c.Where}")
            .ToList();

        Assert.True(missing.Count == 0, $"IBM Plex Sans has no glyph for these; use an icon instead:\n{string.Join("\n", missing)}");
    }

    [AvaloniaFact]
    public void The_guard_finds_the_apps_text_and_catches_a_character_the_bundled_font_lacks()
    {
        Assert.False(AppFontHas(new Rune('＋')));
        Assert.True(AppFontHas(new Rune('·')));
        Assert.True(AppFontHas(new Rune('…')));
        Assert.Contains(AppCharacters(), c => c.Rune == new Rune('·'));
        Assert.All(Allowed.Keys, r => Assert.False(AppFontHas(r), $"{r} is in IBM Plex Sans now; drop it from Allowed."));
        Assert.Equal(["＋", "♪", "✕", "’", "…", "→", "¶"], [.. Literals(CodeSample).SelectMany(NonAscii).Select(r => r.ToString())]);
        Assert.Equal(["＋"], [.. ViewTexts(XDocument.Parse(ViewSample)).SelectMany(NonAscii).Select(r => r.ToString())]);
    }

    /// <summary>
    /// Strings, a char, a verbatim string over two lines with a doubled quote (its second line has the ’ before an
    /// apostrophe, so a scanner that ended it at the line break would read a char literal from the apostrophe on and miss
    /// the ’), an interpolated verbatim string that opens with a doubled quote (not a raw string), a URL whose "//" is not
    /// a comment, and a raw string with four quotes around three; the comments' ✓ and ✗ are left out.
    /// </summary>
    private const string CodeSample = """""
        var a = "or use ＋ here"; // "✓"
        var b = '♪'; /* "✗" */
        var c = @"say ""✕"",
            ’ it's two lines";
        var d = @$"""…"" in quotes {a}";
        var e = "https://example.com → there";
        var f = """"a raw """ string ¶"""";
        """"";

    private const string ViewSample = """
        <StackPanel xmlns="https://github.com/avaloniaui">
          <!-- ✓ a comment -->
          <TextBlock>Drag here <Run>or use ＋</Run></TextBlock>
          <TextBlock Text="{Binding Title}" />
        </StackPanel>
        """;

    private static bool AppFontHas(Rune rune)
        => FontManager.Current.TryGetGlyphTypeface(new Typeface("avares://MusicSpin/Assets/Fonts#IBM Plex Sans"), out var face)
           && face.CharacterToGlyphMap.ContainsGlyph(rune.Value);

    /// <summary>The non-ASCII characters in the views' text and in the string and char literals of the app's C#.</summary>
    private static List<(Rune Rune, string Where)> AppCharacters()
    {
        var app = AppDirectory();
        var found = new List<(Rune, string)>();
        foreach (var file in SourceFiles(app, "*.axaml").Where(f => !Relative(app, f).StartsWith("Styles", StringComparison.Ordinal)))
        {
            found.AddRange(ViewTexts(XDocument.Load(file)).SelectMany(NonAscii).Select(r => (r, Relative(app, file))));
        }

        foreach (var file in SourceFiles(app, "*.cs"))
        {
            found.AddRange(Literals(File.ReadAllText(file)).SelectMany(NonAscii).Select(r => (r, Relative(app, file))));
        }

        return [.. found.Distinct()];
    }

    /// <summary>A view's text: its text attributes (not bindings) and the text inside elements (not comments).</summary>
    private static IEnumerable<string> ViewTexts(XDocument view)
        => view.Descendants().SelectMany(e => e.Attributes())
            .Where(a => TextAttributes.Contains(a.Name.LocalName.Split('.')[^1]) && !a.Value.TrimStart().StartsWith('{'))
            .Select(a => a.Value)
            .Concat(view.DescendantNodes().OfType<XText>().Select(t => t.Value));

    private static IEnumerable<Rune> NonAscii(string text) => text.EnumerateRunes().Where(r => r.Value > 0x7F);

    /// <summary>The quote at <paramref name="i"/> opens a verbatim string (@" or @$").</summary>
    private static bool IsVerbatimAt(string code, int i)
        => (i > 0 && code[i - 1] == '@') || (i > 1 && code[i - 1] == '$' && code[i - 2] == '@');

    /// <summary>
    /// The string and char literals of C# <paramref name="code"/>, comments left out: "…" (with escapes), @"…" (with
    /// doubled quotes), """…""" and '…'. Interpolations stay inside their string, which is close enough here.
    /// </summary>
    private static IEnumerable<string> Literals(string code)
    {
        var i = 0;
        while (i < code.Length)
        {
            if (code[i] == '/' && i + 1 < code.Length && code[i + 1] == '/')
            {
                i = code.IndexOf('\n', i) is var end and >= 0 ? end : code.Length;
            }
            else if (code[i] == '/' && i + 1 < code.Length && code[i + 1] == '*')
            {
                i = code.IndexOf("*/", i + 2, StringComparison.Ordinal) is var end and >= 0 ? end + 2 : code.Length;
            }
            else if (string.CompareOrdinal(code, i, "\"\"\"", 0, 3) == 0 && !IsVerbatimAt(code, i))
            {
                // A raw string ends at a run of as many quotes as it opened with (three or more).
                var fence = 3;
                while (i + fence < code.Length && code[i + fence] == '"')
                {
                    fence++;
                }

                var end = code.IndexOf(new string('"', fence), i + fence, StringComparison.Ordinal);
                end = end < 0 ? code.Length : end;
                yield return code[(i + fence)..end];
                i = Math.Min(code.Length, end + fence);
            }
            else if (code[i] is '"' or '\'')
            {
                var quote = code[i];
                var verbatim = quote == '"' && IsVerbatimAt(code, i);
                var start = ++i;
                // Only a verbatim string runs on past the end of its line.
                while (i < code.Length && (verbatim || code[i] != '\n'))
                {
                    if (!verbatim && code[i] == '\\')
                    {
                        i += 2;
                    }
                    else if (code[i] == quote && verbatim && i + 1 < code.Length && code[i + 1] == quote)
                    {
                        i += 2;
                    }
                    else if (code[i] == quote)
                    {
                        break;
                    }
                    else
                    {
                        i++;
                    }
                }

                yield return code[start..Math.Min(i, code.Length)];
                i++;
            }
            else
            {
                i++;
            }
        }
    }

    private static IEnumerable<string> SourceFiles(string app, string pattern)
        => Directory.EnumerateFiles(app, pattern, SearchOption.AllDirectories)
            .Where(f => !Relative(app, f).Split(Path.DirectorySeparatorChar).Any(d => d is "bin" or "obj"));

    private static string Relative(string app, string file) => Path.GetRelativePath(app, file);

    private static string AppDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var app = Path.Combine(dir.FullName, "src", "MusicSpin.App");
            if (Directory.Exists(app))
            {
                return app;
            }
        }

        throw new InvalidOperationException("src/MusicSpin.App not found above the test output.");
    }
}
