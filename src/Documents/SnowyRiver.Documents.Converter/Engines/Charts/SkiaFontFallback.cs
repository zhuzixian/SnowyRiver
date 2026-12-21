using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SkiaSharp;

namespace SnowyRiver.Documents.Converter.Engines.Charts;

/// <summary>
/// SkiaSharp 字体回退助手：优先使用主字体，否则在 CJK 候选族中按字符匹配回退。
/// 用于图表渲染时正确显示中文/日文/韩文标签。
/// </summary>
internal static class SkiaFontFallback
{
    private static readonly ConcurrentDictionary<string, SKTypeface?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public static SKTypeface ResolvePrimary(string? fontFamily)
    {
        if (!string.IsNullOrEmpty(fontFamily))
        {
            var tf = _cache.GetOrAdd(fontFamily!, n => SKTypeface.FromFamilyName(n));
            if (tf != null) return tf;
        }
        return SKTypeface.Default;
    }

    internal readonly record struct FontRun(string Text, SKTypeface Typeface);

    public static IEnumerable<FontRun> GetRuns(SKFont primary, string text)
    {
        if (FindMissingGlyph(primary, text) < 0)
        {
            if (text.Length > 0) yield return new FontRun(text, primary.Typeface);
            yield break;
        }

        var runStart = 0;
        var runTypeface = primary.Typeface;
        for (var index = 0; index < text.Length;)
        {
            // Keep surrogate pairs and combining characters in the same run.
            var length = StringInfo.GetNextTextElementLength(text.AsSpan(index));
            var next = ResolveTextElement(primary, text.AsSpan(index, length));
            if (!ReferenceEquals(next, runTypeface))
            {
                if (index > runStart) yield return new FontRun(text[runStart..index], runTypeface);
                runTypeface = next;
                runStart = index;
            }
            index += length;
        }
        yield return new FontRun(text[runStart..], runTypeface);
    }

    private static SKTypeface ResolveTextElement(SKFont primary, ReadOnlySpan<char> element)
    {
        var missing = FindMissingGlyph(primary, element);
        if (missing < 0) return primary.Typeface;
        foreach (var fam in FontRegistry.CjkFallbackCandidates)
        {
            var tf = _cache.GetOrAdd(fam, n => SKTypeface.FromFamilyName(n));
            if (tf is null) continue;
            using var candidate = new SKFont(tf);
            if (FindMissingGlyph(candidate, element) < 0) return tf;
        }

        var match = SKFontManager.Default.MatchCharacter(missing);
        using var matchedFont = match is null ? null : new SKFont(match);
        return matchedFont is not null && FindMissingGlyph(matchedFont, element) < 0 ? match! : primary.Typeface;
    }

    private static int FindMissingGlyph(SKFont font, ReadOnlySpan<char> text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control ||
                rune.Value is >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF) continue;
            if (font.GetGlyph(rune.Value) == 0) return rune.Value;
        }
        return -1;
    }
}
