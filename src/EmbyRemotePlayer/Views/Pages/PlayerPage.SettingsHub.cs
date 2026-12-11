using System.Windows;
using EmbyRemotePlayer.Models;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// 播放器「设置中心」面板（YouTube 式 Hub + 子面板钻取）：
/// 单一入口按钮弹出主面板，列出 播放速度 / 音轨 / 字幕 / 媒体版本（当前值 + 箭头），
/// 点行钻取到子列表（对勾选中态），选完即回主面板。
/// 底层仍驱动四个隐藏的 ComboBox——所有既有选择逻辑（轨道切换/版本切换/速度应用）零改动。
/// </summary>
public partial class PlayerPage
{
    private sealed record HubRow(string Kind, string Title, string Current, bool Enabled);
    private sealed record HubOption(string Display, bool Selected, int Index);

    private string? _hubSubKind;

    private void SettingsHubButton_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if (SettingsHubPopup.IsOpen)
        {
            CloseSettingsHub();
            return;
        }
        SetEpisodePanelOpen(false);
        BuildHub();
        SettingsHubPopup.IsOpen = true;
        ShowPlaybackChrome();

        // 右对齐锚定：面板右缘对齐入口按钮右缘
        SettingsHubPopup.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            try
            {
                if (SettingsHubPopup.Child is FrameworkElement child)
                    SettingsHubPopup.HorizontalOffset = Math.Min(0, SettingsHubButton.ActualWidth - child.ActualWidth + 6);
            }
            catch { }
        }));
    }

    private void CloseSettingsHub()
    {
        if (!SettingsHubPopup.IsOpen) return;
        SettingsHubPopup.IsOpen = false;
    }

    private void SettingsHubPopup_Opened(object? sender, EventArgs e)
    {
        _viewModel.BeginInteraction();
        FocusSettingsMenu();
    }

    private void SettingsHubPopup_Closed(object? sender, EventArgs e)
    {
        _viewModel.EndInteraction();
        _keyboardNavigatingControls = false;
        if (!_closing && IsVisible && (PlaybackSurface.IsKeyboardFocusWithin || HubSurface.IsKeyboardFocusWithin || Shell?.IsActive == true))
            PlaybackSurface.Focus();
    }

    private void FocusSettingsMenu()
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closing || !SettingsHubPopup.IsOpen || (HubSurface.IsKeyboardFocusWithin && Keyboard.FocusedElement is Button { IsVisible: true }))
                return;
            SettingsMenuButtons(HubSurface).FirstOrDefault()?.Focus();
        }));
    }

    private static IEnumerable<Button> SettingsMenuButtons(DependencyObject root)
    {
        if (root is UIElement { IsVisible: false }) yield break;
        if (root is Button button)
        {
            if (button.IsEnabled) yield return button;
            yield break;
        }
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in SettingsMenuButtons(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    private void HandleSettingsMenuNavigation(KeyEventArgs e)
    {
        var buttons = SettingsMenuButtons(HubSurface).ToList();
        if (buttons.Count == 0) return;
        var current = buttons.FindIndex(button => button.IsKeyboardFocused);
        if (current < 0)
        {
            buttons[0].Focus();
            return;
        }
        if (e.Key == Key.Return)
        {
            if (!e.IsRepeat) RaisePlayerButtonClick(buttons[current]);
            return;
        }
        var direction = e.Key == Key.Up ? -1 : 1;
        buttons[(current + direction + buttons.Count) % buttons.Count].Focus();
    }

    private void BuildHub()
    {
        _hubSubKind = null;
        HubTitle.Text = "播放设置";
        HubTitle.Visibility = Visibility.Visible;
        HubRows.Visibility = Visibility.Visible;
        SubHeaderRow.Visibility = Visibility.Collapsed;
        SubOptions.Visibility = Visibility.Collapsed;

        var rows = new List<HubRow> { new("speed", "播放速度", CurrentSpeedText(), true) };
        if (AudioTracksComboBox.Items.Count > 0)
            rows.Add(new("audio", "音轨", CurrentAudioText(), true));
        if (SubtitleTracksComboBox.Items.Count > 0)
            rows.Add(new("subs", "字幕", CurrentSubsText(), true));
        if (MediaVersionsComboBox.Items.Count > 1)
            rows.Add(new("version", "媒体版本", CurrentVersionText(), true));
        HubRows.ItemsSource = rows;
        if (SettingsHubPopup.IsOpen) FocusSettingsMenu();
    }

    private string CurrentSpeedText() => SpeedComboBox.Tag as string ?? "正常";
    private string CurrentAudioText() => (AudioTracksComboBox.SelectedItem as TrackOption)?.Name ?? "默认";
    private string CurrentSubsText() => (SubtitleTracksComboBox.SelectedItem as TrackOption)?.Name ?? "关闭";
    private string CurrentVersionText() => (MediaVersionsComboBox.SelectedItem as MediaSourceOption)?.Name ?? "默认";

    private void HubRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string kind) return;
        OpenHubSub(kind);
    }

    private void OpenHubSub(string kind)
    {
        _hubSubKind = kind;
        HubTitle.Visibility = Visibility.Collapsed;
        HubRows.Visibility = Visibility.Collapsed;
        SubHeaderRow.Visibility = Visibility.Visible;
        SubOptions.Visibility = Visibility.Visible;
        SubTitle.Text = kind switch
        {
            "speed" => "播放速度",
            "audio" => "音轨",
            "subs" => "字幕",
            "version" => "媒体版本",
            _ => string.Empty
        };

        System.Collections.IEnumerable items;
        System.Collections.IList? comboItems;
        Func<object, int, HubOption> map;
        switch (kind)
        {
            case "speed":
                comboItems = SpeedComboBox.Items;
                map = (o, i) => new HubOption(o.ToString() ?? string.Empty, ReferenceEquals(SpeedComboBox.SelectedItem, o), i);
                items = comboItems.Cast<SpeedOption>().Select(map).ToList();
                break;
            case "audio":
                comboItems = AudioTracksComboBox.Items;
                map = (o, i) => new HubOption(o.ToString() ?? string.Empty, ReferenceEquals(AudioTracksComboBox.SelectedItem, o), i);
                items = comboItems.Cast<TrackOption>().Select(map).ToList();
                break;
            case "subs":
                comboItems = SubtitleTracksComboBox.Items;
                map = (o, i) => new HubOption(o.ToString() ?? string.Empty, ReferenceEquals(SubtitleTracksComboBox.SelectedItem, o), i);
                items = comboItems.Cast<TrackOption>().Select(map).ToList();
                break;
            default:
                comboItems = MediaVersionsComboBox.Items;
                map = (o, i) => new HubOption(o.ToString() ?? string.Empty, ReferenceEquals(MediaVersionsComboBox.SelectedItem, o), i);
                items = comboItems.Cast<MediaSourceOption>().Select(map).ToList();
                break;
        }
        SubOptions.ItemsSource = items;
        FocusSettingsMenu();
    }

    private void SubBack_Click(object sender, RoutedEventArgs e)
    {
        BuildHub();
    }

    private void SubOption_Click(object sender, RoutedEventArgs e)
    {
        if (_closing) return;
        if ((sender as FrameworkElement)?.Tag is not string tag) return;
        var parts = tag.Split('|');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var index)) return;

        switch (parts[0])
        {
            case "speed": SpeedComboBox.SelectedIndex = index; break;
            case "audio": AudioTracksComboBox.SelectedIndex = index; break;
            case "subs": SubtitleTracksComboBox.SelectedIndex = index; break;
            case "version": MediaVersionsComboBox.SelectedIndex = index; break;
        }

        // 让子面板显示新的选中项再收起（切换版本是异步的，由其逻辑自行接管 UI）
        if (parts[0] != "version") BuildHub();
        else CloseSettingsHub();
        ShowPlaybackChrome();
    }
}
