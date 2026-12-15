using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Avalonia.Fonts.Inter;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Platform;
using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// #mobile-beta 12-05 (Mistery): on the phone the player's artist line showed 間宮貴子 as four
/// striped boxes (Inter's .notdef) while the Bold title above it drew Japanese fine. Avalonia's
/// fallback finds the platform face by character, then loads it again by NAME at the asked
/// weight; Android's fallback families have no name Skia can look up, so that works only from
/// Avalonia's cache, keyed by the weight Skia reports. When that differs from the face's own
/// weight, a request at the face's own weight (the regular artist line) found nothing. These tests
/// run the phone's real font chain over a platform that behaves like Android's (fallback faces
/// unknown by name, reported weight not the file's) with every font family the phone's styles
/// set, at every weight, for the scripts testers use.
/// </summary>
public class MobileFontFallbackTests
{
    /// <summary>Android's Skia font manager, played by the desktop's: a fallback family has one
    /// face, a face found by character cannot be loaded again by name (only the default family
    /// can), and its reported weight is the family's declared one (fonts.xml), not the file's.</summary>
    public class AndroidLikeFonts : DispatchProxy
    {
        public object Inner = null!;
        public string DefaultName = "";

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "TryCreateGlyphTypeface" && args![0] is string name && name != DefaultName)
            {
                args[4] = null;
                return false;
            }
            // Each fallback family has one (regular) face, whatever weight is asked.
            if (method.Name == "TryMatchCharacter") args![2] = FontWeight.Normal;
            var result = method.Invoke(Inner, args);
            if (method.Name == "TryMatchCharacter" && args![6] is IPlatformTypeface face)
            {
                var declared = DispatchProxy.Create<IPlatformTypeface, DeclaredWeightFace>();
                ((DeclaredWeightFace)(object)declared).Inner = face;
                args[6] = declared;
            }
            return result;
        }
    }

    public class DeclaredWeightFace : DispatchProxy
    {
        public object Inner = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => method!.Name == "get_Weight" ? (FontWeight)350 : method.Invoke(Inner, args);
    }

    private static readonly (string Script, string Text)[] Samples =
    {
        ("Japanese", "間宮貴子 哀しみは夜の向こう"),
        ("Chinese", "周杰倫 晴天"),
        ("Korean", "아이유 좋은 날"),
        ("Thai", "ภาษาไทย"),
        ("Devanagari", "हिन्दी"),
        ("Hebrew", "עברית"),
        ("Arabic", "فارسی"),
        ("Emoji", "\U0001F600\U0001F3B5"),
    };

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root from " + AppContext.BaseDirectory);
    }

    /// <summary>Every FontFamily the phone's styles and views set, the Android app's own resource
    /// (Noctis.UI's Inter SemiBold for every TextBlock) and Avalonia's default.</summary>
    private static IReadOnlyList<string> PhoneFamilies()
    {
        var root = RepoRoot();
        var files = Directory.GetFiles(Path.Combine(root, "src", "Noctis.Mobile"), "*.axaml", SearchOption.AllDirectories)
            .Append(Path.Combine(root, "src", "Noctis.Android", "AndroidApp.axaml"));
        var families = new SortedSet<string> { "$Default" };
        foreach (var file in files)
        {
            var xaml = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(xaml, "(?:Property=\"FontFamily\" Value=\"|FontFamily=\")([^\"{]+)\""))
                families.Add(m.Groups[1].Value);
            foreach (Match m in Regex.Matches(xaml, "<FontFamily x:Key=\"\\w+\">([^<]+)</FontFamily>"))
                families.Add(m.Groups[1].Value.Trim());
        }
        return families.ToList();
    }

    private static object Locator()
    {
        var type = typeof(FontManager).Assembly.GetType("Avalonia.AvaloniaLocator", true)!;
        return type.GetProperty("CurrentMutable", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
    }

    private static object? Get<T>(object locator)
        => locator.GetType().GetMethod("GetService", new[] { typeof(Type) })!.Invoke(locator, new object[] { typeof(T) });

    private static void Bind<T>(object locator, object? value)
    {
        var binder = locator.GetType().GetMethod("Bind")!.MakeGenericMethod(typeof(T)).Invoke(locator, null)!;
        binder.GetType().GetMethod("ToConstant")!.MakeGenericMethod(typeof(T)).Invoke(binder, new[] { value });
    }

    /// <summary>The phone's FontManager (Inter, the fallback collection, ScriptFonts.PhoneOptions)
    /// over the Android-like platform; returns the missing (family, weight, script) triples.</summary>
    private static List<string> MissingGlyphs(FontManagerOptions options, bool withFallbackCollection,
        IReadOnlyList<string> families, int[] weights)
    {
        var skia = (IFontManagerImpl)Activator.CreateInstance(Type.GetType("Avalonia.Skia.FontManagerImpl, Avalonia.Skia", true)!, true)!;
        var platform = DispatchProxy.Create<IFontManagerImpl, AndroidLikeFonts>();
        var proxy = (AndroidLikeFonts)(object)platform;
        proxy.Inner = skia;
        proxy.DefaultName = (string)typeof(IFontManagerImpl)
            .GetMethod("GetDefaultFontFamilyName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(skia, null)!;

        var locator = Locator();
        var oldImpl = Get<IFontManagerImpl>(locator);
        var oldOptions = Get<FontManagerOptions>(locator);
        Bind<IFontManagerImpl>(locator, platform);
        Bind<FontManagerOptions>(locator, options);
        var missing = new List<string>();
        try
        {
            var fonts = new FontManager(platform);
            fonts.AddFontCollection(new InterFontCollection());
            if (withFallbackCollection) fonts.AddFontCollection(new PlatformFallbackFonts(() => fonts));

            foreach (var name in families)
            foreach (var weight in weights)
            foreach (var (script, text) in Samples)
            {
                var family = FontFamily.Parse(name);
                var typeface = new Typeface(family, FontStyle.Normal, (FontWeight)weight);
                fonts.TryGetGlyphTypeface(typeface, out var primary);
                for (var i = 0; i < text.Length; i += char.IsSurrogatePair(text, i) ? 2 : 1)
                {
                    var cp = char.ConvertToUtf32(text, i);
                    if (cp == ' ' || primary?.CharacterToGlyphMap.TryGetGlyph(cp, out _) == true) continue;
                    // What the text formatter does for a character its face lacks (TextCharacters).
                    if (fonts.TryMatchCharacter(cp, FontStyle.Normal, (FontWeight)weight, FontStretch.Normal, family, null, out var match)
                        && fonts.TryGetGlyphTypeface(match, out var face)
                        && face.CharacterToGlyphMap.TryGetGlyph(cp, out _))
                        continue;
                    missing.Add($"{name} w{weight} {script} U+{cp:X4}");
                    break;
                }
            }
        }
        finally
        {
            Bind<IFontManagerImpl>(locator, oldImpl);
            Bind<FontManagerOptions>(locator, oldOptions);
        }
        return missing;
    }

    [AvaloniaFact]
    public void EveryPhoneFontFamily_DrawsEveryScript_AtEveryWeight()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the stand-in platform uses the Windows fonts");
        var missing = MissingGlyphs(ScriptFonts.PhoneOptions(), withFallbackCollection: true,
            PhoneFamilies(), new[] { 300, 400, 500, 600, 700, 800 });
        Assert.True(missing.Count == 0, "No glyph for:\n" + string.Join("\n", missing));
    }

    /// <summary>The stand-in really reproduces the phone: with the chain the Android app had
    /// (Avalonia's own fallback), the player's bold title draws 哀しみは夜の向こう and the regular
    /// artist line under it loses 間宮貴子.</summary>
    [AvaloniaFact]
    public void WithoutThePlatformFallback_RegularJapaneseIsLost_AsOnThePhone()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the stand-in platform uses the Windows fonts");
        var missing = MissingGlyphs(ScriptFonts.Options(), withFallbackCollection: false,
            new[] { "fonts:Inter#Inter, $Default" }, new[] { 700, 400 });
        Assert.DoesNotContain(missing, m => m.Contains(" w700 Japanese"));
        Assert.Contains(missing, m => m.Contains(" w400 Japanese"));
    }
}
