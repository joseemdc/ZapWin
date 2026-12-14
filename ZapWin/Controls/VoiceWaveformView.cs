using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace ZapWin.Controls;

/// <summary>
/// Interactive WhatsApp-style audio waveform visualizer for both live voice recording
/// (scrolling real-time amplitude bars) and paused/stopped review playback (full waveform
/// with accent progress highlight and click/drag scrubbing).
/// </summary>
public sealed class VoiceWaveformView : Grid
{
    public static readonly DependencyProperty PeaksProperty =
        DependencyProperty.Register(
            nameof(Peaks),
            typeof(IReadOnlyList<float>),
            typeof(VoiceWaveformView),
            new PropertyMetadata(null, OnVisualPropertyChanged));

    public static readonly DependencyProperty ProgressProperty =
        DependencyProperty.Register(
            nameof(Progress),
            typeof(double),
            typeof(VoiceWaveformView),
            new PropertyMetadata(0.0, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsLiveRecordingProperty =
        DependencyProperty.Register(
            nameof(IsLiveRecording),
            typeof(bool),
            typeof(VoiceWaveformView),
            new PropertyMetadata(true, OnVisualPropertyChanged));

    public static readonly DependencyProperty RevisionProperty =
        DependencyProperty.Register(
            nameof(Revision),
            typeof(int),
            typeof(VoiceWaveformView),
            new PropertyMetadata(0, OnVisualPropertyChanged));

    private readonly Canvas _canvas = new();
    private readonly List<Rectangle> _bars = [];
    private readonly Ellipse _playhead = new()
    {
        Width = 10,
        Height = 10,
        IsHitTestVisible = false,
        Visibility = Visibility.Collapsed
    };

    private bool _isDragging;

    public IReadOnlyList<float>? Peaks
    {
        get => (IReadOnlyList<float>?)GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    public double Progress
    {
        get => (double)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public bool IsLiveRecording
    {
        get => (bool)GetValue(IsLiveRecordingProperty);
        set => SetValue(IsLiveRecordingProperty, value);
    }

    public int Revision
    {
        get => (int)GetValue(RevisionProperty);
        set => SetValue(RevisionProperty, value);
    }

    public event Action<double>? SeekRequested;
    public event Action<VoiceWaveformView, double>? WaveformSeekRequested;

    public VoiceWaveformView()
    {
        Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)); // Hit-testable transparent surface
        MinHeight = 30;
        Children.Add(_canvas);
        _canvas.Children.Add(_playhead);

        SizeChanged += (_, _) => Redraw();
        ActualThemeChanged += (_, _) => Redraw();
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += (_, _) => _isDragging = false;
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is VoiceWaveformView view)
        {
            view.Redraw();
        }
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsLiveRecording || ActualWidth <= 4) return;
        _isDragging = true;
        CapturePointer(e.Pointer);
        EmitSeek(e.GetCurrentPoint(this).Position.X);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging || IsLiveRecording || ActualWidth <= 4) return;
        EmitSeek(e.GetCurrentPoint(this).Position.X);
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        ReleasePointerCapture(e.Pointer);
        EmitSeek(e.GetCurrentPoint(this).Position.X);
    }

    private void EmitSeek(double x)
    {
        double norm = Math.Clamp(x / ActualWidth, 0.0, 1.0);
        SeekRequested?.Invoke(norm);
        WaveformSeekRequested?.Invoke(this, norm);
    }

    private void Redraw()
    {
        double w = ActualWidth;
        double h = ActualHeight;
        if (w < 12 || h < 10) return;

        const double barWidth = 3.0;
        const double barGap = 3.0;
        const double step = barWidth + barGap;
        int barCount = Math.Max(8, (int)Math.Floor((w - 6) / step));

        EnsureBarPool(barCount);

        bool dark = ActualTheme == ElementTheme.Dark;
        var accentBrush = new SolidColorBrush(dark
            ? Color.FromArgb(255, 0x25, 0xD3, 0x66)
            : Color.FromArgb(255, 0x00, 0xA8, 0x84));
        var mutedBrush = new SolidColorBrush(dark
            ? Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x45, 0x11, 0x1B, 0x21));
        var livePulseBrush = new SolidColorBrush(Color.FromArgb(255, 0xE8, 0x11, 0x23));

        var peaks = Peaks;
        int count = peaks?.Count ?? 0;
        double maxBarH = Math.Max(8.0, h - 4.0);
        double minBarH = 3.5;
        double startX = (w - (barCount * step - barGap)) / 2.0;

        if (IsLiveRecording)
        {
            _playhead.Visibility = Visibility.Collapsed;
            // Right-aligned scrolling window of most recent peaks
            int offset = count - barCount;
            for (int i = 0; i < barCount; i++)
            {
                var rect = _bars[i];
                int sampleIdx = offset + i;
                double amp = sampleIdx >= 0 && sampleIdx < count ? Math.Clamp(peaks![sampleIdx], 0.08, 1.0) : 0.08;
                double barH = minBarH + amp * (maxBarH - minBarH);
                rect.Width = barWidth;
                rect.Height = barH;
                rect.Fill = sampleIdx < 0 ? mutedBrush : (i == barCount - 1 ? livePulseBrush : accentBrush);
                rect.Opacity = sampleIdx < 0 ? 0.45 : 1.0;
                Canvas.SetLeft(rect, startX + i * step);
                Canvas.SetTop(rect, (h - barH) / 2.0);
                rect.Visibility = Visibility.Visible;
            }
        }
        else
        {
            double prog = Math.Clamp(Progress, 0.0, 1.0);
            int playedBars = (int)Math.Round(prog * barCount);

            for (int i = 0; i < barCount; i++)
            {
                var rect = _bars[i];
                double amp = SampleResampledPeak(peaks, count, i, barCount);
                double barH = minBarH + amp * (maxBarH - minBarH);
                rect.Width = barWidth;
                rect.Height = barH;
                rect.Fill = i < playedBars ? accentBrush : mutedBrush;
                rect.Opacity = 1.0;
                Canvas.SetLeft(rect, startX + i * step);
                Canvas.SetTop(rect, (h - barH) / 2.0);
                rect.Visibility = Visibility.Visible;
            }

            double totalSpan = barCount * step - barGap;
            double headX = startX + prog * totalSpan - (_playhead.Width / 2.0);
            _playhead.Fill = accentBrush;
            Canvas.SetLeft(_playhead, Math.Clamp(headX, 0, Math.Max(0, w - _playhead.Width)));
            Canvas.SetTop(_playhead, (h - _playhead.Height) / 2.0);
            _playhead.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static double SampleResampledPeak(IReadOnlyList<float>? peaks, int count, int barIndex, int barCount)
    {
        if (peaks is null || count <= 0) return 0.14;
        if (count == 1) return Math.Clamp(peaks[0], 0.1, 1.0);

        double start = (barIndex / (double)barCount) * count;
        double end = ((barIndex + 1) / (double)barCount) * count;
        int i0 = Math.Clamp((int)Math.Floor(start), 0, count - 1);
        int i1 = Math.Clamp((int)Math.Ceiling(end), i0 + 1, count);

        float maxVal = 0.08f;
        for (int i = i0; i < i1; i++)
        {
            if (peaks[i] > maxVal) maxVal = peaks[i];
        }
        return Math.Clamp(maxVal, 0.08, 1.0);
    }

    private void EnsureBarPool(int needed)
    {
        while (_bars.Count < needed)
        {
            var rect = new Rectangle
            {
                Width = 3,
                Height = 4,
                RadiusX = 1.5,
                RadiusY = 1.5,
                IsHitTestVisible = false
            };
            _bars.Add(rect);
            // Insert before playhead so playhead always draws on top
            _canvas.Children.Insert(_canvas.Children.Count - 1, rect);
        }

        for (int i = needed; i < _bars.Count; i++)
        {
            _bars[i].Visibility = Visibility.Collapsed;
        }
    }
}
