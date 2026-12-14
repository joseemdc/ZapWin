using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace ZapWin.Controls;

/// <summary>
/// Razor-sharp vector WhatsApp-style delivery/read status icon with tightly overlapped double ticks.
/// Single-Path lightweight Grid subclass safe for virtualized ListView item templates.
/// </summary>
public sealed class StatusTickIcon : Grid
{
    private const string SentGeometry = "M 2.4,6.1 L 5.2,8.9 L 11.2,2.5";
    private const string DoubleGeometry = "M 0.8,6.1 L 3.5,8.9 L 9.5,2.5 M 4.8,6.4 L 7.3,8.9 L 13.3,2.5";
    private const string PendingGeometry = "M 6.0,1.4 A 4.4,4.4 0 1 1 5.99,1.4 M 6.0,3.2 L 6.0,5.9 L 7.9,7.0";
    private const string FailedGeometry = "M 6.0,1.6 L 6.0,6.6 M 6.0,8.7 L 6.0,9.1";

    public static readonly DependencyProperty StatusProperty =
        DependencyProperty.Register(
            nameof(Status),
            typeof(string),
            typeof(StatusTickIcon),
            new PropertyMetadata(string.Empty, OnVisualPropertyChanged));

    public static readonly DependencyProperty TickForegroundProperty =
        DependencyProperty.Register(
            nameof(TickForeground),
            typeof(Brush),
            typeof(StatusTickIcon),
            new PropertyMetadata(null, OnVisualPropertyChanged));

    private readonly XamlPath _path;
    private string _appliedKind = string.Empty;

    public StatusTickIcon()
    {
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Left;
        Height = 11;
        Width = 14.5;
        IsHitTestVisible = false;

        _path = new XamlPath
        {
            StrokeThickness = 1.55,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.None,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };

        Children.Add(_path);
        ActualThemeChanged += (_, _) => ApplyVisualState(forceGeometry: false);
        Loaded += (_, _) => ApplyVisualState(forceGeometry: false);
    }

    public string Status
    {
        get => (string)GetValue(StatusProperty);
        set => SetValue(StatusProperty, value);
    }

    public Brush? TickForeground
    {
        get => (Brush?)GetValue(TickForegroundProperty);
        set => SetValue(TickForegroundProperty, value);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StatusTickIcon icon)
        {
            icon.ApplyVisualState(forceGeometry: e.Property == StatusProperty);
        }
    }

    private void ApplyVisualState(bool forceGeometry)
    {
        var raw = (Status ?? string.Empty).Trim().ToLowerInvariant();
        string kind = raw switch
        {
            "read" => "read",
            "delivered" => "delivered",
            "sent" => "sent",
            "pending" => "pending",
            "failed" => "failed",
            _ => string.Empty
        };

        if (string.IsNullOrEmpty(kind))
        {
            _path.Visibility = Visibility.Collapsed;
            Width = 0;
            return;
        }

        _path.Visibility = Visibility.Visible;

        string geomKey = kind == "read" ? "double" : kind == "delivered" ? "double" : kind;
        if (forceGeometry || _appliedKind != geomKey)
        {
            _appliedKind = geomKey;
            var (data, width, strokeThickness) = geomKey switch
            {
                "double" => (DoubleGeometry, 14.5, 1.55),
                "sent" => (SentGeometry, 12.5, 1.55),
                "pending" => (PendingGeometry, 12.0, 1.35),
                "failed" => (FailedGeometry, 11.5, 1.75),
                _ => (SentGeometry, 12.5, 1.55)
            };
            Width = width;
            _path.StrokeThickness = strokeThickness;
            _path.Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data);
        }

        _path.Stroke = kind switch
        {
            "read" => LookupThemeBrush("ReadTickBrush") ?? TickForeground,
            "failed" => LookupThemeBrush("CallDangerBrush") ?? TickForeground,
            _ => TickForeground ?? LookupThemeBrush("TextFillColorSecondaryBrush")
        };
    }

    private Brush? LookupThemeBrush(string key)
    {
        if (Resources.TryGetValue(key, out var local) && local is Brush lb)
        {
            return lb;
        }
        var appRes = Application.Current?.Resources;
        if (appRes is not null)
        {
            var themeKey = ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
            if (appRes.ThemeDictionaries.TryGetValue(themeKey, out var tdObj)
                && tdObj is ResourceDictionary td
                && td.TryGetValue(key, out var themed)
                && themed is Brush tb)
            {
                return tb;
            }
            if (appRes.TryGetValue(key, out var appObj) && appObj is Brush ab)
            {
                return ab;
            }
        }
        return null;
    }
}
