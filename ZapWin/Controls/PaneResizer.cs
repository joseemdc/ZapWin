using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace ZapWin.Controls;

public sealed class PaneResizer : Grid
{
    private readonly Border _indicator;
    private bool _dragging;
    private double _dragStartX;

    public event Action<double>? ResizeDelta;
    public event Action? ResizeCompleted;
    public event Action? ResetRequested;

    public PaneResizer()
    {
        Width = 6;
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);

        _indicator = new Border
        {
            Width = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            Opacity = 0,
            Background = Application.Current.Resources.TryGetValue("BrandAccentBrush", out var b) && b is Brush accent
                ? accent
                : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x00, 0xA8, 0x84))
        };
        Children.Add(_indicator);

        PointerEntered += (_, _) => _indicator.Opacity = 0.7;
        PointerExited += (_, _) => { if (!_dragging) _indicator.Opacity = 0; };
        DoubleTapped += (_, _) => ResetRequested?.Invoke();
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += OnPointerCaptureLost;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragging = true;
        _dragStartX = e.GetCurrentPoint(null).Position.X;
        _indicator.Opacity = 1.0;
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        var curX = e.GetCurrentPoint(null).Position.X;
        var delta = curX - _dragStartX;
        if (Math.Abs(delta) >= 0.5)
        {
            _dragStartX = curX;
            ResizeDelta?.Invoke(delta);
        }
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        _indicator.Opacity = 0;
        ReleasePointerCapture(e.Pointer);
        ResizeCompleted?.Invoke();
        e.Handled = true;
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        _indicator.Opacity = 0;
        ResizeCompleted?.Invoke();
    }
}
