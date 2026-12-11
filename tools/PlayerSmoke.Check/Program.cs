using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;
using EmbyRemotePlayer.ViewModels;
using EmbyRemotePlayer.Views;
using EmbyRemotePlayer.Views.Pages;
using LibVLCSharp.Shared;

internal static class Program
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static int _checks;

    [STAThread]
    private static int Main(string[] args)
    {
        var streamMode = args.Length == 2 && args[0] == "--streams"
            && Uri.TryCreate(args[1], UriKind.Absolute, out var endpoint) && endpoint.IsLoopback;
        var interactive = args.Length == 2 && args[0] == "--interactive" && File.Exists(args[1]);
        if (!streamMode && !interactive && (args.Length != 1 || !File.Exists(args[0])))
        {
            Console.Error.WriteLine("Usage: dotnet run --project tools/PlayerSmoke.Check -- PATH_TO_LOCAL_VIDEO | --streams http://127.0.0.1:18983/ | --interactive PATH_TO_LOCAL_VIDEO");
            return 2;
        }
        var app = new EmbyRemotePlayer.App();
        // Loading App.xaml also schedules its StartupUri, which would open another shell
        // and auto-connect with saved settings. Load only the dictionaries used by WPF.
        foreach (var resource in new[] { "Themes/Palette.xaml", "Themes/Geometry.xaml", "Themes/Controls.xaml", "Themes/PlayerControls.xaml", "Views/MediaCardTemplates.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/EmbyRemotePlayer;component/{resource}")
            });
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var exitCode = 0;
        app.DispatcherUnhandledException += (_, e) =>
        {
            Console.Error.WriteLine(e.Exception);
            e.Handled = true;
            exitCode = 1;
            app.Dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background);
        };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                if (streamMode) await RunStreamsAsync(args[1]);
                else if (interactive) await RunInteractiveAsync(Path.GetFullPath(args[1]));
                else await RunAsync(Path.GetFullPath(args[0]));
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); exitCode = 1; }
            finally { app.Dispatcher.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Background); }
        }));
        // Populate application resources without executing Application.Run startup navigation.
        System.Windows.Threading.Dispatcher.Run();
        return exitCode;
    }

    private static async Task RunAsync(string path)
    {
        using var api = new EmbyApiClient("http://127.0.0.1:1", "player-smoke");
        var item = new EmbyItem { Id = "fixture", Name = "Playback smoke check", Type = "Movie", RunTimeTicks = TimeSpan.FromSeconds(45).Ticks };
        var source = new MediaSourceInfo { Id = "fixture-source", Container = "mp4", SupportsDirectPlay = true };
        var plan = new PlaybackPlan(item, source, "fixture-session", new Uri(path), null, 0, true, false, [source]);
        var window = new MainWindow { Title = "Player Smoke Check", ShowInTaskbar = false };
        // Never auto-connect using the desktop operator's Emby credentials during a smoke test.
        window.Loaded -= (RoutedEventHandler)window.GetType().GetMethod("MainWindow_Loaded", PrivateInstance)!.CreateDelegate(typeof(RoutedEventHandler), window);
        window.Show();
        window.WindowState = WindowState.Maximized;
        var saveAttempts = 0;
        var page = await PlayerPage.CreateAsync(api, plan, new AppSettings { HardwareDecoding = false, RememberPlaybackSpeed = false, PreferredVolume = 63 }, () =>
        {
            saveAttempts++;
            throw new IOException("test: settings store unavailable");
        }, default);
        page.Shell = window;
        SetField(window, "_playerPage", page);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Closed += (_, _) => closed.TrySetResult();
        page.Closed += (EventHandler)window.GetType().GetMethod("PlayerPage_Closed", PrivateInstance)!.CreateDelegate(typeof(EventHandler), window);
        Call(window, "PreparePlaybackWindow");
        Named<Grid>(window, "PlayerHost").Children.Add(page);
        Call(window, "EnsurePlayerOverlayVisible");
        var vm = (PlayerViewModel)page.DataContext;
        var vlc = Field<MediaPlayer>(page, "_mediaPlayer");
        await UntilAsync(() => vlc.Time > 250 && vm.IsPlaying, "local video clock advances in VLC");
        Check(window.WindowState == WindowState.Normal, "maximized browse opens windowed playback");

        KeyEventArgs KeyDown(Key key)
        {
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            Call(page, "HandlePlaybackKey", args);
            return args;
        }

        async Task ReleasePointerAsync(Button button)
        {
            button.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
            Check(button.Focus(), "WPF gives the clicked button keyboard focus");
            // Raise the routed release through the page's registered handler; no global input injection.
            Named<Grid>(page, "PlaybackSurface").RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent });
            var surface = Named<Grid>(page, "PlaybackSurface");
            await UntilAsync(() => surface.IsKeyboardFocused, "pointer release returns keyboard focus to the playback area");
        }

        var mute = Named<Button>(page, "MuteButton");
        InvokeClick(mute);
        await ReleasePointerAsync(mute);
        Check(vm.IsMuted && vm.Volume == 0, "mute button sets volume to zero");
        Check(KeyDown(Key.Space).Handled && vm.IsMuted && !vm.IsPlaying, "Space pauses without changing mute");
        await UntilAsync(() => vlc.State == VLCState.Paused, "VLC enters Paused");
        var pausedAt = vlc.Time;
        await Task.Delay(450);
        Check(Math.Abs(vlc.Time - pausedAt) <= 100, "media clock stops when paused");
        var seekForward = Named<Button>(page, "SeekForwardButton");
        Check(seekForward.Focus() && !KeyDown(Key.Tab).Handled
            && seekForward.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) && mute.IsKeyboardFocused,
            "native Tab traversal reaches the mute button");
        Check(KeyDown(Key.Return).Handled && !vm.IsMuted && vm.Volume == 63 && !vm.IsPlaying,
            "Enter activates the keyboard-selected mute button and leaves playback paused");
        var volume = Named<Slider>(page, "VolumeSlider");
        Check(volume.Focus() && !KeyDown(Key.Right).Handled, "keyboard-selected volume slider owns its arrow keys");
        page.Focus();
        InvokeClick(Named<Button>(page, "PlayPauseButton"));
        await UntilAsync(() => vm.IsPlaying && vlc.Time > pausedAt + 200, "play button resumes the same stream");
        InvokeClick(Named<Button>(page, "SeekForwardButton"));
        await UntilAsync(() => vlc.Time >= pausedAt + 8000, "forward seek moves the real media clock");
        await UntilAsync(() => !Field<bool>(page, "_seekCommitInProgress"), "forward seek completes");
        InvokeClick(Named<Button>(page, "SeekBackwardButton"));
        await UntilAsync(() => vlc.Time < pausedAt + 5000, "rewind moves the real media clock back");

        var settings = Named<Popup>(page, "SettingsHubPopup");
        InvokeClick(Named<Button>(page, "SettingsHubButton"));
        await UntilAsync(() => settings.IsOpen && Field<int>(vm, "_interactionDepth") == 1, "settings popup owns one interaction");
        var hub = Named<Border>(page, "HubSurface");
        await UntilAsync(() => hub.IsKeyboardFocusWithin && Keyboard.FocusedElement is Button { Tag: "speed" }, "opening settings focuses the first menu button");
        var mutedWhileInMenu = vm.IsMuted;
        var playingWhileInMenu = vm.IsPlaying;
        KeyDown(Key.M);
        Check(vm.IsMuted == mutedWhileInMenu, "open menu does not dispatch mute shortcut");
        Check(KeyDown(Key.Return).Handled && vm.IsPlaying == playingWhileInMenu, "Enter in the menu does not toggle playback");
        await UntilAsync(() => Named<ItemsControl>(page, "SubOptions").Visibility == Visibility.Visible,
            "Enter opens the focused menu row");
        await UntilAsync(() => hub.IsKeyboardFocusWithin && Keyboard.FocusedElement is Button, "submenu keeps keyboard focus");
        var beforeArrow = Keyboard.FocusedElement;
        var volumeBeforeArrow = vm.Volume;
        Check(KeyDown(Key.Down).Handled && !ReferenceEquals(beforeArrow, Keyboard.FocusedElement)
            && hub.IsKeyboardFocusWithin && vm.Volume == volumeBeforeArrow, "Down moves within the menu without changing playback volume");
        Check(KeyDown(Key.Escape).Handled, "Escape is owned by the settings popup");
        await UntilAsync(() => !settings.IsOpen && Field<int>(vm, "_interactionDepth") == 0 && Named<Grid>(page, "PlaybackSurface").IsKeyboardFocused,
            "popup dismissal returns interaction ownership and focus");
        var fullscreen = Named<Button>(page, "FullscreenButton");
        var topFullscreen = Named<Button>(page, "MaximizeRestoreButton");
        var before = fullscreen.ToolTip;
        InvokeClick(fullscreen);
        Check(vm.IsFullscreen && !Equals(fullscreen.ToolTip, before), "bottom button enters fullscreen and updates its label");
        Check(Equals(fullscreen.ToolTip, topFullscreen.ToolTip), "both fullscreen controls share state");
        await ReleasePointerAsync(fullscreen);
        var fullClock = vlc.Time;
        Check(KeyDown(Key.Right).Handled && vm.IsFullscreen, "Right arrow after mouse fullscreen does not activate its button");
        await UntilAsync(() => vlc.Time >= fullClock + 8000, "Right arrow after mouse fullscreen seeks forward");
        InvokeClick(topFullscreen);
        Check(!vm.IsFullscreen && Equals(fullscreen.ToolTip, before), "top button exits fullscreen and restores label");
        InvokeClick(fullscreen);
        InvokeClick(Named<Button>(page, "PlayerBackButton"));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Check(window.WindowState == WindowState.Maximized && !vm.IsFullscreen && !Named<Grid>(window, "PlayerHost").IsVisible,
            "return from fullscreen restores maximized browsing and unmounts player");
        Check(saveAttempts == 1, "return completes even though saving volume throws");

        var closedWindow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closedWindow.TrySetResult();
        var nextPage = await PlayerPage.CreateAsync(api, plan, new AppSettings { HardwareDecoding = false, RememberPlaybackSpeed = false }, () => { }, default);
        nextPage.Shell = window;
        SetField(window, "_playerPage", nextPage);
        nextPage.Closed += (EventHandler)window.GetType().GetMethod("PlayerPage_Closed", PrivateInstance)!.CreateDelegate(typeof(EventHandler), window);
        Call(window, "PreparePlaybackWindow");
        Named<Grid>(window, "PlayerHost").Children.Add(nextPage);
        Call(window, "EnsurePlayerOverlayVisible");
        await UntilAsync(() => Field<MediaPlayer>(nextPage, "_mediaPlayer").Time > 200, "player can reopen after return");
        window.Close();
        await closedWindow.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Check(!Named<Grid>(window, "PlayerHost").IsVisible, "closing the shell waits for player cleanup");
        Console.WriteLine($"PASS {_checks} assertions");
    }

    private static async Task RunInteractiveAsync(string path)
    {
        using var api = new EmbyApiClient("http://127.0.0.1:1", "player-interaction-check");
        var item = new EmbyItem { Id = "fixture", Name = "Interaction Fixture", Type = "Movie", RunTimeTicks = TimeSpan.FromSeconds(45).Ticks };
        var source = new MediaSourceInfo { Id = "fixture-source", Container = "mp4", SupportsDirectPlay = true };
        var plan = new PlaybackPlan(item, source, "fixture-session", new Uri(path), null, 0, true, false, [source]);
        var window = new MainWindow { Title = "Player Interaction Check" };
        window.Loaded -= (RoutedEventHandler)window.GetType().GetMethod("MainWindow_Loaded", PrivateInstance)!.CreateDelegate(typeof(RoutedEventHandler), window);
        window.Show();
        var page = await PlayerPage.CreateAsync(api, plan,
            new AppSettings { HardwareDecoding = false, RememberPlaybackSpeed = false, PreferredVolume = 0 }, () => { }, default);
        page.Shell = window;
        SetField(window, "_playerPage", page);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Closed += (_, _) => closed.TrySetResult();
        page.Closed += (EventHandler)window.GetType().GetMethod("PlayerPage_Closed", PrivateInstance)!.CreateDelegate(typeof(EventHandler), window);
        Call(window, "PreparePlaybackWindow");
        Named<Grid>(window, "PlayerHost").Children.Add(page);
        Call(window, "EnsurePlayerOverlayVisible");
        var vm = (PlayerViewModel)page.DataContext;
        var vlc = Field<MediaPlayer>(page, "_mediaPlayer");
        vlc.Paused += (_, _) => Console.WriteLine($"VLC paused event {Environment.TickCount64}");
        vlc.Playing += (_, _) => Console.WriteLine($"VLC playing event {Environment.TickCount64}");
        window.PreviewKeyDown += (_, e) => Console.WriteLine($"key {e.Key} {Environment.TickCount64}");
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(PlayerViewModel.IsPlaying) or nameof(PlayerViewModel.IsMuted) or nameof(PlayerViewModel.IsFullscreen))
                Console.WriteLine($"UI {e.PropertyName} playing={vm.IsPlaying} muted={vm.IsMuted} fullscreen={vm.IsFullscreen} {Environment.TickCount64}");
        };
        vm.KeepVisibleCheck = () => true;
        await UntilAsync(() => vm.IsPlaying && vlc.Time > 250, "interactive fixture playing");
        InvokeClick(Named<Button>(page, "PlayPauseButton"));
        Console.WriteLine($"INTERACTIVE READY pid={Environment.ProcessId}");
        try { await closed.Task.WaitAsync(TimeSpan.FromMinutes(4)); }
        finally { window.Close(); }
    }

    private static async Task RunStreamsAsync(string endpoint)
    {
        using var api = new EmbyApiClient(endpoint, "player-stream-smoke");
        api.SetSession("fixture-token", "fixture-user", "fixture-server");
        var window = new MainWindow { Title = "Player Stream Smoke Check", ShowInTaskbar = false };
        window.Loaded -= (RoutedEventHandler)window.GetType().GetMethod("MainWindow_Loaded", PrivateInstance)!.CreateDelegate(typeof(RoutedEventHandler), window);
        window.Show();

        foreach (var mode in new[] { "direct", "transcode" })
        {
            var item = new EmbyItem { Id = mode, Name = mode, Type = "Movie", RunTimeTicks = TimeSpan.FromSeconds(45).Ticks };
            var plan = api.CreatePlaybackPlan(item, await api.GetPlaybackInfoAsync(mode));
            var page = await PlayerPage.CreateAsync(api, plan,
                new AppSettings { HardwareDecoding = false, RememberPlaybackSpeed = false, PreferredVolume = 0 }, () => { }, default);
            page.Shell = window;
            var host = Named<Grid>(window, "PlayerHost");
            try
            {
                SetField(window, "_playerPage", page);
                Call(window, "PreparePlaybackWindow");
                host.Children.Add(page);
                Call(window, "EnsurePlayerOverlayVisible");
                var vlc = Field<MediaPlayer>(page, "_mediaPlayer");
                var vm = (PlayerViewModel)page.DataContext;
                await UntilAsync(() => vlc.Time > 250 && vm.IsPlaying, $"{mode}: VLC begins playing HTTP media");
                Check(Field<PlaybackMethod>(page, "_method") == (mode == "direct" ? PlaybackMethod.DirectPlay : PlaybackMethod.Transcode),
                    $"{mode}: negotiated route remains active");
                if (mode == "direct")
                {
                    var cache = Field<object>(page, "_cachedInput");
                    Check(cache != null, "direct: HTTP range cache remains active");
                    var bytesProperty = cache!.GetType().GetProperty("NetworkBytes")!;
                    var lengthProperty = cache.GetType().GetProperty("Length")!;
                    await UntilAsync(() => (long)bytesProperty.GetValue(cache)! == (long)lengthProperty.GetValue(cache)!,
                        "direct: small fixture is resident before testing network-free seeks");
                    var bytesBefore = (long)bytesProperty.GetValue(cache)!;
                    var clock = vlc.Time;
                    InvokeClick(Named<Button>(page, "SeekForwardButton"));
                    await UntilAsync(() => vlc.Time > clock + 8000 && !Field<bool>(page, "_seekCommitInProgress"), "direct: +10s seek advances clock");
                    InvokeClick(Named<Button>(page, "SeekBackwardButton"));
                    await UntilAsync(() => vlc.Time < clock + 5000 && !Field<bool>(page, "_seekCommitInProgress"), "direct: -10s seek returns clock");
                    Check(ReferenceEquals(cache, Field<object>(page, "_cachedInput")) && (long)bytesProperty.GetValue(cache)! == bytesBefore,
                        "direct: back-and-forth seek stays on the same stream without additional HTTP bytes");
                }
                else
                {
                    var initial = Field<int>(page, "_mediaGeneration");
                    InvokeClick(Named<Button>(page, "SeekForwardButton"));
                    await UntilAsync(() => Field<int>(page, "_mediaGeneration") > initial && Field<bool>(page, "_playingObserved")
                        && vm.PositionSeconds > 9 && vlc.Time > 150, "HLS: seek reopens timestamp stream and resumes the real clock");
                    Check(vm.PositionSeconds < 17, "HLS: absolute playhead holds near the requested time");
                }
                InvokeClick(Named<Button>(page, "PlayPauseButton"));
                await UntilAsync(() => vlc.State == VLCState.Paused, $"{mode}: pause is acknowledged");
                InvokeClick(Named<Button>(page, "PlayPauseButton"));
                await UntilAsync(() => vlc.State == VLCState.Playing, $"{mode}: resume is acknowledged");
            }
            finally
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                page.Closed += (_, _) => closed.TrySetResult();
                page.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
                host.Children.Remove(page);
                SetField(window, "_playerPage", null!);
            }
        }
        window.Close();
        Console.WriteLine($"PASS {_checks} streaming assertions");
    }

    private static T Named<T>(FrameworkElement element, string name) where T : class => (T)element.FindName(name)!;
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, PrivateInstance)!.GetValue(target)!;
    private static void SetField(object target, string name, object value) => target.GetType().GetField(name, PrivateInstance)!.SetValue(target, value);
    private static void Call(object target, string name, params object[] args) => target.GetType().GetMethod(name, PrivateInstance)!.Invoke(target, args);
    private static void InvokeClick(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        if (button.Command?.CanExecute(button.CommandParameter) == true) button.Command.Execute(button.CommandParameter);
    }

    private static async Task UntilAsync(Func<bool> condition, string description)
    {
        var end = DateTime.UtcNow.AddSeconds(8);
        while (!condition() && DateTime.UtcNow < end) await Task.Delay(40);
        Check(condition(), description);
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
        _checks++;
        Console.WriteLine($"PASS {description}");
    }
}
