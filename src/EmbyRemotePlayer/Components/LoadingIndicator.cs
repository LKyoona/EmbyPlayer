using System.Windows.Shapes;

namespace EmbyRemotePlayer.Components;

/// <summary>One quiet three-dot cadence; hidden controls own no animation clocks.</summary>
public sealed class LoadingIndicator : Viewbox
{
    private readonly Ellipse[] _dots = new Ellipse[3];
    private bool _subscribed;

    public LoadingIndicator()
    {
        IsHitTestVisible = false;
        Stretch = Stretch.Uniform;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        for (int i = 0; i < _dots.Length; i++)
        {
            var dot = new Ellipse
            {
                Width = 6, Height = 6, Margin = new Thickness(3, 5, 3, 5),
                Opacity = 0.45, RenderTransform = new TranslateTransform()
            };
            dot.SetResourceReference(Shape.FillProperty, "AccentBrush");
            _dots[i] = dot;
            row.Children.Add(dot);
        }
        Child = row;
        Loaded += (_, _) =>
        {
            if (!_subscribed)
            {
                SystemParameters.StaticPropertyChanged += OnSystemSettingChanged;
                _subscribed = true;
            }
            UpdateMotion();
        };
        Unloaded += (_, _) =>
        {
            SystemParameters.StaticPropertyChanged -= OnSystemSettingChanged;
            _subscribed = false;
            StopMotion();
        };
        IsVisibleChanged += (_, _) => UpdateMotion();
    }

    private void OnSystemSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
            Dispatcher.InvokeAsync(UpdateMotion);
    }

    private void StopMotion()
    {
        foreach (var dot in _dots)
        {
            dot.BeginAnimation(OpacityProperty, null);
            ((TranslateTransform)dot.RenderTransform).BeginAnimation(TranslateTransform.YProperty, null);
        }
    }

    private void UpdateMotion()
    {
        StopMotion();
        if (!IsLoaded || !IsVisible || !SystemParameters.ClientAreaAnimation) return;
        for (int i = 0; i < _dots.Length; i++)
        {
            var opacity = new DoubleAnimationUsingKeyFrames
            {
                BeginTime = TimeSpan.FromMilliseconds(i * 130),
                Duration = TimeSpan.FromMilliseconds(1200), RepeatBehavior = RepeatBehavior.Forever
            };
            opacity.KeyFrames.Add(new LinearDoubleKeyFrame(0.45, KeyTime.FromPercent(0)));
            opacity.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(0.25)));
            opacity.KeyFrames.Add(new EasingDoubleKeyFrame(0.45, KeyTime.FromPercent(0.55)));
            _dots[i].BeginAnimation(OpacityProperty, opacity);
            var lift = new DoubleAnimationUsingKeyFrames
            {
                BeginTime = TimeSpan.FromMilliseconds(i * 130),
                Duration = TimeSpan.FromMilliseconds(1200), RepeatBehavior = RepeatBehavior.Forever
            };
            lift.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(0)));
            lift.KeyFrames.Add(new EasingDoubleKeyFrame(-3, KeyTime.FromPercent(0.25), new SineEase { EasingMode = EasingMode.EaseInOut }));
            lift.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromPercent(0.55), new SineEase { EasingMode = EasingMode.EaseInOut }));
            ((TranslateTransform)_dots[i].RenderTransform).BeginAnimation(TranslateTransform.YProperty, lift);
        }
    }
}
