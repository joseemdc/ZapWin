using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ZapWin.Helpers;

/// <summary>
/// Pure GPU-accelerated frosted-glass backdrop blur brush built on Win2D GaussianBlurEffect
/// + smooth color tint with ZERO synthetic noise/grain texture.
/// </summary>
public sealed class SmoothGlassBrush : XamlCompositionBrushBase
{
    public static readonly DependencyProperty TintColorProperty =
        DependencyProperty.Register(
            nameof(TintColor),
            typeof(Color),
            typeof(SmoothGlassBrush),
            new PropertyMetadata(Color.FromArgb(255, 245, 248, 250), OnPropertyChanged));

    public static readonly DependencyProperty TintOpacityProperty =
        DependencyProperty.Register(
            nameof(TintOpacity),
            typeof(double),
            typeof(SmoothGlassBrush),
            new PropertyMetadata(0.74, OnPropertyChanged));

    public static readonly DependencyProperty BlurAmountProperty =
        DependencyProperty.Register(
            nameof(BlurAmount),
            typeof(double),
            typeof(SmoothGlassBrush),
            new PropertyMetadata(24.0, OnPropertyChanged));

    private int _connectCount;
    private CompositionBackdropBrush? _backdropBrush;

    public Color TintColor
    {
        get => (Color)GetValue(TintColorProperty);
        set => SetValue(TintColorProperty, value);
    }

    public double TintOpacity
    {
        get => (double)GetValue(TintOpacityProperty);
        set => SetValue(TintOpacityProperty, value);
    }

    public double BlurAmount
    {
        get => (double)GetValue(BlurAmountProperty);
        set => SetValue(BlurAmountProperty, value);
    }

    private static void OnPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SmoothGlassBrush brush && brush._connectCount > 0)
        {
            brush.RebuildCompositionBrush();
        }
    }

    protected override void OnConnected()
    {
        base.OnConnected();
        _connectCount++;
        if (CompositionBrush is null)
        {
            RebuildCompositionBrush();
        }
    }

    protected override void OnDisconnected()
    {
        if (_connectCount > 0)
        {
            _connectCount--;
        }
        if (_connectCount == 0)
        {
            DisposeCompositionBrush();
        }
        base.OnDisconnected();
    }

    private void RebuildCompositionBrush()
    {
        DisposeCompositionBrush();
        try
        {
            var compositor = CompositionTarget.GetCompositorForCurrentThread();
            if (compositor is null)
            {
                return;
            }

            float tintAmount = (float)Math.Clamp(TintOpacity, 0.05, 0.98);
            float blurAmount = (float)Math.Clamp(BlurAmount, 2.0, 60.0);

            var blurEffect = new GaussianBlurEffect
            {
                Name = "Blur",
                BlurAmount = blurAmount,
                BorderMode = EffectBorderMode.Hard,
                Optimization = EffectOptimization.Balanced,
                Source = new CompositionEffectSourceParameter("Backdrop")
            };

            var tintEffect = new ColorSourceEffect
            {
                Name = "Tint",
                Color = Color.FromArgb(255, TintColor.R, TintColor.G, TintColor.B)
            };

            var compositeEffect = new ArithmeticCompositeEffect
            {
                Name = "Composite",
                ClampOutput = true,
                MultiplyAmount = 0.0f,
                Source1Amount = 1.0f - tintAmount,
                Source2Amount = tintAmount,
                Source1 = blurEffect,
                Source2 = tintEffect
            };

            using var factory = compositor.CreateEffectFactory(compositeEffect);
            var effectBrush = factory.CreateBrush();
            _backdropBrush = compositor.CreateBackdropBrush();
            effectBrush.SetSourceParameter("Backdrop", _backdropBrush);
            CompositionBrush = effectBrush;
        }
        catch
        {
            // Graceful fallback to solid FallbackColor if Composition effects are unavailable
            try
            {
                var compositor = CompositionTarget.GetCompositorForCurrentThread();
                if (compositor is not null)
                {
                    CompositionBrush = compositor.CreateColorBrush(FallbackColor);
                }
            }
            catch
            {
            }
        }
    }

    private void DisposeCompositionBrush()
    {
        if (CompositionBrush is not null)
        {
            try { CompositionBrush.Dispose(); } catch { }
            CompositionBrush = null;
        }
        if (_backdropBrush is not null)
        {
            try { _backdropBrush.Dispose(); } catch { }
            _backdropBrush = null;
        }
    }
}
