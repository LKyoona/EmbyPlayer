using System.Diagnostics;

namespace EmbyRemotePlayer.Components;

/// <summary>
/// 指针设备感知的阻尼滚动控制器。
/// 标准滚轮、高分辨率滚轮与触控板增量都汇入同一目标值，渲染循环以指数衰减逼近目标；
/// 速率无关的临界阻尼在 60/120/144Hz 显示器上表现一致，避免固定 150px 跳步。
/// 从 MainWindow 提取为独立组件，可被任何包含嵌套滚动容器的窗口复用。
/// </summary>
public sealed class SmoothScrollController
{
    private sealed class ScrollState
    {
        public double Target;
        public bool Horizontal;
        public bool Active;
    }

    private const double VerticalDipPerDelta = 0.70;
    private const double HorizontalDipPerDelta = 0.88;
    private const double DecayLambda = 19.0;
    private const double SnapThreshold = 0.35;

    private readonly Dictionary<ScrollViewer, ScrollState> _states = new();
    private readonly Stopwatch _stopwatch = new();
    private TimeSpan _lastRenderingTime;
    private bool _subscribed;

    public void Queue(ScrollViewer scroller, int wheelDelta, bool horizontal)
    {
        if (wheelDelta == 0 || scroller is null) return;
        if (!_states.TryGetValue(scroller, out var state))
        {
            state = new ScrollState();
            _states[scroller] = state;
        }

        var current = horizontal ? scroller.HorizontalOffset : scroller.VerticalOffset;
        var maximum = horizontal ? scroller.ScrollableWidth : scroller.ScrollableHeight;
        if (maximum <= 0) return;

        // Preserve raw delta so high-resolution devices naturally move in smaller increments.
        // A 120-delta mouse notch targets ~82 DIPs; Shift-horizontal is slightly stronger.
        var dipPerDelta = horizontal ? HorizontalDipPerDelta : VerticalDipPerDelta;
        var delta = -wheelDelta * dipPerDelta;
        var baseOffset = state.Active && state.Horizontal == horizontal ? state.Target : current;
        state.Horizontal = horizontal;
        state.Target = Math.Clamp(baseOffset + delta, 0, maximum);
        state.Active = true;

        if (!_subscribed)
        {
            _stopwatch.Restart();
            _lastRenderingTime = TimeSpan.Zero;
            CompositionTarget.Rendering += OnCompositionTargetRendering;
            _subscribed = true;
        }
    }

    private void OnCompositionTargetRendering(object? sender, EventArgs e)
    {
        var elapsed = _stopwatch.Elapsed;
        var dt = (elapsed - _lastRenderingTime).TotalSeconds;
        _lastRenderingTime = elapsed;

        if (dt <= 0 || dt > 0.1) dt = 0.016;

        // Rate-independent exponential decay: critically damped, smooth at 60/120/144Hz.
        var factor = 1.0 - Math.Exp(-DecayLambda * dt);

        var anyActive = false;
        foreach (var pair in _states.ToArray())
        {
            var scroller = pair.Key;
            var state = pair.Value;
            if (!state.Active || !scroller.IsLoaded) continue;

            var current = state.Horizontal ? scroller.HorizontalOffset : scroller.VerticalOffset;
            var maximum = state.Horizontal ? scroller.ScrollableWidth : scroller.ScrollableHeight;
            state.Target = Math.Clamp(state.Target, 0, Math.Max(0, maximum));
            var remaining = state.Target - current;
            if (Math.Abs(remaining) < SnapThreshold)
            {
                if (state.Horizontal) scroller.ScrollToHorizontalOffset(state.Target);
                else scroller.ScrollToVerticalOffset(state.Target);
                state.Active = false;
                continue;
            }

            var next = current + remaining * factor;
            if (state.Horizontal) scroller.ScrollToHorizontalOffset(next);
            else scroller.ScrollToVerticalOffset(next);
            anyActive = true;
        }

        if (!anyActive && _subscribed)
        {
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
            _subscribed = false;
            _stopwatch.Stop();
        }
    }
}
