using System.Globalization;
using System.Windows;
using System.Windows.Media;
using MultiDnstt.Core.Configuration;

namespace MultiDnstt.App.Theming;

internal sealed record ThemeColor(string Key, string Label, uint Light, uint Dark, Func<Color> SystemColor)
{
    public static readonly ThemeColor Surface = new("Surface", "Window background", 0xF2F6FA, 0x121A24, () => SystemColors.WindowColor);
    public static readonly ThemeColor Panel = new("Panel", "Panels", 0xFFFFFF, 0x182331, () => SystemColors.WindowColor);
    public static readonly ThemeColor PanelAlt = new("PanelAlt", "Alternate panels and rows", 0xE9EFF6, 0x1E2B3B, () => SystemColors.WindowColor);
    public static readonly ThemeColor Stroke = new("Stroke", "Borders", 0xC9D3E0, 0x2A3950, () => SystemColors.WindowTextColor);
    public static readonly ThemeColor Text = new("Text", "Main text", 0x17243B, 0xECEFF1, () => SystemColors.WindowTextColor);
    public static readonly ThemeColor MutedText = new("MutedText", "Secondary text", 0x455569, 0xA0B4BE, () => SystemColors.WindowTextColor);
    public static readonly ThemeColor Accent = new("Accent", "Accent and buttons", 0x006F80, 0x26C6DA, () => SystemColors.HighlightColor);
    public static readonly ThemeColor Good = new("Good", "Success", 0x126D45, 0x81C784, () => SystemColors.WindowTextColor);
    public static readonly ThemeColor Warn = new("Warn", "Warning", 0x8E4B00, 0xFFB844, () => SystemColors.WindowTextColor);
    public static readonly ThemeColor Bad = new("Bad", "Error", 0xB42318, 0xFF7873, () => SystemColors.WindowTextColor);

    public static IReadOnlyList<ThemeColor> All { get; } =
        [Surface, Panel, PanelAlt, Stroke, Text, MutedText, Accent, Good, Warn, Bad];

    public string BrushKey => Key + "Brush";

    public Color Preset(bool dark) => FromRgb(dark ? Dark : Light);

    public Color Resolve(bool dark, IReadOnlyDictionary<string, string>? overrides)
    {
        var value = overrides?.GetValueOrDefault(Key);
        return ParseHex(value) ?? Preset(dark);
    }

    public static Color? ParseHex(string? text)
    {
        var hex = text.AsSpan().Trim();
        if (!hex.IsEmpty && hex[0] == '#')
        {
            hex = hex[1..];
        }

        return hex.Length == 6 && uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var rgb)
            ? FromRgb(rgb) : null;
    }

    public static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private static Color FromRgb(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}

internal static class ThemeTypography
{
    private static readonly Lazy<string[]> InstalledFonts = new(() => Fonts.SystemFontFamilies
        .Select(font => font.Source)
        .Append(AppearanceSettings.DefaultFontFamily)
        .Append(AppearanceSettings.DefaultTechnicalFontFamily)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.CurrentCultureIgnoreCase)
        .ToArray());

    public static IReadOnlyList<string> FontFamilies => InstalledFonts.Value;

    public static IReadOnlyList<int> TextScales { get; } = [100, 110, 120, 130];

    public static string ResolveFont(string? name, string fallback) =>
        FontFamilies.FirstOrDefault(font => string.Equals(font, name?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? fallback;

    public static int ResolveScale(int percent) => TextScales.Contains(percent) ? percent : AppearanceSettings.DefaultTextScale;
}
