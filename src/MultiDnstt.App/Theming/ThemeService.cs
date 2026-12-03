using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using MaterialDesignColors;
using MaterialDesignColors.ColorManipulation;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;
using MultiDnstt.Core.Configuration;

namespace MultiDnstt.App.Theming;

internal sealed class ThemeService : IDisposable
{
    private readonly Application _application = Application.Current;
    private readonly IConfigurationService _configuration;
    private ResourceDictionary? _resources;
    private (AppearanceSettings Settings, BaseTheme Base, bool HighContrast)? _applied;
    private bool _disposed;

    public ThemeService(IConfigurationService configuration)
    {
        _configuration = configuration;
        Apply();
        configuration.SettingsChanged += OnSettingsChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemParameters.StaticPropertyChanged += OnSystemPropertyChanged;
    }

    private void Apply()
    {
        if (_disposed)
        {
            return;
        }

        var settings = _configuration.Settings.Appearance;
        var followSystem = FollowsSystem(settings.Theme);
        var highContrast = followSystem && SystemParameters.HighContrast;
        var baseTheme = settings.Theme switch
        {
            AppTheme.Light => BaseTheme.Light,
            AppTheme.Dark => BaseTheme.Dark,
            AppTheme.Custom => settings.CustomBase == CustomThemeBase.Dark ? BaseTheme.Dark : BaseTheme.Light,
            _ => Theme.GetSystemTheme() ?? BaseTheme.Light,
        };
        if (highContrast)
        {
            baseTheme = SystemColors.WindowColor.IsLightColor() ? BaseTheme.Light : BaseTheme.Dark;
        }

        var current = (settings, baseTheme, highContrast);
        if (!highContrast && _applied == current)
        {
            return;
        }

        var overrides = settings.Theme == AppTheme.Custom ? settings.CustomColors : null;
        var colors = ThemeColor.All.ToDictionary(color => color, color => highContrast
            ? color.SystemColor() : color.Resolve(baseTheme == BaseTheme.Dark, overrides));
        var panel = colors[ThemeColor.Panel];
        var text = colors[ThemeColor.Text];
        var accent = colors[ThemeColor.Accent];
        var onAccent = highContrast ? SystemColors.HighlightTextColor : ContrastingText(accent);

        var theme = Theme.Create(baseTheme, accent, accent);
        theme.PrimaryMid = new ColorPair(accent, onAccent);
        theme.SecondaryMid = new ColorPair(accent, onAccent);
        theme.Background = colors[ThemeColor.Surface];
        theme.Foreground = text;
        theme.ForegroundLight = colors[ThemeColor.MutedText];
        theme.ValidationError = colors[ThemeColor.Bad];
        theme.ComboBoxes.DropDowns.Background = panel;
        theme.DataGrids.ColumnHeaderForeground = text;
        theme.DataGrids.Border = colors[ThemeColor.Stroke];
        theme.ToolTips.Background = panel;
        new PaletteHelper().SetTheme(theme);

        var resources = new ResourceDictionary();
        foreach (var (color, value) in colors)
        {
            resources[color.BrushKey] = Brush(value);
        }

        resources["HoverBrush"] = Brush(Blend(panel, text, 0.12));
        resources["OnGoodBrush"] = Brush(ContrastingText(colors[ThemeColor.Good]));
        resources["UseDarkTitleBar"] = baseTheme == BaseTheme.Dark && !highContrast;
        resources["AppFontFamily"] = new FontFamily(ThemeTypography.ResolveFont(settings.FontFamily, AppearanceSettings.DefaultFontFamily));
        resources["TechnicalFontFamily"] = new FontFamily(ThemeTypography.ResolveFont(settings.TechnicalFontFamily, AppearanceSettings.DefaultTechnicalFontFamily));

        var scale = ThemeTypography.ResolveScale(settings.TextScale) / 100.0;
        resources["CaptionTextSize"] = 11 * scale;
        resources["SmallTextSize"] = 12 * scale;
        resources["BodyTextSize"] = 13 * scale;
        resources["ButtonTextSize"] = 14 * scale;
        resources["HeadingTextSize"] = 16 * scale;
        resources["StatTextSize"] = 20 * scale;
        resources["TitleTextSize"] = 22 * scale;

        var dictionaries = _application.Resources.MergedDictionaries;
        if (_resources is null)
        {
            dictionaries.Add(resources);
        }
        else
        {
            dictionaries[dictionaries.IndexOf(_resources)] = resources;
        }

        _resources = resources;
        _applied = current;
    }

    private static Color ContrastingText(Color fill) =>
        fill.ContrastRatio(Colors.Black) >= fill.ContrastRatio(Colors.White) ? Colors.Black : Colors.White;

    private static bool FollowsSystem(AppTheme theme) => theme is not (AppTheme.Light or AppTheme.Dark or AppTheme.Custom);

    private static Color Blend(Color surface, Color overlay, double amount) => Color.FromRgb(
        (byte)(surface.R + (overlay.R - surface.R) * amount),
        (byte)(surface.G + (overlay.G - surface.G) * amount),
        (byte)(surface.B + (overlay.B - surface.B) * amount));

    private static SolidColorBrush Brush(Color value)
    {
        var brush = new SolidColorBrush(value);
        brush.Freeze();
        return brush;
    }

    private void OnSettingsChanged(object? sender, EventArgs args)
    {
        if (_application.Dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            _application.Dispatcher.InvokeAsync(Apply);
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs args) => QueueSystemUpdate();

    private void OnSystemPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(SystemParameters.HighContrast))
        {
            QueueSystemUpdate();
        }
    }

    private void QueueSystemUpdate() => _application.Dispatcher.InvokeAsync(() =>
    {
        if (FollowsSystem(_configuration.Settings.Appearance.Theme))
        {
            Apply();
        }
    }, DispatcherPriority.Background);

    public void Dispose()
    {
        _disposed = true;
        _configuration.SettingsChanged -= OnSettingsChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemPropertyChanged;
    }
}
