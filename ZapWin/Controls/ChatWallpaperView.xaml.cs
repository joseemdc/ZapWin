using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace ZapWin.Controls;

/// <summary>
/// Renders ZapFast's chat wallpaper: solid theme/chosen background color,
/// luminance-adaptive tiled Lucide doodle pattern (374x666 logical px),
/// or a cover-fitted custom image when configured.
/// </summary>
public sealed partial class ChatWallpaperView : UserControl
{
    private const double TileWidth = 374.0;
    private const double TileHeight = 666.0;
    private const double DarkInkLuma = 30.0;
    private const double LightInkLuma = 255.0;
    private const double DarkInkStep = 23.2;
    private const double LightInkStep = 38.0;

    private static string? _svgTemplate;
    private static SvgImageSource? _darkInkSource;
    private static SvgImageSource? _lightInkSource;
    private static Task<SvgImageSource?>? _darkInkTask;
    private static Task<SvgImageSource?>? _lightInkTask;

    private readonly AccessibilitySettings _accessibility = new();
    private readonly SolidColorBrush _colorBrush = new(Color.FromArgb(255, 0xEF, 0xEA, 0xE2));
    private readonly RectangleGeometry _clipGeometry = new();

    private string? _loadedImagePath;
    private DateTime _loadedImageWriteUtc;
    private int _tileCols;
    private int _tileRows;
    private SvgImageSource? _appliedTileSource;

    public static readonly DependencyProperty WallpaperColorProperty =
        DependencyProperty.Register(
            nameof(WallpaperColor),
            typeof(Color),
            typeof(ChatWallpaperView),
            new PropertyMetadata(Color.FromArgb(255, 0xEF, 0xEA, 0xE2), OnWallpaperPropertyChanged));

    public static readonly DependencyProperty ShowDoodlesProperty =
        DependencyProperty.Register(
            nameof(ShowDoodles),
            typeof(bool),
            typeof(ChatWallpaperView),
            new PropertyMetadata(true, OnWallpaperPropertyChanged));

    public static readonly DependencyProperty CustomImagePathProperty =
        DependencyProperty.Register(
            nameof(CustomImagePath),
            typeof(string),
            typeof(ChatWallpaperView),
            new PropertyMetadata(string.Empty, OnWallpaperPropertyChanged));

    public Color WallpaperColor
    {
        get => (Color)GetValue(WallpaperColorProperty);
        set => SetValue(WallpaperColorProperty, value);
    }

    public bool ShowDoodles
    {
        get => (bool)GetValue(ShowDoodlesProperty);
        set => SetValue(ShowDoodlesProperty, value);
    }

    public string CustomImagePath
    {
        get => (string)GetValue(CustomImagePathProperty);
        set => SetValue(CustomImagePathProperty, value);
    }

    public ChatWallpaperView()
    {
        InitializeComponent();
        ColorLayer.Background = _colorBrush;
        RootGrid.Clip = _clipGeometry;
        SizeChanged += OnControlSizeChanged;
        Loaded += OnControlLoaded;
    }

    private static void OnWallpaperPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ChatWallpaperView view)
        {
            view.UpdateVisuals();
        }
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        UpdateClip();
        UpdateVisuals();
    }

    private void OnControlSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateClip();
        UpdateTileGrid();
    }

    private void UpdateClip()
    {
        if (ActualWidth > 0 && ActualHeight > 0)
        {
            _clipGeometry.Rect = new Rect(0, 0, ActualWidth, ActualHeight);
        }
    }

    private void UpdateVisuals()
    {
        if (_accessibility.HighContrast)
        {
            ColorLayer.Visibility = Visibility.Collapsed;
            DoodleCanvas.Visibility = Visibility.Collapsed;
            CustomImageLayer.Visibility = Visibility.Collapsed;
            return;
        }

        ColorLayer.Visibility = Visibility.Visible;
        _colorBrush.Color = WallpaperColor;

        var customPath = CustomImagePath;
        if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
        {
            DoodleCanvas.Visibility = Visibility.Collapsed;
            CustomImageLayer.Visibility = Visibility.Visible;

            var writeUtc = File.GetLastWriteTimeUtc(customPath);
            if (!string.Equals(_loadedImagePath, customPath, StringComparison.OrdinalIgnoreCase) ||
                _loadedImageWriteUtc != writeUtc)
            {
                _loadedImagePath = customPath;
                _loadedImageWriteUtc = writeUtc;
                try
                {
                    var bmp = new BitmapImage
                    {
                        CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                        DecodePixelWidth = 1920
                    };
                    bmp.UriSource = new Uri(customPath);
                    CustomImageLayer.Source = bmp;
                }
                catch
                {
                    CustomImageLayer.Source = null;
                    CustomImageLayer.Visibility = Visibility.Collapsed;
                }
            }
            return;
        }

        _loadedImagePath = null;
        CustomImageLayer.Source = null;
        CustomImageLayer.Visibility = Visibility.Collapsed;

        if (!ShowDoodles)
        {
            DoodleCanvas.Visibility = Visibility.Collapsed;
            return;
        }

        DoodleCanvas.Visibility = Visibility.Visible;
        var (useDarkInk, alpha) = ComputeDoodleInk(WallpaperColor);
        DoodleCanvas.Opacity = alpha;
        _ = EnsureAndApplyDoodleSourceAsync(useDarkInk);
    }

    /// <summary>
    /// Exact ZapFast luminance-adaptive doodle ink formula (src/wallpaper.rs::doodle_ink).
    /// </summary>
    public static (bool UseDarkInk, double Alpha) ComputeDoodleInk(Color bg)
    {
        double luma = 0.2126 * bg.R + 0.7152 * bg.G + 0.0722 * bg.B;
        bool useDarkInk = (luma - DarkInkLuma) > (LightInkLuma - luma);
        double inkLuma = useDarkInk ? DarkInkLuma : LightInkLuma;
        double step = useDarkInk ? DarkInkStep : LightInkStep;
        double alpha = Math.Clamp(step / Math.Max(1.0, Math.Abs(luma - inkLuma)), 0.10, 0.40);
        return (useDarkInk, alpha);
    }

    private async Task EnsureAndApplyDoodleSourceAsync(bool useDarkInk)
    {
        var source = await GetOrLoadDoodleSourceAsync(useDarkInk);
        if (source is null) return;

        // Re-check that the desired ink hasn't changed while loading asynchronously
        var (currentDarkInk, _) = ComputeDoodleInk(WallpaperColor);
        if (currentDarkInk != useDarkInk) return;

        if (!ReferenceEquals(_appliedTileSource, source))
        {
            _appliedTileSource = source;
            foreach (var child in DoodleCanvas.Children)
            {
                if (child is Image img)
                {
                    img.Source = source;
                }
            }
        }

        UpdateTileGrid();
    }

    private void UpdateTileGrid()
    {
        if (DoodleCanvas.Visibility != Visibility.Visible || _appliedTileSource is null) return;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        int cols = Math.Max(1, (int)Math.Ceiling(ActualWidth / TileWidth));
        int rows = Math.Max(1, (int)Math.Ceiling(ActualHeight / TileHeight));
        if (cols == _tileCols && rows == _tileRows && DoodleCanvas.Children.Count == cols * rows)
        {
            return;
        }

        _tileCols = cols;
        _tileRows = rows;
        int needed = cols * rows;

        while (DoodleCanvas.Children.Count > needed)
        {
            DoodleCanvas.Children.RemoveAt(DoodleCanvas.Children.Count - 1);
        }

        while (DoodleCanvas.Children.Count < needed)
        {
            DoodleCanvas.Children.Add(new Image
            {
                Width = TileWidth,
                Height = TileHeight,
                Stretch = Stretch.Fill,
                Source = _appliedTileSource
            });
        }

        int idx = 0;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                var img = (Image)DoodleCanvas.Children[idx++];
                img.Source = _appliedTileSource;
                Canvas.SetLeft(img, c * TileWidth);
                Canvas.SetTop(img, r * TileHeight);
            }
        }
    }

    private static Task<SvgImageSource?> GetOrLoadDoodleSourceAsync(bool useDarkInk)
    {
        if (useDarkInk)
        {
            if (_darkInkSource is not null) return Task.FromResult<SvgImageSource?>(_darkInkSource);
            _darkInkTask ??= LoadSvgSourceAsync("#1E1E1E", isDarkInk: true);
            return _darkInkTask;
        }

        if (_lightInkSource is not null) return Task.FromResult<SvgImageSource?>(_lightInkSource);
        _lightInkTask ??= LoadSvgSourceAsync("#FFFFFF", isDarkInk: false);
        return _lightInkTask;
    }

    private static async Task<SvgImageSource?> LoadSvgSourceAsync(string hexColor, bool isDarkInk)
    {
        try
        {
            if (_svgTemplate is null)
            {
                var path = Path.Combine(AppContext.BaseDirectory, "Assets", "wallpaper.svg");
                if (!File.Exists(path)) return null;
                _svgTemplate = await File.ReadAllTextAsync(path, Encoding.UTF8);
            }

            var tintedSvg = _svgTemplate.Replace("currentColor", hexColor, StringComparison.Ordinal);
            var bytes = Encoding.UTF8.GetBytes(tintedSvg);

            var source = new SvgImageSource
            {
                RasterizePixelWidth = TileWidth * 1.5,
                RasterizePixelHeight = TileHeight * 1.5
            };

            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var status = await source.SetSourceAsync(stream);
            if (status != SvgImageSourceLoadStatus.Success)
            {
                return null;
            }

            if (isDarkInk) _darkInkSource = source;
            else _lightInkSource = source;
            return source;
        }
        catch
        {
            return null;
        }
    }
}
