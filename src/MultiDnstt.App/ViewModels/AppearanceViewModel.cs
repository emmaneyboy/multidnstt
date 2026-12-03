using System.Windows.Media;
using MultiDnstt.App.Theming;
using MultiDnstt.Core.Configuration;

namespace MultiDnstt.App.ViewModels;

public sealed class AppearanceViewModel : ObservableObject
{
    private readonly AppearanceSettings _saved;
    private AppTheme _theme;
    private CustomThemeBase _customBase;
    private string _validationMessage = string.Empty;

    public AppearanceViewModel(AppearanceSettings saved)
    {
        _saved = saved;
        _theme = Enum.IsDefined(saved.Theme) ? saved.Theme : AppTheme.System;
        _customBase = Enum.IsDefined(saved.CustomBase) ? saved.CustomBase : CustomThemeBase.Light;
        FontFamily = ThemeTypography.ResolveFont(saved.FontFamily, AppearanceSettings.DefaultFontFamily);
        TechnicalFontFamily = ThemeTypography.ResolveFont(saved.TechnicalFontFamily, AppearanceSettings.DefaultTechnicalFontFamily);
        TextScale = ThemeTypography.ResolveScale(saved.TextScale);
        Colors = ThemeColor.All.Select(color => new ThemeColorViewModel(color, _customBase, saved.CustomColors?.GetValueOrDefault(color.Key))).ToArray();
        ResetColorsCommand = new RelayCommand(() =>
        {
            foreach (var field in Colors)
            {
                field.Hex = string.Empty;
            }

            ValidationMessage = string.Empty;
        });
    }

    public IReadOnlyList<AppTheme> Themes { get; } = Enum.GetValues<AppTheme>();

    public IReadOnlyList<CustomThemeBase> CustomBases { get; } = Enum.GetValues<CustomThemeBase>();

    public IReadOnlyList<string> FontFamilies => ThemeTypography.FontFamilies;

    public IReadOnlyList<int> TextScales => ThemeTypography.TextScales;

    public AppTheme Theme
    {
        get => _theme;
        set
        {
            if (SetProperty(ref _theme, value))
            {
                ValidationMessage = string.Empty;
                OnPropertyChanged(nameof(IsCustom));
            }
        }
    }

    public bool IsCustom => Theme == AppTheme.Custom;

    public CustomThemeBase CustomBase
    {
        get => _customBase;
        set
        {
            if (SetProperty(ref _customBase, value))
            {
                foreach (var color in Colors)
                {
                    color.ChangeBase(value);
                }
            }
        }
    }

    public string FontFamily { get; set; }

    public string TechnicalFontFamily { get; set; }

    public int TextScale { get; set; }

    public IReadOnlyList<ThemeColorViewModel> Colors { get; }

    public RelayCommand ResetColorsCommand { get; }

    public string ValidationMessage
    {
        get => _validationMessage;
        private set => SetProperty(ref _validationMessage, value);
    }

    internal AppearanceSettings? GetSettings()
    {
        ValidationMessage = string.Empty;
        var settings = _saved with
        {
            Theme = Theme,
            FontFamily = ThemeTypography.ResolveFont(FontFamily, AppearanceSettings.DefaultFontFamily),
            TechnicalFontFamily = ThemeTypography.ResolveFont(TechnicalFontFamily, AppearanceSettings.DefaultTechnicalFontFamily),
            TextScale = ThemeTypography.ResolveScale(TextScale),
        };
        if (!IsCustom)
        {
            return settings;
        }

        var overrides = new Dictionary<string, string>();
        foreach (var field in Colors)
        {
            if (string.IsNullOrWhiteSpace(field.Hex))
            {
                continue;
            }

            if (ThemeColor.ParseHex(field.Hex) is not { } color)
            {
                ValidationMessage = $"Enter {field.Label.ToLowerInvariant()} as #RRGGBB, or leave it blank to use the base color.";
                return null;
            }

            overrides.Add(field.Definition.Key, ThemeColor.ToHex(color));
        }

        return settings with { CustomBase = CustomBase, CustomColors = overrides };
    }
}

public sealed class ThemeColorViewModel : ObservableObject
{
    private string _hex;
    private Color _baseColor;

    internal ThemeColorViewModel(ThemeColor definition, CustomThemeBase baseTheme, string? hex)
    {
        Definition = definition;
        _baseColor = definition.Preset(baseTheme == CustomThemeBase.Dark);
        _hex = hex ?? string.Empty;
    }

    internal ThemeColor Definition { get; }

    public string Label => Definition.Label;

    public string Hex
    {
        get => _hex;
        set
        {
            if (SetProperty(ref _hex, value))
            {
                OnPropertyChanged(nameof(Color));
                OnPropertyChanged(nameof(Swatch));
            }
        }
    }

    public Color Color
    {
        get => ThemeColor.ParseHex(Hex) ?? _baseColor;
        set => Hex = ThemeColor.ToHex(value);
    }

    public Brush Swatch => new SolidColorBrush(Color);

    internal void ChangeBase(CustomThemeBase baseTheme)
    {
        _baseColor = Definition.Preset(baseTheme == CustomThemeBase.Dark);
        OnPropertyChanged(nameof(Color));
        OnPropertyChanged(nameof(Swatch));
    }
}
