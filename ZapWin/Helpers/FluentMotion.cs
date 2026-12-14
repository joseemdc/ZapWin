using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;

namespace ZapWin.Helpers;

/// <summary>
/// GPU-accelerated Windows 11 Fluent Composition motion helpers:
/// hover/press micro-animations for icons and buttons, plus smooth entrance/drawer/menu transitions.
/// </summary>
public static class FluentMotion
{
    public static readonly DependencyProperty HoverEffectProperty =
        DependencyProperty.RegisterAttached(
            "HoverEffect",
            typeof(string),
            typeof(FluentMotion),
            new PropertyMetadata(null, OnHoverEffectChanged));

    public static string? GetHoverEffect(DependencyObject obj) => (string?)obj.GetValue(HoverEffectProperty);
    public static void SetHoverEffect(DependencyObject obj, string? value) => obj.SetValue(HoverEffectProperty, value);

    private static void OnHoverEffectChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;

        fe.PointerEntered -= OnElementPointerEntered;
        fe.PointerExited -= OnElementPointerExited;
        fe.PointerPressed -= OnElementPointerPressed;
        fe.PointerReleased -= OnElementPointerReleased;
        fe.PointerCaptureLost -= OnElementPointerExited;

        if (!string.IsNullOrWhiteSpace(e.NewValue as string))
        {
            fe.PointerEntered += OnElementPointerEntered;
            fe.PointerExited += OnElementPointerExited;
            fe.PointerPressed += OnElementPointerPressed;
            fe.PointerReleased += OnElementPointerReleased;
            fe.PointerCaptureLost += OnElementPointerExited;
        }
    }

    private static UIElement ResolveAnimatedTarget(FrameworkElement fe)
    {
        // When attached to a Button containing a single icon or emoji, animate the inner content for crisp tactile feel
        if (fe is Button btn && btn.Content is UIElement content && !string.Equals(GetHoverEffect(fe), "ReactEmoji", StringComparison.OrdinalIgnoreCase))
        {
            return content;
        }
        return fe;
    }

    private static Visual? PrepareVisual(UIElement target)
    {
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(target, true);
            var visual = ElementCompositionPreview.GetElementVisual(target);
            if (target is FrameworkElement fe && fe.ActualWidth > 0 && fe.ActualHeight > 0)
            {
                visual.CenterPoint = new Vector3((float)(fe.ActualWidth * 0.5), (float)(fe.ActualHeight * 0.5), 0f);
            }
            return visual;
        }
        catch
        {
            return null;
        }
    }

    private static void OnElementPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var mode = (GetHoverEffect(fe) ?? string.Empty).Trim();
        var target = ResolveAnimatedTarget(fe);
        var visual = PrepareVisual(target);
        if (visual is null) return;

        var c = visual.Compositor;
        var springEase = c.CreateCubicBezierEasingFunction(new Vector2(0.18f, 1.35f), new Vector2(0.32f, 1.0f));
        var smoothEase = c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));

        try
        {
            switch (mode.ToLowerInvariant())
            {
                case "reactemoji":
                    AnimateScale(visual, new Vector3(1.34f, 1.34f, 1f), 190, springEase);
                    AnimateTranslation(visual, new Vector3(0f, -5f, 0f), 190, springEase);
                    break;

                case "bounce":
                    AnimateScale(visual, new Vector3(1.14f, 1.14f, 1f), 190, springEase);
                    AnimateTranslation(visual, new Vector3(0f, -2.5f, 0f), 190, springEase);
                    break;

                case "tilt":
                    AnimateScale(visual, new Vector3(1.12f, 1.12f, 1f), 190, springEase);
                    AnimateRotation(visual, -11f, 200, springEase);
                    break;

                case "ring":
                    AnimateScale(visual, new Vector3(1.12f, 1.12f, 1f), 180, springEase);
                    var wiggle = c.CreateScalarKeyFrameAnimation();
                    wiggle.InsertKeyFrame(0.00f, 0f);
                    wiggle.InsertKeyFrame(0.22f, -15f, smoothEase);
                    wiggle.InsertKeyFrame(0.48f, 14f, smoothEase);
                    wiggle.InsertKeyFrame(0.72f, -8f, smoothEase);
                    wiggle.InsertKeyFrame(0.88f, 5f, smoothEase);
                    wiggle.InsertKeyFrame(1.00f, 0f, smoothEase);
                    wiggle.Duration = TimeSpan.FromMilliseconds(420);
                    visual.StartAnimation("RotationAngleInDegrees", wiggle);
                    break;

                case "spin":
                    AnimateScale(visual, new Vector3(1.12f, 1.12f, 1f), 190, springEase);
                    AnimateRotation(visual, 36f, 260, smoothEase);
                    break;

                default: // "pop"
                    AnimateScale(visual, new Vector3(1.10f, 1.10f, 1f), 170, springEase);
                    break;
            }
        }
        catch { }
    }

    private static void OnElementPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var target = ResolveAnimatedTarget(fe);
        var visual = PrepareVisual(target);
        if (visual is null) return;

        var c = visual.Compositor;
        var easeOut = c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));
        try
        {
            AnimateScale(visual, Vector3.One, 170, easeOut);
            AnimateTranslation(visual, Vector3.Zero, 170, easeOut);
            AnimateRotation(visual, 0f, 190, easeOut);
        }
        catch { }
    }

    private static void OnElementPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var target = ResolveAnimatedTarget(fe);
        var visual = PrepareVisual(target);
        if (visual is null) return;

        var c = visual.Compositor;
        var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0.4f, 1f));
        try
        {
            AnimateScale(visual, new Vector3(0.90f, 0.90f, 1f), 90, ease);
        }
        catch { }
    }

    private static void OnElementPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var mode = (GetHoverEffect(fe) ?? string.Empty).Trim();
        var target = ResolveAnimatedTarget(fe);
        var visual = PrepareVisual(target);
        if (visual is null) return;

        var c = visual.Compositor;
        var springEase = c.CreateCubicBezierEasingFunction(new Vector2(0.18f, 1.35f), new Vector2(0.32f, 1.0f));
        try
        {
            float targetScale = string.Equals(mode, "reactemoji", StringComparison.OrdinalIgnoreCase) ? 1.24f : 1.08f;
            AnimateScale(visual, new Vector3(targetScale, targetScale, 1f), 160, springEase);
        }
        catch { }
    }

    private static void AnimateScale(Visual visual, Vector3 to, int ms, CompositionEasingFunction ease)
    {
        var anim = visual.Compositor.CreateVector3KeyFrameAnimation();
        anim.InsertKeyFrame(1.0f, to, ease);
        anim.Duration = TimeSpan.FromMilliseconds(ms);
        visual.StartAnimation("Scale", anim);
    }

    private static void AnimateTranslation(Visual visual, Vector3 to, int ms, CompositionEasingFunction ease)
    {
        var anim = visual.Compositor.CreateVector3KeyFrameAnimation();
        anim.InsertKeyFrame(1.0f, to, ease);
        anim.Duration = TimeSpan.FromMilliseconds(ms);
        visual.StartAnimation("Translation", anim);
    }

    private static void AnimateRotation(Visual visual, float degrees, int ms, CompositionEasingFunction ease)
    {
        var anim = visual.Compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(1.0f, degrees, ease);
        anim.Duration = TimeSpan.FromMilliseconds(ms);
        visual.StartAnimation("RotationAngleInDegrees", anim);
    }

    public static void AnimateSlideInFromRight(UIElement element, float distance = 36f, int durationMs = 240)
    {
        var visual = PrepareVisual(element);
        if (visual is null) return;
        try
        {
            var c = visual.Compositor;
            var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.10f, 0.90f), new Vector2(0.20f, 1.00f));

            var slide = c.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(0f, new Vector3(distance, 0f, 0f));
            slide.InsertKeyFrame(1f, Vector3.Zero, ease);
            slide.Duration = TimeSpan.FromMilliseconds(durationMs);

            var fade = c.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f, ease);
            fade.Duration = TimeSpan.FromMilliseconds((int)(durationMs * 0.8));

            visual.StartAnimation("Translation", slide);
            visual.StartAnimation("Opacity", fade);
        }
        catch { }
    }

    public static void AnimateSlideInFromTop(UIElement element, float distance = 14f, int durationMs = 200)
    {
        var visual = PrepareVisual(element);
        if (visual is null) return;
        try
        {
            var c = visual.Compositor;
            var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.10f, 0.90f), new Vector2(0.20f, 1.00f));

            var slide = c.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(0f, new Vector3(0f, -distance, 0f));
            slide.InsertKeyFrame(1f, Vector3.Zero, ease);
            slide.Duration = TimeSpan.FromMilliseconds(durationMs);

            var fade = c.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f, ease);
            fade.Duration = TimeSpan.FromMilliseconds((int)(durationMs * 0.85));

            visual.StartAnimation("Translation", slide);
            visual.StartAnimation("Opacity", fade);
        }
        catch { }
    }

    public static void AnimatePopIn(UIElement element, float startScale = 0.82f, int durationMs = 210, float offsetY = 6f)
    {
        var visual = PrepareVisual(element);
        if (visual is null) return;
        try
        {
            var c = visual.Compositor;
            var spring = c.CreateCubicBezierEasingFunction(new Vector2(0.14f, 1.18f), new Vector2(0.28f, 1.00f));
            var fadeEase = c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));

            var scale = c.CreateVector3KeyFrameAnimation();
            scale.InsertKeyFrame(0f, new Vector3(startScale, startScale, 1f));
            scale.InsertKeyFrame(1f, Vector3.One, spring);
            scale.Duration = TimeSpan.FromMilliseconds(durationMs);

            var slide = c.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(0f, new Vector3(0f, offsetY, 0f));
            slide.InsertKeyFrame(1f, Vector3.Zero, fadeEase);
            slide.Duration = TimeSpan.FromMilliseconds(durationMs);

            var fade = c.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f, fadeEase);
            fade.Duration = TimeSpan.FromMilliseconds((int)(durationMs * 0.75));

            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Translation", slide);
            visual.StartAnimation("Opacity", fade);
        }
        catch { }
    }

    public static void AnimateTabCrossFade(UIElement element, float slideY = 8f, int durationMs = 180)
    {
        var visual = PrepareVisual(element);
        if (visual is null) return;
        try
        {
            var c = visual.Compositor;
            var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.12f, 0.92f), new Vector2(0.24f, 1.00f));

            var slide = c.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(0f, new Vector3(0f, slideY, 0f));
            slide.InsertKeyFrame(1f, Vector3.Zero, ease);
            slide.Duration = TimeSpan.FromMilliseconds(durationMs);

            var fade = c.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f, ease);
            fade.Duration = TimeSpan.FromMilliseconds(durationMs);

            visual.StartAnimation("Translation", slide);
            visual.StartAnimation("Opacity", fade);
        }
        catch { }
    }

    public static void AnimateContextMenuOpen(UIElement reactionPill, UIElement actionsCard)
    {
        AnimatePopIn(reactionPill, startScale: 0.86f, durationMs: 220, offsetY: 8f);
        AnimatePopIn(actionsCard, startScale: 0.93f, durationMs: 210, offsetY: -8f);
    }

    public static void AnimateChevronRotation(UIElement icon, bool expanded)
    {
        var visual = PrepareVisual(icon);
        if (visual is null) return;
        try
        {
            var c = visual.Compositor;
            var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));
            AnimateRotation(visual, expanded ? 180f : 0f, 220, ease);
        }
        catch { }
    }

    public static void StartTypingDotsAnimation(params UIElement[] dots)
    {
        for (int i = 0; i < dots.Length; i++)
        {
            var visual = PrepareVisual(dots[i]);
            if (visual is null) continue;
            try
            {
                var c = visual.Compositor;
                var upEase = c.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
                var downEase = c.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0.0f), new Vector2(0.55f, 1.0f));
                var delay = TimeSpan.FromMilliseconds(i * 180);

                var bounce = c.CreateScalarKeyFrameAnimation();
                bounce.InsertKeyFrame(0.00f, 0f);
                bounce.InsertKeyFrame(0.20f, -4.5f, upEase);
                bounce.InsertKeyFrame(0.42f, 0f, downEase);
                bounce.InsertKeyFrame(1.00f, 0f);
                bounce.Duration = TimeSpan.FromMilliseconds(1200);
                bounce.DelayTime = delay;
                bounce.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                bounce.IterationBehavior = AnimationIterationBehavior.Forever;

                var pulse = c.CreateScalarKeyFrameAnimation();
                pulse.InsertKeyFrame(0.00f, 0.42f);
                pulse.InsertKeyFrame(0.20f, 1.00f, upEase);
                pulse.InsertKeyFrame(0.42f, 0.42f, downEase);
                pulse.InsertKeyFrame(1.00f, 0.42f);
                pulse.Duration = TimeSpan.FromMilliseconds(1200);
                pulse.DelayTime = delay;
                pulse.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                pulse.IterationBehavior = AnimationIterationBehavior.Forever;

                visual.StartAnimation("Translation.Y", bounce);
                visual.StartAnimation("Opacity", pulse);
            }
            catch { }
        }
    }

    public static void StopTypingDotsAnimation(params UIElement[] dots)
    {
        foreach (var dot in dots)
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(dot);
                visual.StopAnimation("Translation.Y");
                visual.StopAnimation("Opacity");
                visual.Opacity = 1f;
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
            }
            catch { }
        }
    }

    public static void StartMicPulseAnimation(UIElement mic)
    {
        var visual = PrepareVisual(mic);
        if (visual is null) return;
        try
        {
            var c = visual.Compositor;
            var ease = c.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0.0f), new Vector2(0.2f, 1.0f));
            var pulse = c.CreateScalarKeyFrameAnimation();
            pulse.InsertKeyFrame(0.00f, 0.45f);
            pulse.InsertKeyFrame(0.50f, 1.00f, ease);
            pulse.InsertKeyFrame(1.00f, 0.45f, ease);
            pulse.Duration = TimeSpan.FromMilliseconds(1100);
            pulse.IterationBehavior = AnimationIterationBehavior.Forever;
            visual.StartAnimation("Opacity", pulse);
        }
        catch { }
    }

    public static void StopMicPulseAnimation(UIElement mic)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(mic);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
        }
        catch { }
    }
}
