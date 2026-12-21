using SkiaSharp;
using SnowyRiver.Documents.Converter.Engines.Charts;

namespace SnowyRiver.Documents.Converter.Tests;

public sealed class ChartFontFallbackTests
{
    [Fact]
    public void MixedLabelUsesFallbackAfterACharacterSupportedByThePrimaryFont()
    {
        using var primary = SKTypeface.FromFamilyName("Arial");
        using var primaryFont = new SKFont(primary);
        Assert.NotEqual(0, primaryFont.GetGlyph('é'));
        Assert.Equal(0, primaryFont.GetGlyph('汉'));

        var runs = SkiaFontFallback.GetRuns(primaryFont, "é汉A").ToArray();

        Assert.Collection(runs,
            latin =>
            {
                Assert.Equal("é", latin.Text);
                Assert.Same(primary, latin.Typeface);
            },
            han =>
            {
                Assert.Equal("汉", han.Text);
                using var fallback = new SKFont(han.Typeface);
                Assert.NotEqual(0, fallback.GetGlyph('汉'));
            },
            latin =>
            {
                Assert.Equal("A", latin.Text);
                Assert.Same(primary, latin.Typeface);
            });
    }

    [Fact]
    public void TextRunsKeepCombiningCharactersAndSurrogatePairsTogether()
    {
        using var primary = SKTypeface.FromFamilyName("Arial");
        using var primaryFont = new SKFont(primary);
        const string text = "e\u0301汉\U0001F600A";

        var runs = SkiaFontFallback.GetRuns(primaryFont, text).ToArray();

        Assert.Equal(text, string.Concat(runs.Select(run => run.Text)));
        Assert.StartsWith("e\u0301", runs[0].Text);
        Assert.Contains(runs, run => run.Text.Contains("\U0001F600", StringComparison.Ordinal));
        Assert.All(runs, run => Assert.False(char.IsLowSurrogate(run.Text[0]) || char.IsHighSurrogate(run.Text[^1])));
    }
}
