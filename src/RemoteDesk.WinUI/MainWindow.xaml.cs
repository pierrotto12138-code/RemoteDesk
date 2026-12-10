using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using RemoteDesk;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace RemoteDesk.WinUI
{
    public sealed partial class MainWindow : Window
    {
        private readonly CrossDeskHost _host = new CrossDeskHost();
        private readonly DispatcherQueueTimer _timer;
        private readonly DispatcherQueueTimer _updateTimer;
        private bool _updateBusy;
        private string? _pendingUpdatePath;
        private string? _pendingUpdateVersion;
        private string? _pendingUpdateNotes;
        private readonly WinForms.NotifyIcon _tray;
        private readonly List<QuickLaunchItem> _quickLaunch;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SystemParametersInfo(uint action, uint param, StringBuilder buffer, uint winIni);
        private HostSnapshot _snapshot = new HostSnapshot();
        private RemoteDeskEngineSnapshot _engine = new RemoteDeskEngineSnapshot();
        private bool _showPassword;
        private bool _settingsLoaded;
        private bool _configBusy;
        private bool _exiting;
        private readonly SavedDevices _deviceStore;
        private List<SavedDevice> _devices = new();
        private DeviceDetail? _detail;
        private Task _leavingDevice = Task.CompletedTask;
        private int _navigationVersion;

        public bool StartHidden { get; }

        public void ActivateFromSecondInstance()
        {
            AppWindow.Show();
            Activate();
        }

        public MainWindow() : this(Path.Combine(AppPaths.DataRoot, "devices.json")) { }

        internal MainWindow(string devicesPath)
        {
            InitializeComponent();
            _deviceStore = new SavedDevices(devicesPath);
            try
            {
                _devices = _deviceStore.Load();
                foreach (var device in _devices) AddDeviceEntry(device);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                AddDeviceButton.IsEnabled = false;
                ShowDeviceListMessage("无法读取已保存的设备，请检查设备列表文件和访问权限。");
            }
            Activated += (_, e) =>
            {
                if (e.WindowActivationState == WindowActivationState.Deactivated) _detail?.ReleaseInput();
            };
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1380, 1020));
            _quickLaunch = QuickLaunchStore.Load();
            RefreshQuickLaunch();
            LoadDesktopWallpaper();
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);
            AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            try
            {
                SystemBackdrop = new MicaBackdrop();
            }
            catch
            {
                // Mica is unavailable on older Windows builds; Fluent fallback stays.
            }
            StartHidden = SettingsStore.StartMinimized;
            Log.Info("WinUI ctor StartHidden=" + StartHidden);

            try
            {
                LaunchAtStartupCheck.IsChecked = SettingsStore.LaunchAtStartup;
                StartMinimizedCheck.IsChecked = SettingsStore.StartMinimized;
            }
            catch (Exception error)
            {
                Log.Exception(error, "读取启动设置");
            }
            _settingsLoaded = true;

            _tray = CreateTray();
            Log.Info("WinUI tray created");
            AppWindow.Closing += OnAppWindowClosing;
            if (StartHidden)
                AppWindow.Hide();

            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(8);
            _timer.Tick += (_, _) => RefreshState();
            _timer.Start();
            Closed += (_, _) => _timer.Stop();

            _updateTimer = DispatcherQueue.CreateTimer();
            _updateTimer.Interval = TimeSpan.FromHours(6);
            _updateTimer.Tick += async (_, _) => await AutoCheckUpdateAsync();
            _updateTimer.Start();
            Closed += (_, _) => _updateTimer.Stop();
            _ = AutoCheckUpdateAsync();

            RefreshState();
            PageScroll.ChangeView(null, 0, null, true);
            UpdateChannelBox.ItemsSource = new[] { "dev", "stable" };
            UpdateChannelBox.SelectedItem = SettingsStore.UpdateChannel;
            string pendingPath = SettingsStore.PendingUpdatePath;
            if (!string.IsNullOrWhiteSpace(pendingPath) && File.Exists(pendingPath))
            {
                _pendingUpdatePath = pendingPath;
                _pendingUpdateVersion = SettingsStore.PendingUpdateVersion;
                _pendingUpdateNotes = SettingsStore.PendingUpdateNotes;
            }
            RefreshUpdateUi();

            _ = LoadCrossDeskSettingsAsync();
        }

        private void ApplyAppIcon()
        {
            try
            {
                string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app-icon.ico");
                if (File.Exists(iconPath))
                    AppWindow.SetIcon(iconPath);
            }
            catch (Exception error)
            {
                Log.Exception(error, "设置窗口图标");
            }
        }

        private static Drawing.Icon LoadTrayIcon()
        {
            try
            {
                string path = Path.Combine(AppContext.BaseDirectory, "Assets", "app-icon.ico");
                return File.Exists(path) ? new Drawing.Icon(path) : Drawing.SystemIcons.Application;
            }
            catch
            {
                return Drawing.SystemIcons.Application;
            }
        }

        private WinForms.NotifyIcon CreateTray()
        {
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("打开 RemoteDesk", null, (_, _) => ShowFromTray());
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("退出", null, (_, _) => ExitApplication());

            var tray = new WinForms.NotifyIcon
            {
                Icon = LoadTrayIcon(),
                Text = "RemoteDesk",
                Visible = true,
                ContextMenuStrip = menu
            };
            tray.DoubleClick += (_, _) => ShowFromTray();
            return tray;
        }

        private void ShowFromTray()
        {
            AppWindow.Show();
            Activate();
        }

        private async void ExitApplication()
        {
            if (_exiting) return;
            _exiting = true;
            if (_detail != null) await _detail.LeaveAsync();
            await _leavingDevice;
            _tray.Visible = false;
            _tray.Dispose();
            Close();
            Application.Current.Exit();
        }

        private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
        {
            if (_exiting)
                return;
            args.Cancel = true;
            _detail?.ReleaseInput();
            AppWindow.Hide();
        }

        private async void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
        {
            if (PageScroll == null || RemotePage == null) return;
            int version = ++_navigationVersion;
            if (_detail != null)
            {
                _leavingDevice = _detail.LeaveAsync();
                RemotePage.Content = null;
                _detail = null;
            }
            var selected = (sender.SelectedItem as NavigationViewItem)?.Tag;
            bool remote = selected is SavedDevice;
            RemotePage.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
            PageScroll.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
            string tag = selected as string ?? (remote ? "" : "home");
            bool home = tag == "home";
            bool settings = tag == "settings";
            bool all = tag == "all";
            bool assist = tag == "assist";
            bool favorites = tag == "favorites";

            HomePanel.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
            SettingsPanel.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
            AllDevicesPanel.Visibility = all ? Visibility.Visible : Visibility.Collapsed;
            AssistPanel.Visibility = assist ? Visibility.Visible : Visibility.Collapsed;
            FavoritesPanel.Visibility = favorites ? Visibility.Visible : Visibility.Collapsed;

            if (settings || assist || all)
                RefreshState();
            PageScroll.ChangeView(null, 0, null, true);
            if (selected is SavedDevice device)
            {
                await _leavingDevice;
                if (_exiting || version != _navigationVersion) return;
                var view = new DeviceDetail(device, () => _engine.DeviceId);
                view.RemoveRequested += (_, _) => RemoveDeviceAsync(device);
                RemotePage.Content = _detail = view;
            }
        }

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            RefreshState();
        }

        private NavigationViewItem AddDeviceEntry(SavedDevice device)
        {
            var item = new NavigationViewItem { Content = device.Name, Tag = device, Icon = new FontIcon { Glyph = "\uE7F4" } };
            ToolTipService.SetToolTip(item, device.Name + " · " + device.Id);
            Nav.MenuItems.Insert(Nav.MenuItems.IndexOf(AllDevicesNav), item);
            var label = new StackPanel { Spacing = 3 };
            label.Children.Add(new TextBlock { Text = device.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            label.Children.Add(new TextBlock { Text = "设备 ID  " + device.Id, Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"] });
            var row = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(18, 12, 18, 12), Tag = device };
            row.Click += (_, _) => Nav.SelectedItem = item;
            SavedDeviceRows.Children.Add(row);
            return item;
        }

        private void ShowDeviceListMessage(string text)
        {
            DeviceListMessage.Text = text;
            DeviceListMessage.Visibility = Visibility.Visible;
        }

        private bool SaveDeviceList(List<SavedDevice> next)
        {
            try { _deviceStore.Save(next); _devices = next; return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { return false; }
        }

        private void AddDevice_Click(object sender, RoutedEventArgs e)
        {
            string id = NewDeviceId.Text.Trim(), name = NewDeviceName.Text.Trim();
            if (!SavedDevice.ValidId(id)) { ShowDeviceListMessage("请输入 9 位数字设备 ID。"); return; }
            if (id == _engine.DeviceId) { ShowDeviceListMessage("这台电脑已在「我的设备」中。"); return; }
            if (_devices.Exists(d => d.Id == id)) { ShowDeviceListMessage("这个设备 ID 已添加，可在设备列表中打开。"); return; }
            var device = new SavedDevice(id, name.Length == 0 ? "电脑 " + id : name);
            if (!SaveDeviceList(new List<SavedDevice>(_devices) { device }))
            { ShowDeviceListMessage("保存失败，请检查磁盘和访问权限后重试。"); return; }
            DeviceListMessage.Visibility = Visibility.Collapsed;
            NewDeviceId.Text = NewDeviceName.Text = "";
            Nav.SelectedItem = AddDeviceEntry(device);
        }

        private async void RemoveDeviceAsync(SavedDevice device)
        {
            var dialog = new ContentDialog { Title = "移除设备？", Content = "从我的设备中移除「" + device.Name + "」。",
                PrimaryButtonText = "移除", CloseButtonText = "取消", XamlRoot = Content.XamlRoot };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (!SaveDeviceList(_devices.FindAll(d => d.Id != device.Id)))
            { await ShowMessageAsync("移除失败", "无法保存设备列表，请检查磁盘和访问权限。"); return; }
            var item = Nav.MenuItems.OfType<NavigationViewItem>().First(i => Equals(i.Tag, device));
            Nav.SelectedItem = AllDevicesNav;
            Nav.MenuItems.Remove(item);
            SavedDeviceRows.Children.Remove(SavedDeviceRows.Children.OfType<Button>().First(b => Equals(b.Tag, device)));
        }

        private void OpenSettings_Click(object sender, RoutedEventArgs e)
        {
            foreach (object entry in Nav.FooterMenuItems)
            {
                if (entry is NavigationViewItem item &&
                    string.Equals(item.Tag?.ToString(), "settings", StringComparison.Ordinal))
                {
                    Nav.SelectedItem = item;
                    return;
                }
            }
        }

        private async void EditDeviceName_Click(object sender, RoutedEventArgs e)
        {
            var box = new TextBox
            {
                Text = SettingsStore.DeviceName,
                PlaceholderText = Environment.MachineName,
                SelectionStart = 0
            };
            var dialog = new ContentDialog
            {
                Title = "修改设备名称",
                Content = box,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = Content.XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
            string name = (box.Text ?? "").Trim();
            SettingsStore.DeviceName = name;
            RefreshState();
        }

        private async void FeatureUnavailable_Click(object sender, RoutedEventArgs e)
        {
            await ShowMessageAsync("暂不可用", "该功能需要会话通道接入，当前版本暂不可用。");
        }

        private async void MoreTools_Click(object sender, RoutedEventArgs e)
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(CreateToolRow("文件传输", "在两端浏览和传输文件"));
            panel.Children.Add(CreateToolRow("观看模式", "只读观看远端桌面"));
            panel.Children.Add(CreateToolRow("终端", "打开远端终端会话"));
            panel.Children.Add(CreateToolRow("端口映射", "管理本机到远端的端口转发"));
            panel.Children.Add(CreateToolRow("远程电源", "重启或关闭远端设备"));
            var sasButton = new Button
            {
                Content = "发送 Ctrl+Alt+Del",
                Style = (Style)Application.Current.Resources["RowButton"],
                Width = 180,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 0)
            };
            sasButton.Click += SendSas_Click;
            panel.Children.Add(sasButton);
            var dialog = new ContentDialog
            {
                Title = "更多工具",
                Content = panel,
                CloseButtonText = "关闭",
                XamlRoot = Content.XamlRoot
            };
            await dialog.ShowAsync();
        }

        private async void SendSas_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new ContentDialog
            {
                Title = "发送 Ctrl+Alt+Del",
                Content = "将通过 RemoteDesk 服务向本机安全桌面发送 SAS。继续吗？",
                PrimaryButtonText = "发送",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
            string response = await Task.Run(() => RemoteDeskEngineClient.SendSas());
            if (!response.Contains("\"ok\":true"))
                await ShowMessageAsync("发送失败", "SAS 发送失败：" + response);
        }

        private static Border CreateToolRow(string title, string description)
        {
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            text.Children.Add(new TextBlock
            {
                Text = description + " · 会话通道接入后开放",
                FontSize = 12,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x5E, 0x67, 0x75))
            });
            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var icon = new FontIcon { Glyph = "\uE8B7", FontSize = 18 };
            Grid.SetColumn(text, 1);
            grid.Children.Add(icon);
            grid.Children.Add(text);
            return new Border
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xF6, 0xF8, 0xFB)),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x14, 0x00, 0x00, 0x00)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 12, 14, 12),
                Child = grid
            };
        }

        private void LoadDesktopWallpaper()
        {
            try
            {
                var buffer = new StringBuilder(1024);
                const uint SpiGetDesktopWallpaper = 0x0073;
                if (!SystemParametersInfo(SpiGetDesktopWallpaper, (uint)buffer.Capacity, buffer, 0))
                    return;
                string path = buffer.ToString().Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    return;
                HeroImageBrush.ImageSource = new BitmapImage(new Uri(path));
            }
            catch (Exception error)
            {
                RemoteDesk.Log.Exception(error, "读取桌面壁纸");
            }
        }

        private void RefreshQuickLaunch()
        {
            QuickLaunchItemsPanel.Children.Clear();
            foreach (QuickLaunchItem item in _quickLaunch)
            {
                var button = new Button
                {
                    Height = 48,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Tag = item,
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            new FontIcon { Glyph = "\uE8A5", FontSize = 16 },
                            new TextBlock { Text = item.Name, VerticalAlignment = VerticalAlignment.Center }
                        }
                    }
                };
                button.Click += QuickLaunchItem_Click;
                QuickLaunchItemsPanel.Children.Add(button);
            }
        }

        private async void QuickLaunchAdd_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".exe");
                picker.FileTypeFilter.Add(".lnk");
                picker.FileTypeFilter.Add(".bat");
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(this));
                Windows.Storage.StorageFile file = await picker.PickSingleFileAsync();
                if (file == null)
                    return;
                _quickLaunch.Add(new QuickLaunchItem
                {
                    Name = Path.GetFileNameWithoutExtension(file.Path),
                    Target = file.Path
                });
                QuickLaunchStore.Save(_quickLaunch);
                RefreshQuickLaunch();
            }
            catch (Exception error)
            {
                RemoteDesk.Log.Exception(error, "添加快捷启动");
                await ShowMessageAsync("添加失败", "无法添加该应用，请检查路径和权限。");
            }
        }

        private void QuickLaunchItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || button.Tag is not QuickLaunchItem item)
                return;
            try
            {
                Process.Start(new ProcessStartInfo(item.Target)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(item.Target) ?? ""
                });
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception ||
                                          error is IOException || error is InvalidOperationException)
            {
                RemoteDesk.Log.Exception(error, "启动快捷项");
                _ = ShowMessageAsync("启动失败", "无法启动：" + item.Name);
            }
        }

        private void RefreshState()
        {
            _snapshot = _host.Inspect();
            _engine = RemoteDeskEngineClient.Inspect();

            string deviceId = string.IsNullOrEmpty(_engine.DeviceId) ? "未获取" : _engine.DeviceId;
            string password = string.IsNullOrEmpty(_engine.Password)
                ? "未获取"
                : (_showPassword ? _engine.Password : "••••••");

            SettingsDeviceIdText.Text = deviceId;
            SettingsPasswordText.Text = password;
            if (_engine.Online)
            {
                EngineStateDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x0E, 0x7A, 0x3E));
            }
            else if (_engine.Available)
            {
                EngineStateDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x5E, 0x67, 0x75));
            }
            else
            {
                EngineStateDot.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C));
            }
            ToolTipService.SetToolTip(EngineStatePill, _engine.StatusText);
            EngineStatusText.Text = _engine.StatusText;
            AllDeviceIdText.Text = "设备 ID " + deviceId;
            AssistDeviceIdText.Text = deviceId;
            AssistPasswordText.Text = password;
            bool serviceRunning = _snapshot.ServiceStatus.Contains("运行");
            ServiceSelfCheckText.Text = serviceRunning ? "自检通过" : "自检未通过";
            AssistSelfCheckText.Text = serviceRunning ? "自检通过" : "自检未通过";
            ServiceStatusText.Text = _snapshot.ServiceStatus;
            ServiceVersionText.Text = _snapshot.Version ?? "";
            PathText.Text = string.IsNullOrEmpty(_snapshot.ExecutablePath)
                ? "未检测到 RemoteDesk 服务。"
                : "RemoteDesk 服务已安装。";
            NetworkText.Text = NetworkInfo.Summary();

            HomeDeviceNameText.Text = SettingsStore.DeviceName;
            HomeDeviceIdText.Text = "设备 ID  " + deviceId;
        }

        private void TogglePassword_Click(object sender, RoutedEventArgs e)
        {
            _showPassword = !_showPassword;
            RefreshState();
        }

        private void CopyDevice_Click(object sender, RoutedEventArgs e)
        {
            CopyText(_engine.DeviceId);
        }

        private void CopyAssistInfo_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_engine.DeviceId))
                return;
            CopyText("设备 ID: " + _engine.DeviceId + Environment.NewLine +
                     "密码: " + (_engine.Password ?? ""));
        }

        private void CopyPassword_Click(object sender, RoutedEventArgs e)
        {
            CopyText(_engine.Password);
        }


        private async Task LoadCrossDeskSettingsAsync()
        {
            if (_configBusy)
                return;
            CrossDeskSettingsNote.Text = "正在读取 RemoteDesk 配置…";
            string json = await Task.Run(() => RemoteDeskEngineClient.GetConfig());
            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                JsonElement root = document.RootElement;
                if (!root.TryGetProperty("ok", out JsonElement ok) || !ok.GetBoolean())
                {
                    CrossDeskSettingsNote.Text = "无法读取 RemoteDesk 配置。";
                    return;
                }
                JsonElement config = root.GetProperty("config");
                PrivacyScreenToggle.IsOn = JsonBool(config, "enable_privacy_screen", false);
                PrivacyBlackToggle.IsOn = JsonBool(config, "privacy_black_screen", false);
                PrivacyUnlockToggle.IsOn = JsonBool(config, "privacy_local_unlock_allowed", true);
                LockOnDisconnectToggle.IsOn = JsonBool(config, "lock_on_disconnect", false);
                MouseSensitivitySlider.Value = JsonInt(config, "mouse_sensitivity_percent", 100);
                FileTransferPathBox.Text = JsonString(config, "file_transfer_save_path", "");
                CrossDeskSettingsNote.Text = "已读取；修改后需要应用并重启 RemoteDesk 服务。";
            }
            catch (JsonException)
            {
                CrossDeskSettingsNote.Text = "RemoteDesk 配置格式无法识别。";
            }
        }

        private static bool JsonBool(JsonElement config, string key, bool fallback)
        {
            if (!config.TryGetProperty(key, out JsonElement value))
                return fallback;
            return string.Equals(value.GetString(), "true", StringComparison.OrdinalIgnoreCase);
        }

        private static int JsonInt(JsonElement config, string key, int fallback)
        {
            if (!config.TryGetProperty(key, out JsonElement value))
                return fallback;
            int result;
            return int.TryParse(value.GetString(), out result) ? result : fallback;
        }

        private static string JsonString(JsonElement config, string key, string fallback)
        {
            if (!config.TryGetProperty(key, out JsonElement value))
                return fallback;
            return value.GetString() ?? fallback;
        }

        private void MouseSensitivity_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (MouseSensitivityValue != null)
                MouseSensitivityValue.Text = ((int)Math.Round(e.NewValue)) + "%";
        }

        private void ReloadCrossDeskSettings_Click(object sender, RoutedEventArgs e)
        {
            _ = LoadCrossDeskSettingsAsync();
        }

        private async void ApplyCrossDeskSettings_Click(object sender, RoutedEventArgs e)
        {
            if (_configBusy)
                return;

            var dialog = new ContentDialog
            {
                Title = "应用 RemoteDesk 设置",
                Content = "需要停止并重启 RemoteDesk 服务，当前远程会话会断开。继续吗？",
                PrimaryButtonText = "应用",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;

            _configBusy = true;
            ApplyCrossDeskSettingsButton.IsEnabled = false;
            bool stopped = false;
            string? failure = null;
            try
            {
                CrossDeskSettingsNote.Text = "正在停止 RemoteDesk 服务…";
                ServiceCommandResult stop = await Task.Run(() => _host.StopService());
                if (!stop.Success)
                {
                    failure = "停止服务失败：" + stop.Message;
                    return;
                }
                stopped = true;

                CrossDeskSettingsNote.Text = "正在写入 RemoteDesk 配置…";
                var toggles = new[]
                {
                    new { Key = "enable_privacy_screen", Value = PrivacyScreenToggle.IsOn },
                    new { Key = "privacy_black_screen", Value = PrivacyBlackToggle.IsOn },
                    new { Key = "privacy_local_unlock_allowed", Value = PrivacyUnlockToggle.IsOn },
                    new { Key = "lock_on_disconnect", Value = LockOnDisconnectToggle.IsOn }
                };
                foreach (var toggle in toggles)
                {
                    string response = await Task.Run(() =>
                        RemoteDeskEngineClient.SetConfig(toggle.Key, toggle.Value));
                    if (!response.Contains("\"ok\":true"))
                    {
                        failure = "保存失败：" + response;
                        return;
                    }
                }

                string sensitivity = await Task.Run(() =>
                    RemoteDeskEngineClient.SetConfig("mouse_sensitivity_percent",
                        (int)Math.Round(MouseSensitivitySlider.Value)));
                if (!sensitivity.Contains("\"ok\":true"))
                    failure = "保存失败：" + sensitivity;
            }
            catch (Exception error)
            {
                Log.Exception(error, "应用 RemoteDesk 设置");
                failure = "应用设置失败。";
            }
            finally
            {
                if (stopped)
                {
                    CrossDeskSettingsNote.Text = "正在启动 RemoteDesk 服务…";
                    ServiceCommandResult start = await Task.Run(() => _host.StartService());
                    CrossDeskSettingsNote.Text = failure != null
                        ? failure + " 服务已重启。"
                        : start.Success
                            ? "设置已应用，RemoteDesk 服务已重启。"
                            : "设置已写入，但服务启动失败：" + start.Message;
                    RefreshState();
                }
                else if (failure != null)
                {
                    CrossDeskSettingsNote.Text = failure;
                }
                _configBusy = false;
                ApplyCrossDeskSettingsButton.IsEnabled = true;
            }
        }

        private async void BrowseFileTransferPath_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    WinRT.Interop.WindowNative.GetWindowHandle(this));
                Windows.Storage.StorageFolder folder = await picker.PickSingleFolderAsync();
                if (folder != null)
                    FileTransferPathBox.Text = folder.Path;
            }
            catch (Exception error)
            {
                Log.Exception(error, "选择文件接收目录");
                FileTransferPathNote.Text = "无法打开目录选择器。";
            }
        }

        private async void ApplyFileTransferPath_Click(object sender, RoutedEventArgs e)
        {
            if (_configBusy)
                return;
            var dialog = new ContentDialog
            {
                Title = "应用文件接收目录",
                Content = "需要停止并重启 RemoteDesk 服务，当前远程会话会断开。继续吗？",
                PrimaryButtonText = "应用",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;

            _configBusy = true;
            bool stopped = false;
            string? failure = null;
            try
            {
                FileTransferPathNote.Text = "正在停止 RemoteDesk 服务…";
                ServiceCommandResult stop = await Task.Run(() => _host.StopService());
                if (!stop.Success)
                {
                    failure = "停止服务失败：" + stop.Message;
                    return;
                }
                stopped = true;
                FileTransferPathNote.Text = "正在保存目录…";
                string response = await Task.Run(() =>
                    RemoteDeskEngineClient.SetConfig("file_transfer_save_path",
                        (FileTransferPathBox.Text ?? "").Trim()));
                if (!response.Contains("\"ok\":true"))
                    failure = "保存失败：" + response;
            }
            catch (Exception error)
            {
                Log.Exception(error, "应用文件接收目录");
                failure = "应用失败。";
            }
            finally
            {
                if (stopped)
                {
                    FileTransferPathNote.Text = "正在启动 RemoteDesk 服务…";
                    ServiceCommandResult start = await Task.Run(() => _host.StartService());
                    FileTransferPathNote.Text = failure != null
                        ? failure + " 服务已重启。"
                        : start.Success
                            ? "目录已保存，RemoteDesk 服务已重启。"
                            : "目录已保存，但服务启动失败：" + start.Message;
                    RefreshState();
                }
                else if (failure != null)
                {
                    FileTransferPathNote.Text = failure;
                }
                _configBusy = false;
            }
        }

        private async void ChangePassword_Click(object sender, RoutedEventArgs e)
        {
            var box = new PasswordBox
            {
                PlaceholderText = "6 位英文字母或数字",
                MaxLength = 6
            };
            var error = new TextBlock
            {
                Text = "密码必须是 6 位英文字母或数字。",
                Visibility = Visibility.Collapsed,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C))
            };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(box);
            panel.Children.Add(error);
            var dialog = new ContentDialog
            {
                Title = "修改连接密码",
                Content = panel,
                PrimaryButtonText = "提交",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                IsPrimaryButtonEnabled = false,
                XamlRoot = Content.XamlRoot
            };
            box.PasswordChanged += (_, __) =>
            {
                string current = box.Password ?? "";
                bool valid = System.Text.RegularExpressions.Regex.IsMatch(
                    current, "^[A-Za-z0-9]{6}$");
                dialog.IsPrimaryButtonEnabled = valid;
                error.Visibility = !valid && current.Length > 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;

            string password = box.Password ?? "";
            if (!System.Text.RegularExpressions.Regex.IsMatch(password, "^[A-Za-z0-9]{6}$"))
                return;

            string response = await Task.Run(() => RemoteDeskEngineClient.ChangePassword(password));
            CrossDeskSettingsNote.Text = response.Contains("\"ok\":true")
                ? "密码修改请求已提交，等待服务端确认。"
                : "修改失败：" + response;
        }

        private async Task ShowMessageAsync(string title, string message)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = "关闭",
                XamlRoot = Content.XamlRoot
            };
            await dialog.ShowAsync();
        }

        private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            // 已经下载好就直接装，不再重复检查
            if (_pendingUpdatePath != null && File.Exists(_pendingUpdatePath))
            {
                InstallPending();
                return;
            }

            string source = string.IsNullOrWhiteSpace(SettingsStore.UpdateManifestUrl)
                ? UpdateService.DefaultSource
                : SettingsStore.UpdateManifestUrl;
            SettingsStore.UpdateManifestUrl = source;

            UpdateNote.Text = "正在检查更新…";
            if (_updateBusy) return;
            _updateBusy = true;
            try
            {
                UpdateCheck check = await UpdateService.CheckAsync(source, SettingsStore.UpdateChannel);
                if (!check.IsNewer)
                {
                    UpdateNote.Text = "已是最新版本 " + UpdateService.CurrentVersion + "。";
                    return;
                }

                string sizeHint = check.Delta != null
                    ? "（增量更新，约 " + Math.Max(1, check.Delta.Size / 1024 / 1024) + " MB）"
                    : "（完整安装包）";
                var dialog = new ContentDialog
                {
                    Title = "发现新版本 " + check.Manifest.Version,
                    Content = (string.IsNullOrWhiteSpace(check.Manifest.Notes)
                        ? "是否下载并安装？"
                        : check.Manifest.Notes) + "\n\n" + sizeHint,
                    PrimaryButtonText = "下载并安装",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = Content.XamlRoot
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                    return;

                if (check.Delta != null)
                {
                    UpdateNote.Text = "正在下载增量更新…";
                    string archive = await UpdateService.DownloadAsync(check.Delta.Url, check.Delta.Sha256, BeginProgress());
                    UpdateNote.Text = "正在应用增量更新（会短暂重启本机服务）…";
                    Process.Start(new ProcessStartInfo(UpdateService.MaintenanceExe, "--apply-delta \"" + archive + "\"")
                    {
                        UseShellExecute = true,
                        Verb = "runas"
                    });
                }
                else
                {
                    UpdateNote.Text = "正在下载完整安装包…";
                    string installer = await UpdateService.DownloadAsync(check.Manifest.Installer, check.Manifest.Sha256, BeginProgress());
                    UpdateNote.Text = "正在启动安装程序…";
                    Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true });
                }
                EndProgress();
                await Task.Delay(500);
                ExitApplication();
                return;
            }
            catch (InvalidOperationException error)
            {
                UpdateNote.Text = error.Message switch
                {
                    "update_source_empty" => "请先填写更新清单地址。",
                    "update_manifest_invalid" => "更新清单格式无效。",
                    "update_checksum_mismatch" => "安装包校验失败，已阻止安装。",
                    _ => "检查更新失败：" + error.Message
                };
            }
            catch (Exception error)
            {
                Log.Exception(error, "检查更新");
                UpdateNote.Text = "检查更新失败，请检查网络或更新源。";
            }
            finally
            {
                EndProgress();
                _updateBusy = false;
            }
        }

        /// <summary>下载进度：先不确定态，拿到总长度后切成百分比。</summary>
        private IProgress<double> BeginProgress()
        {
            UpdateProgress.Visibility = Visibility.Visible;
            UpdateProgress.IsIndeterminate = true;
            UpdateProgress.Value = 0;
            return new Progress<double>(value =>
            {
                if (value < 0.01) return;
                UpdateProgress.IsIndeterminate = false;
                UpdateProgress.Value = Math.Round(value * 100);
                UpdateNote.Text = "正在下载… " + Math.Round(value * 100) + "%";
            });
        }

        private void EndProgress()
        {
            UpdateProgress.IsIndeterminate = false;
            UpdateProgress.Visibility = Visibility.Collapsed;
            UpdateProgress.Value = 0;
        }

        private void UpdateChannel_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (UpdateChannelBox.SelectedItem is string channel)
            {
                SettingsStore.UpdateChannel = channel;
                UpdateNote.Text = string.Empty;
            }
        }

        /// <summary>有待安装的更新包时，按钮变成「立即更新」。</summary>
        private void RefreshUpdateUi()
        {
            if (_pendingUpdatePath != null && File.Exists(_pendingUpdatePath))
            {
                CheckUpdateButton.Content = "立即更新";
                UpdateNote.Text = (_pendingUpdateVersion ?? "新版本") + " 已就绪";
            }
            else
            {
                CheckUpdateButton.Content = "检查更新";
                UpdateNote.Text = string.Empty;
            }
        }

        private void ClearPending()
        {
            _pendingUpdatePath = null;
            _pendingUpdateVersion = null;
            SettingsStore.PendingUpdatePath = "";
            SettingsStore.PendingUpdateVersion = "";
            SettingsStore.PendingUpdateNotes = "";
            _pendingUpdateNotes = null;
        }

        /// <summary>应用已经下载好的更新包：zip 走更新器，exe 走安装包。有更新说明就先给看一眼。</summary>
        private async void InstallPending()
        {
            string path = _pendingUpdatePath;
            if (path == null || !File.Exists(path))
            {
                ClearPending();
                RefreshUpdateUi();
                return;
            }

            if (!string.IsNullOrWhiteSpace(_pendingUpdateNotes))
            {
                var dialog = new ContentDialog
                {
                    Title = "更新到 " + (_pendingUpdateVersion ?? "新版本"),
                    Content = _pendingUpdateNotes,
                    PrimaryButtonText = "更新",
                    CloseButtonText = "稍后",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = Content.XamlRoot
                };
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            }

            try
            {
                if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    Process.Start(new ProcessStartInfo(UpdateService.MaintenanceExe, "--apply-delta \"" + path + "\"")
                    {
                        UseShellExecute = true,
                        Verb = "runas"
                    });
                }
                else
                {
                    Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                }
                ClearPending();
                UpdateNote.Text = "正在更新…";
                _ = Task.Delay(400).ContinueWith(_ => DispatcherQueue.TryEnqueue(ExitApplication));
            }
            catch (Exception error)
            {
                Log.Exception(error, "应用更新");
                UpdateNote.Text = "启动更新失败：" + error.Message;
            }
        }

        /// <summary>启动后 / 每 6 小时静默检查一次；有新版就后台下载好，等用户点「立即更新」。</summary>
        private async Task AutoCheckUpdateAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
            if (_exiting || _updateBusy) return;
            if (_pendingUpdatePath != null && File.Exists(_pendingUpdatePath)) { RefreshUpdateUi(); return; }
            Log.Info("自动更新检查开始：channel=" + SettingsStore.UpdateChannel + " source=" + (string.IsNullOrWhiteSpace(SettingsStore.UpdateManifestUrl) ? UpdateService.DefaultSource : SettingsStore.UpdateManifestUrl));

            string source = string.IsNullOrWhiteSpace(SettingsStore.UpdateManifestUrl)
                ? UpdateService.DefaultSource
                : SettingsStore.UpdateManifestUrl;
            try
            {
                UpdateCheck check = await UpdateService.CheckAsync(source, SettingsStore.UpdateChannel);
                Log.Info("自动更新检查结果：newer=" + check.IsNewer + " version=" + check.Manifest.Version + " delta=" + (check.Delta != null) + " required=" + check.Required);
                if (_exiting || !check.IsNewer) return;

                _updateBusy = true;
                UpdateNote.Text = (check.Required ? "当前版本过低，正在后台下载 " : "正在后台下载 ") + check.Manifest.Version + "…";
                string path = check.Delta != null
                    ? await UpdateService.DownloadAsync(check.Delta.Url, check.Delta.Sha256, BeginProgress())
                    : await UpdateService.DownloadAsync(check.Manifest.Installer, check.Manifest.Sha256, BeginProgress());
                EndProgress();

                _pendingUpdatePath = path;
                _pendingUpdateVersion = check.Manifest.Version;
                SettingsStore.PendingUpdatePath = path;
                SettingsStore.PendingUpdateVersion = check.Manifest.Version;
                _pendingUpdateNotes = check.Manifest.Notes ?? "";
                SettingsStore.PendingUpdateNotes = check.Manifest.Notes ?? "";
                RefreshUpdateUi();
                Log.Info("后台下载完成：" + check.Manifest.Version + " -> " + path);
            }
            catch (Exception error)
            {
                EndProgress();
                Log.Exception(error, "自动检查更新");
            }
            finally
            {
                _updateBusy = false;
            }
        }

        private async void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            UpdateNote.Text = "正在打包诊断信息…";
            try
            {
                string path = await Task.Run(() => Diagnostics.Export());
                UpdateNote.Text = "诊断包已保存：" + path;
                try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = true }); }
                catch (Exception) { }
            }
            catch (Exception error)
            {
                Log.Exception(error, "导出诊断包");
                UpdateNote.Text = "导出失败：" + error.Message;
            }
        }

        private void CopyText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }

        private void StartupSetting_Changed(object sender, RoutedEventArgs e)
        {
            if (!_settingsLoaded)
                return;
            try
            {
                SettingsStore.LaunchAtStartup = LaunchAtStartupCheck.IsChecked == true;
                SettingsStore.StartMinimized = StartMinimizedCheck.IsChecked == true;
            }
            catch (Exception error)
            {
                Log.Exception(error, "保存启动设置");
            }
        }
    }
}














