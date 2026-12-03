namespace MultiDnstt.Core.Configuration;

public enum AppTheme
{
    System,
    Light,
    Dark,
    Custom,
}

public enum CustomThemeBase
{
    Light,
    Dark,
}

public sealed record AppearanceSettings
{
    public const string DefaultFontFamily = "Segoe UI";
    public const string DefaultTechnicalFontFamily = "Consolas";
    public const int DefaultTextScale = 100;

    public AppTheme Theme { get; init; } = AppTheme.System;

    public CustomThemeBase CustomBase { get; init; } = CustomThemeBase.Light;

    public IReadOnlyDictionary<string, string> CustomColors { get; init; } = new Dictionary<string, string>();

    public string FontFamily { get; init; } = DefaultFontFamily;

    public string TechnicalFontFamily { get; init; } = DefaultTechnicalFontFamily;

    public int TextScale { get; init; } = DefaultTextScale;
}
