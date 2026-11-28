using EmbyRemotePlayer.Models;
using EmbyRemotePlayer.Services;

namespace EmbyRemotePlayer.Views.Pages;

/// <summary>
/// 连接页：服务器列表 + 登录表单合一（取代旧版两个叠加面板）。
/// 列表态展示已保存服务器；登录态承载新增/编辑/重登，成功后经
/// <see cref="MainWindow.EnterApplicationAsync"/> 进入主区域。
/// </summary>
public partial class ConnectPage : UserControl
{
    public MainWindow Shell { get; set; } = null!;
    private ServerProfile? _editingProfile;

    public ConnectPage()
    {
        InitializeComponent();
    }

    public void ShowListState()
    {
        CancelOperation();
        ListState.Visibility = Visibility.Visible;
        LoginState.Visibility = Visibility.Collapsed;
        RefreshProfiles();
    }

    public bool IsLoginState => LoginState.Visibility == Visibility.Visible;

    public void RefreshProfiles()
    {
        var settings = Shell?.Settings;
        if (settings is null) return;
        ProfilesItemsControl.ItemsSource = settings.Profiles.OrderByDescending(p => p.LastConnectedAt).ToList();
        EmptyProfilesCard.Visibility = settings.Profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CancelOperation() => Shell?.CancelCurrentOperation();

    private void AddServerButton_Click(object sender, RoutedEventArgs e)
    {
        _editingProfile = null;
        DisplayNameTextBox.Text = string.Empty;
        ServerUrlTextBox.Text = string.Empty;
        UsernameTextBox.Text = string.Empty;
        PasswordInput.Password = string.Empty;
        AutoConnectCheckBox.IsChecked = (Shell?.Settings.Profiles.Count ?? 0) == 0;
        ShowLoginState(null);
    }

    private async void ConnectProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ServerProfile profile)
            await ConnectSavedProfileAsync(profile, silent: false);
    }

    private void EditProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is ServerProfile profile)
            PrepareLogin(profile, null);
    }

    private void DeleteProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ServerProfile profile) return;
        if (MessageBox.Show($"删除“{profile.FriendlyName}”及其本地登录凭据？", "删除服务器", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Shell.Profiles.DeleteProfile(Shell.Settings, profile);
        RefreshProfiles();
    }

    /// <summary>自动连接 / 点击“进入”：用保存的令牌直接建立会话。</summary>
    public async Task ConnectSavedProfileAsync(ServerProfile profile, bool silent)
    {
        var shell = Shell;
        var operationToken = shell.BeginOperation();
        var token = shell.Profiles.LoadToken(profile);
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(profile.UserId))
        {
            PrepareLogin(profile, silent ? null : "登录信息已失效，请重新输入密码。");
            return;
        }

        shell.ShowBusy("正在连接服务器…");
        try
        {
            // 先以保存的令牌建立会话再校验；页面切换由 EnterApplicationAsync 统一处理。
            var api = new EmbyApiClient(profile.ServerUrl, profile.DeviceId, shell.Settings.MaxStreamingBitrate);
            api.SetSession(token, profile.UserId, profile.ServerId);

            EmbyUser? user = null;
            try
            {
                using var validationTimeout = CancellationTokenSource.CreateLinkedTokenSource(operationToken);
                validationTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                user = await api.ValidateSessionAsync(validationTimeout.Token);
            }
            catch (OperationCanceledException) when (!operationToken.IsCancellationRequested)
            {
                // Some Emby deployments make /Users/{id} unexpectedly slow even while media APIs are healthy.
                // Do not block auto-connect indefinitely; the home requests will still validate the token.
                LogService.Warning("Saved-session validation exceeded 5 seconds; continuing with cached profile data.");
            }

            profile.UserName = user?.Name ?? profile.UserName;
            if (!string.IsNullOrWhiteSpace(user?.PrimaryImageTag))
                profile.UserPrimaryImageTag = user.PrimaryImageTag;
            profile.LastConnectedAt = DateTimeOffset.Now;
            shell.Profiles.Save(shell.Settings);

            shell.SwapApiClient(api);
            await shell.EnterApplicationAsync(profile);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.Warning("Saved profile connection failed.", ex);
            PrepareLogin(profile, silent ? "自动连接失败，请重新登录。" : ex.Message);
        }
        finally
        {
            shell.HideBusy();
        }
    }

    public void PrepareLogin(ServerProfile profile, string? error)
    {
        _editingProfile = profile;
        DisplayNameTextBox.Text = profile.DisplayName;
        ServerUrlTextBox.Text = profile.ServerUrl;
        UsernameTextBox.Text = profile.UserName;
        PasswordInput.Password = string.Empty;
        AutoConnectCheckBox.IsChecked = profile.AutoConnect;
        ShowLoginState(error);
    }

    private void ShowLoginState(string? error)
    {
        CancelOperation();
        ListState.Visibility = Visibility.Collapsed;
        LoginState.Visibility = Visibility.Visible;
        LoginErrorText.Text = error ?? string.Empty;
        LoginErrorText.Visibility = string.IsNullOrWhiteSpace(error) ? Visibility.Collapsed : Visibility.Visible;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (string.IsNullOrWhiteSpace(ServerUrlTextBox.Text)) ServerUrlTextBox.Focus();
            else PasswordInput.Focus();
        }));
    }

    private void BackToServersButton_Click(object sender, RoutedEventArgs e) => ShowListState();

    private async void LoginButton_Click(object sender, RoutedEventArgs e) => await LoginAsync();

    private async void PasswordInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        await LoginAsync();
    }

    private async Task LoginAsync()
    {
        var shell = Shell;
        var operationToken = shell.BeginOperation();
        LoginErrorText.Visibility = Visibility.Collapsed;
        if (string.IsNullOrWhiteSpace(ServerUrlTextBox.Text) || string.IsNullOrWhiteSpace(UsernameTextBox.Text))
        {
            ShowLoginError("请填写服务器地址和用户名。");
            return;
        }

        LoginButton.IsEnabled = false;
        LoginButton.Content = "正在登录…";
        try
        {
            var profile = _editingProfile ?? new ServerProfile();
            profile.DisplayName = DisplayNameTextBox.Text.Trim();
            profile.ServerUrl = ServerUrlTextBox.Text.Trim();
            profile.UserName = UsernameTextBox.Text.Trim();
            profile.AutoConnect = AutoConnectCheckBox.IsChecked == true;
            profile.DeviceId = string.IsNullOrWhiteSpace(profile.DeviceId) ? $"erp-{Guid.NewGuid():N}" : profile.DeviceId;

            var api = new EmbyApiClient(profile.ServerUrl, profile.DeviceId, shell.Settings.MaxStreamingBitrate);
            profile.ServerUrl = api.ServerBaseUri.ToString().TrimEnd('/');
            var auth = await api.AuthenticateAsync(profile.UserName, PasswordInput.Password, operationToken);
            PublicSystemInfo? info = null;
            try
            {
                using var infoTimeout = CancellationTokenSource.CreateLinkedTokenSource(operationToken);
                infoTimeout.CancelAfter(TimeSpan.FromSeconds(6));
                info = await api.GetPublicSystemInfoAsync(infoTimeout.Token);
            }
            catch (OperationCanceledException) when (!operationToken.IsCancellationRequested)
            {
                LogService.Warning("Public server info request timed out after successful login.");
            }
            catch (Exception ex)
            {
                LogService.Warning("Public server info request failed after successful login.", ex);
            }

            profile.ServerId = auth.ServerId ?? auth.User?.ServerId ?? info?.Id ?? string.Empty;
            profile.UserId = auth.User!.Id!;
            profile.UserName = auth.User.Name ?? profile.UserName;
            if (!string.IsNullOrWhiteSpace(auth.User.PrimaryImageTag))
                profile.UserPrimaryImageTag = auth.User.PrimaryImageTag;
            profile.ServerVersion = info?.Version;
            profile.LastConnectedAt = DateTimeOffset.Now;
            if (string.IsNullOrWhiteSpace(profile.DisplayName)) profile.DisplayName = info?.ServerName ?? profile.UserName + " 的 Emby";

            if (profile.AutoConnect)
            {
                foreach (var other in shell.Settings.Profiles.Where(item => item.ProfileId != profile.ProfileId))
                    other.AutoConnect = false;
            }
            shell.Profiles.SaveProfile(shell.Settings, profile, auth.AccessToken!);
            RefreshProfiles();

            shell.SwapApiClient(api);
            await shell.EnterApplicationAsync(profile);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.Warning("Login failed.", ex);
            ShowLoginError(ex.Message);
        }
        finally
        {
            LoginButton.IsEnabled = true;
            LoginButton.Content = "连接并登录";
        }
    }

    private void ShowLoginError(string message)
    {
        LoginErrorText.Text = message;
        LoginErrorText.Visibility = Visibility.Visible;
    }
}
