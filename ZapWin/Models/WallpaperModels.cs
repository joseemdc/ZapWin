using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ZapWin.Models;

public readonly record struct WallpaperColorChoice(string Key, string Label, byte R, byte G, byte B, bool IsThemeDefault = false)
{
    public Color ToColor() => Color.FromArgb(255, R, G, B);
}

/// <summary>
/// Exact chat wallpaper color palettes from ZapFast (src/settings.rs::WallpaperColor & src/theme.rs::Palette::chat).
/// </summary>
public static class WallpaperPalette
{
    public const string ThemeKey = "theme";

    // ZapFast's default Palette::light().chat (#EFEAE2) and Palette::dark().chat (#0B141A)
    public static readonly Color LightDefaultColor = Color.FromArgb(255, 0xEF, 0xEA, 0xE2);
    public static readonly Color DarkDefaultColor = Color.FromArgb(255, 0x0B, 0x14, 0x1A);

    public static readonly WallpaperColorChoice[] LightChoices =
    [
        new(ThemeKey, "Tema", 0xEF, 0xEA, 0xE2, IsThemeDefault: true),
        new("beige", "Beige", 245, 241, 235),
        new("cruise", "Cruise", 187, 228, 229),
        new("scandal", "Scandal", 174, 216, 199),
        new("monte_carlo", "Monte Carlo", 122, 203, 165),
        new("hawkes_blue", "Hawkes Blue", 203, 218, 236),
        new("downy", "Downy", 102, 210, 213),
        new("seagull", "Seagull", 99, 189, 207),
        new("quartz", "Quartz", 214, 208, 240),
        new("very_light_grey", "Very light grey", 206, 206, 206),
        new("orinoco", "Orinoco", 209, 218, 190),
        new("tusk", "Tusk", 230, 225, 177),
        new("cape_honey", "Cape honey", 254, 239, 169),
        new("caramel", "Caramel", 254, 210, 151),
        new("rose_bud", "Rose bud", 253, 154, 155),
        new("bittersweet", "Bittersweet", 253, 103, 105),
        new("radical_red", "Radical red", 251, 70, 104),
        new("mandarin_orange", "Mandarin Orange", 146, 32, 64),
        new("flamingo", "Flamingo", 220, 110, 79),
        new("buccaneer", "Buccaneer", 100, 77, 82),
        new("breaker_bay", "Breaker Bay", 81, 126, 126),
        new("pelorous", "Pelorous", 49, 144, 187),
        new("tory_blue", "Tory Blue", 53, 85, 138),
        new("fiord", "Fiord", 85, 98, 111),
        new("cinder", "Cinder", 29, 35, 38),
        new("tolopea", "Tolopea", 48, 30, 52),
        new("solitude", "Solitude", 236, 240, 241),
        new("canary", "Canary", 255, 254, 162),
        new("willow_brook", "Willow Brook", 231, 232, 210)
    ];

    public static readonly WallpaperColorChoice[] DarkChoices =
    [
        new(ThemeKey, "Tema", 0x0B, 0x14, 0x1A, IsThemeDefault: true),
        new("black", "Black", 22, 23, 23),
        new("nordic", "Nordic", 15, 36, 36),
        new("cardin_green", "Cardin Green", 18, 38, 31),
        new("tangaroa", "Tangaroa", 17, 30, 39),
        new("tiber", "Tiber", 14, 33, 37),
        new("black_russian", "Black Russian", 31, 29, 37),
        new("nero", "Nero", 33, 33, 33),
        new("marshland", "Marshland", 31, 33, 28),
        new("maire", "Maire", 35, 35, 27),
        new("black_magic", "Black Magic", 38, 36, 25),
        new("cocoa_brown", "Cocoa Brown", 38, 31, 23),
        new("wood_bark", "Wood Bark", 38, 23, 23),
        new("seal_brown", "Seal Brown", 38, 15, 16),
        new("seal_brown_darker", "Seal Brown Darker", 25, 5, 11),
        new("seal_brown_light", "Seal Brown Light", 33, 16, 12),
        new("cyprus", "Cyprus", 10, 29, 37),
        new("blue_whale", "Blue Whale", 13, 21, 35),
        new("black_pearl", "Black Pearl", 13, 15, 17),
        new("dark_tolopea", "Tolopea", 17, 11, 18),
        new("woodsmoke", "Woodsmoke", 30, 31, 31),
        new("maire_two", "Maire 2", 35, 35, 31)
    ];

    public static IReadOnlyList<WallpaperColorChoice> GetChoices(bool isDark) =>
        isDark ? DarkChoices : LightChoices;

    public static WallpaperColorChoice Resolve(string? key, bool isDark)
    {
        var choices = GetChoices(isDark);
        if (!string.IsNullOrWhiteSpace(key))
        {
            foreach (var choice in choices)
            {
                if (string.Equals(choice.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    return choice;
                }
            }
        }
        return choices[0];
    }
}

public sealed partial class WallpaperSwatchItem : ObservableObject
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required bool IsThemeDefault { get; init; }
    public required Color Color { get; init; }
    public required SolidColorBrush FillBrush { get; init; }
    public required SolidColorBrush CheckForegroundBrush { get; init; }
    public required SolidColorBrush SelectionStrokeBrush { get; init; }
    public required SolidColorBrush SubtleStrokeBrush { get; init; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public string AutomationId => $"WallpaperSwatch_{Key}";
    public Visibility ThemeLabelVisibility => IsThemeDefault ? Visibility.Visible : Visibility.Collapsed;
    public Visibility SelectedBadgeVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;
    public Thickness SwatchBorderThickness => IsSelected ? new Thickness(3) : new Thickness(1);
    public SolidColorBrush SwatchBorderBrush => IsSelected ? SelectionStrokeBrush : SubtleStrokeBrush;

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(SelectedBadgeVisibility));
        OnPropertyChanged(nameof(SwatchBorderThickness));
        OnPropertyChanged(nameof(SwatchBorderBrush));
    }

    public static WallpaperSwatchItem Create(WallpaperColorChoice choice, bool isSelected, bool isDarkTheme)
    {
        var color = choice.ToColor();
        double luma = 0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B;
        bool isLightFill = luma > 135.0;

        var checkFg = isLightFill
            ? Color.FromArgb(255, 0x11, 0x1B, 0x21)
            : Color.FromArgb(255, 0xF3, 0xF7, 0xF5);

        // WhatsApp/ZapFast accent ring on selected swatch
        var selectionStroke = isDarkTheme
            ? Color.FromArgb(255, 0x25, 0xD3, 0x66)
            : Color.FromArgb(255, 0x00, 0x80, 0x69);

        var subtleStroke = isDarkTheme
            ? Color.FromArgb(45, 255, 255, 255)
            : Color.FromArgb(45, 0, 0, 0);

        return new WallpaperSwatchItem
        {
            Key = choice.Key,
            Label = choice.Label,
            IsThemeDefault = choice.IsThemeDefault,
            Color = color,
            FillBrush = new SolidColorBrush(color),
            CheckForegroundBrush = new SolidColorBrush(checkFg),
            SelectionStrokeBrush = new SolidColorBrush(selectionStroke),
            SubtleStrokeBrush = new SolidColorBrush(subtleStroke),
            IsSelected = isSelected
        };
    }
}
