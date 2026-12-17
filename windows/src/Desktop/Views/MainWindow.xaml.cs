using System;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Microsoft.Win32;
using PhoneBridge.Desktop.Services;
using PhoneBridge.Desktop.ViewModels;

namespace PhoneBridge.Desktop.Views
{
    public partial class MainWindow : Window
    {
        private const int DwmWindowCornerPreference = 33;
        private const int DwmRoundCorners = 2;
        private readonly MainViewModel _viewModel;
        private readonly PopupPreferences _popupPreferences;
        private readonly ClipboardHotKey _clipboardHotKey;
        internal event EventHandler PreviewRequested;
        private bool _allowExit;
        private string _lastRenderedQrPayload;
        private bool _updatingStartup;

        public MainWindow(MainViewModel viewModel) : this(viewModel, new PopupPreferences()) { }

        internal MainWindow(MainViewModel viewModel, PopupPreferences popupPreferences, ClipboardHotKey clipboardHotKey = null)
        {
            ThemeManager.ApplyTheme(popupPreferences.Skin == PopupSkin.Black);
            InitializeComponent();
            var version = UpdateChecker.Current;
            RailVersion.Text = "PhoneBridge  " + (version.EndsWith(".0") ? version.Substring(0, version.Length - 2) : version);
            LocalVersion.Text = "当前版本 " + version;
            IsVisibleChanged += delegate { if (!IsVisible && Update.Visibility == Visibility.Visible) HidePanel(); };
            _viewModel = viewModel;
            _popupPreferences = popupPreferences;
            _clipboardHotKey = clipboardHotKey;
            InitializeHotKeySettings();
            SyncPopupOptions();
            DataContext = _viewModel;
            SizeChanged += delegate { UpdateLayoutMode(); };
            UpdateLayoutMode();
            Activated += async delegate { await UpdateStartup(null); };

            Loaded += delegate
            {
                try { ExplorerSwitch.IsChecked = ExplorerSend.Installed(); }
                catch (Exception) { ExplorerHint.Text = "无法读取资源管理器菜单设置。"; }
                SyncThemeIcon();
                RenderQrCodeBitmap(_viewModel.Binding.QrPayload);
            };
            Unloaded += delegate
            {
                ThemeManager.ThemeChanged -= OnThemeChanged;
            };
            ThemeManager.ThemeChanged += OnThemeChanged;

            _viewModel.PropertyChanged += delegate(object s, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == "MainViewTabIndex") { HidePanel(); EnterPanel(Pages); }
                if (Sheet.Visibility == Visibility.Visible &&
                    ((Note.IsVisible && !_viewModel.HistoryItems.Contains(NoteData.DataContext as Contracts.HistorySummaryItem))
                     || (Rename.IsVisible && _renameBinding != _viewModel.Binding.BindingId)
                     || (Manage.IsVisible && !_viewModel.IsBoundSummaryVisible))) HidePanel();
                if (string.IsNullOrEmpty(args.PropertyName)
                    || string.Equals(args.PropertyName, "Binding", StringComparison.Ordinal))
                {
                    RenderQrCodeBitmap(_viewModel.Binding.QrPayload);
                }
            };
        }

        private void SyncPopupOptions()
        {
            foreach (RadioButton button in PopupCornerOptions.Children)
                button.IsChecked = (PopupCorner)button.Tag == _popupPreferences.Corner;
            foreach (RadioButton button in PopupSkinOptions.Children)
                button.IsChecked = (PopupSkin)button.Tag == _popupPreferences.Skin;
        }

        private void PopupOption_Click(object sender, RoutedEventArgs e)
        {
            SaveAppearance(((RadioButton)sender).Tag);
        }

        private void SaveAppearance(object option)
        {
            try
            {
                _popupPreferences.Save(option is PopupCorner ? (PopupCorner)option : _popupPreferences.Corner,
                    option is PopupSkin ? (PopupSkin)option : _popupPreferences.Skin);
                bool island = _popupPreferences.Skin == PopupSkin.Black;
                if (ThemeManager.IsDarkTheme != island)
                {
                    ThemeManager.ApplyTheme(island);
                    EnterPanel(Pages);
                }
                SyncPopupOptions();
                PopupSettingsError.Visibility = Visibility.Collapsed;
            }
            catch (Exception error) when (error is System.IO.IOException || error is UnauthorizedAccessException)
            {
                SyncPopupOptions();
                PopupSettingsError.Visibility = Visibility.Visible;
            }
        }

        private void InitializeHotKeySettings()
        {
            HotKeySettings.IsEnabled = _clipboardHotKey != null;
            var mods = _clipboardHotKey?.KeyCode > 0 ? _clipboardHotKey.Modifiers : ModifierKeys.Control | ModifierKeys.Alt;
            HotKeyCtrl.IsChecked = mods.HasFlag(ModifierKeys.Control);
            HotKeyAlt.IsChecked = mods.HasFlag(ModifierKeys.Alt);
            HotKeyShift.IsChecked = mods.HasFlag(ModifierKeys.Shift);
            int selected = _clipboardHotKey?.KeyCode > 0 ? _clipboardHotKey.KeyCode : 'V';
            foreach (char key in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789") AddHotKeyOption(key, selected);
            for (int key = 0x70; key <= 0x87; key++)
                if (ClipboardHotKey.Valid(ModifierKeys.None, key)) AddHotKeyOption(key, selected);
            HotKeyStatus.Text = _clipboardHotKey?.Status ?? "尚未启用。";
        }

        private void AddHotKeyOption(int key, int selected)
        {
            var item = new ComboBoxItem { Content = ClipboardHotKey.KeyName(key), Tag = key };
            HotKeyMainKey.Items.Add(item);
            if (key == selected) HotKeyMainKey.SelectedItem = item;
        }

        private void SaveHotKey_Click(object sender, RoutedEventArgs e)
        {
            var item = HotKeyMainKey.SelectedItem as ComboBoxItem;
            if (item == null || _clipboardHotKey == null) return;
            var mods = ModifierKeys.None;
            if (HotKeyCtrl.IsChecked == true) mods |= ModifierKeys.Control;
            if (HotKeyAlt.IsChecked == true) mods |= ModifierKeys.Alt;
            if (HotKeyShift.IsChecked == true) mods |= ModifierKeys.Shift;
            _clipboardHotKey.Apply(mods, (int)item.Tag);
            HotKeyStatus.Text = _clipboardHotKey.Status;
        }

        private void DisableHotKey_Click(object sender, RoutedEventArgs e)
        {
            if (_clipboardHotKey == null) return;
            _clipboardHotKey.Apply(ModifierKeys.None, 0);
            HotKeyStatus.Text = _clipboardHotKey.Status;
        }

        private void ExplorerSwitch_Click(object sender, RoutedEventArgs e)
        {
            try {
                ExplorerSend.Configure(ExplorerSwitch.IsChecked == true);
                ExplorerHint.ClearValue(TextBlock.TextProperty);
            } catch (Exception) {
                ExplorerHint.Text = "未能完成设置，请检查当前用户的发送到目录和菜单权限后重试。";
                try { ExplorerSwitch.IsChecked = ExplorerSend.Installed(); } catch { ExplorerSwitch.IsChecked = false; }
            }
        }

        private async void StartupSwitch_Click(object sender, RoutedEventArgs e)
        {
            await UpdateStartup(StartupSwitch.IsChecked == true);
        }

        private async System.Threading.Tasks.Task UpdateStartup(bool? requested)
        {
            if (_updatingStartup) return;
            _updatingStartup = true;
            StartupSwitch.IsEnabled = false;
            try
            {
                StartupSwitch.IsChecked = await DesktopStartup.Configure(requested);
                StartupHint.Text = "登录 Windows 后在托盘运行，等待已绑定的手机连接。";
            }
            catch (Exception error)
            {
                StartupHint.Text = error is InvalidOperationException ? error.Message : "无法读取或更改 Windows 启动项。";
                try { StartupSwitch.IsChecked = await DesktopStartup.Configure(null); }
                catch { StartupSwitch.IsChecked = false; }
            }
            finally
            {
                StartupSwitch.IsEnabled = true;
                _updatingStartup = false;
            }
        }

        private void OpenUserGuide_Click(object sender, RoutedEventArgs e)
        {
            var file = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "PhoneBridge-使用说明.txt");
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file) { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                MessageBox.Show(this, "请从解压目录打开 PhoneBridge-使用说明.txt。", "使用说明");
            }
        }

        public void AllowExit()
        {
            _allowExit = true;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var preference = DwmRoundCorners;
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, DwmWindowCornerPreference,
                ref preference, sizeof(int));
        }

        [DllImport("dwmapi.dll", ExactSpelling = true)]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int valueSize);

        private void DashboardLeftScroll_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            FrameworkElement control = e.NewFocus as FrameworkElement;
            if (control != null) control.BringIntoView();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!_allowExit)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            base.OnClosing(e);
        }

        private void OnThemeChanged(object sender, EventArgs e)
        {
            SyncThemeIcon();
            UpdateLayoutMode();
        }

        private void UpdateLayoutMode()
        {
            bool island = ThemeManager.IsDarkTheme;
            bool rail = !island && (ActualWidth > 0 ? ActualWidth : Width) >= 975;
            SideRail.Visibility = PageHeading.Visibility = rail ? Visibility.Visible : Visibility.Collapsed;
            TopNav.Visibility = HeaderBrand.Visibility = rail ? Visibility.Collapsed : Visibility.Visible;
            LevelWave.Visibility = island ? Visibility.Visible : Visibility.Collapsed;
            bool wide = island && (ActualWidth > 0 ? ActualWidth : Width) >= 1010;
            Grid.SetColumnSpan(DevicePanel, wide ? 1 : 3);
            Grid.SetRow(AudioPanel, wide ? 0 : 2);
            Grid.SetColumn(AudioPanel, wide ? 2 : 0);
            AudioPanel.Margin = new Thickness(0, wide ? 0 : 14, 0, 0);
            Grid.SetRowSpan(HistoryPanel, wide ? 1 : 2);
        }

        private static void EnterPanel(FrameworkElement panel)
        {
            if (!SystemParameters.ClientAreaAnimation || !panel.IsLoaded) return;
            var slide = new TranslateTransform();
            panel.RenderTransform = slide;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(9, 0, TimeSpan.FromMilliseconds(245))
                { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
            panel.BeginAnimation(OpacityProperty, new DoubleAnimation(.64, 1, TimeSpan.FromMilliseconds(190))
                { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        }

        private IInputElement _previousFocus;
        private TextBlock _openPreview;

        private string _renameBinding;

        private void Rename_Click(object sender, RoutedEventArgs e)
        {
            if (_viewModel.Preferences == null) return;
            _renameBinding = _viewModel.Binding.BindingId;
            PhoneAlias.Text = _viewModel.DashboardDeviceName;
            ShowPanel(Rename, "修改手机名称");
            PhoneAlias.Focus();
            PhoneAlias.SelectAll();
        }

        private bool CheckPreference(Contracts.UiCommandResult result)
        {
            if (result?.Accepted == true) return true;
            MessageBox.Show(this, result?.UserMessage ?? "宿主不可用", "PhoneBridge", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        private void SaveAlias_Click(object sender, RoutedEventArgs e)
        {
            if (CheckPreference(_viewModel.Preferences?.RenamePhone(_renameBinding, PhoneAlias.Text))) HidePanel();
        }

        private void ResetAlias_Click(object sender, RoutedEventArgs e)
        {
            if (CheckPreference(_viewModel.Preferences?.RenamePhone(_renameBinding, null))) HidePanel();
        }

        private void ChooseDirectory_Click(object sender, RoutedEventArgs e)
        {
            using (var picker = new System.Windows.Forms.FolderBrowserDialog
                { Description = "选择文件保存位置（只影响新任务）", SelectedPath = _viewModel.ReceiveDirectory })
            {
                if (picker.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    CheckPreference(_viewModel.Preferences?.SetReceiveDirectory(picker.SelectedPath));
            }
        }

        private void DefaultDirectory_Click(object sender, RoutedEventArgs e) =>
            CheckPreference(_viewModel.Preferences?.SetReceiveDirectory(null));

        private void OpenDirectory_Click(object sender, RoutedEventArgs e) =>
            CheckPreference(_viewModel.Preferences?.OpenReceiveDirectory());

        private CancellationTokenSource _checking;

        private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_checking != null) return;
            RetryUpdate.Visibility = DownloadUpdate.Visibility = ReleasePage.Visibility = Visibility.Collapsed;
            UpdateNotes.Text = UpdateDate.Text = "";
            UpdateStatus.Text = "正在连接 GitHub 检查…";
            using (var request = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
            {
                _checking = request;
                try
                {
                    var token = request.Token;
                    var release = await Task.Run(() => UpdateChecker.Check(token), token);
                    if (_checking != request) return;
                    token.ThrowIfCancellationRequested();
                    var newer = UpdateChecker.Compare(release.Version, UpdateChecker.Current) > 0;
                    var size = release.Bytes.HasValue ? string.Format(" · {0:F2} MiB", release.Bytes.Value / 1048576.0) : "";
                    UpdateStatus.Text = newer ? "发现新版本 v" + release.Version + size : "当前已是最新版本";
                    UpdateDate.Text = string.IsNullOrEmpty(release.Date) ? "" : "发布于 " + release.Date;
                    UpdateNotes.Text = string.IsNullOrWhiteSpace(release.Notes)
                        ? "请前往发布页查看更新说明。" : "更新说明\n" + release.Notes;
                    ReleasePage.Tag = release.Page;
                    ReleasePage.Visibility = Visibility.Visible;
                    DownloadUpdate.Tag = release.Download;
                    if (newer && release.Download != null) DownloadUpdate.Visibility = Visibility.Visible;
                }
                catch (Exception)
                {
                    if (_checking != request) return;
                    UpdateStatus.Text = "无法获取正式版信息，请检查网络连接后重试。";
                    RetryUpdate.Visibility = Visibility.Visible;
                }
                finally { if (_checking == request) _checking = null; }
            }
        }

        private void OpenUpdate_Click(object sender, RoutedEventArgs e)
        {
            var url = ((Button)sender).Tag as string;
            if (!UpdateChecker.Allowed(url, sender == DownloadUpdate)) return;
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception) { UpdateDate.Text = "无法打开链接，请检查默认浏览器设置。"; }
        }

        private void OpenPanel_Click(object sender, RoutedEventArgs e)
        {
            switch (((Button)sender).Tag as string)
            {
                case "Queue": ShowPanel(Queue, "全部传输"); break;
                case "History": ShowPanel(History, "通知历史"); break;
                case "Update":
                    if (_checking != null) return;
                    ShowPanel(Update, "检查更新");
                    CheckUpdate_Click(sender, e);
                    break;
                case "Permissions": ShowPanel(Permissions, "权限与诊断"); break;
                case "Shortcut": ShowPanel(Shortcut, "快捷键设置"); break;
                case "Direct": ShowPanel(Direct, "连接详情"); break;
                case "Manage": ShowPanel(Manage, "设备管理"); break;
            }
        }

        private void ShowPanel(StackPanel panel, string title)
        {
            _previousFocus = Keyboard.FocusedElement;
            foreach (UIElement item in Panels.Children)
                item.Visibility = item == panel ? Visibility.Visible : Visibility.Collapsed;
            SheetTitle.Text = title;
            Workspace.IsEnabled = SideRail.IsEnabled = false;
            Sheet.Visibility = Visibility.Visible;
            Body.ScrollToTop();
            BackButton.Focus();
            EnterPanel(Surface);
        }

        private void HidePanel()
        {
            if (Sheet.Visibility != Visibility.Visible) return;
            _checking?.Cancel();
            _checking = null;
            Sheet.Visibility = Visibility.Collapsed;
            NoteData.DataContext = null;
            PhoneAlias.Clear();
            _renameBinding = null;
            Workspace.IsEnabled = SideRail.IsEnabled = true;
            if (_previousFocus != null) Keyboard.Focus(_previousFocus);
            _previousFocus = null;
        }

        private void Note_Click(object sender, RoutedEventArgs e)
        {
            var button = (Button)sender;
            if (ThemeManager.IsDarkTheme)
            {
                var preview = ((FrameworkElement)button.Content).FindName("PreviewBody") as TextBlock;
                if (preview != null)
                {
                    if (_openPreview != null) _openPreview.MaxHeight = 19;
                    _openPreview = _openPreview == preview ? null : preview;
                    if (_openPreview != null) { preview.MaxHeight = double.PositiveInfinity; EnterPanel(preview); }
                    return;
                }
            }
            NoteData.DataContext = button.DataContext;
            ShowPanel(Note, "通知详情");
        }

        private void ClosePanel_Click(object sender, RoutedEventArgs e) { HidePanel(); }
        private void Devices_Click(object sender, RoutedEventArgs e) { HidePanel(); _viewModel.MainViewTabIndex = 1; }
        private void Unbind_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(this, "解除当前手机绑定并清空历史？此操作无法撤销。", "设备管理",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            HidePanel();
            if (_viewModel.UnbindDeviceCommand.CanExecute(null)) _viewModel.UnbindDeviceCommand.Execute(null);
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape && Sheet.Visibility == Visibility.Visible) { HidePanel(); e.Handled = true; }
            base.OnPreviewKeyDown(e);
        }

        private void PreviewCard_Click(object sender, RoutedEventArgs e)
        {
            if (PreviewRequested != null) PreviewRequested(this, EventArgs.Empty);
        }

        private void SyncThemeIcon()
        {
            bool dark = ThemeManager.IsDarkTheme;
            if (SunIconPath != null)
            {
                SunIconPath.Visibility = dark ? Visibility.Visible : Visibility.Collapsed;
            }
            if (MoonIconPath != null)
            {
                MoonIconPath.Visibility = dark ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
        {
            SaveAppearance(ThemeManager.IsDarkTheme ? PopupSkin.White : PopupSkin.Black);
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = (WindowState == WindowState.Maximized) ? WindowState.Normal : WindowState.Maximized;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void PickFilesButton_Click(object sender, RoutedEventArgs e)
        {
            Contracts.DataSourceMode capturedMode = _viewModel.SourceMode;
            string capturedBindingId = _viewModel.Binding.BindingId;

            OpenFileDialog dialog = new OpenFileDialog();
            dialog.Title = "选择要发送到手机的文件";
            dialog.Multiselect = true;
            using (var warm = _viewModel.PrepareSend())
            {
                bool? result = dialog.ShowDialog(this);
                if (result.HasValue && result.Value && dialog.FileNames != null && dialog.FileNames.Length > 0)
                {
                    _viewModel.SendPickedFilesFromUi(dialog.FileNames, capturedMode, capturedBindingId);
                }
            }
        }

        private void FileDropZone_DragEnter(object sender, DragEventArgs e)
        {
            if (_viewModel.CanSendFile && e.Data.GetDataPresent(DataFormats.FileDrop))
                FileDropZone.SetResourceReference(Border.BackgroundProperty, "AccentSoftBgBrush");
        }

        private void FileDropZone_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = _viewModel.CanSendFile && e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void FileDropZone_DragLeave(object sender, DragEventArgs e)
        {
            ResetDropZoneVisuals();
        }

        private void FileDropZone_Drop(object sender, DragEventArgs e)
        {
            ResetDropZoneVisuals();
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                return;
            }
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Length > 0)
            {
                _viewModel.SendFilesFromUi(files);
            }
        }

        private void ResetDropZoneVisuals()
        {
            FileDropZone.Background = Brushes.Transparent;
        }

        private void RenderQrCodeBitmap(string qrPayload)
        {
            if (QrCodeImage == null)
            {
                return;
            }
            if (string.IsNullOrEmpty(qrPayload))
            {
                _lastRenderedQrPayload = null;
                QrCodeImage.Source = null;
                return;
            }
            if (string.Equals(_lastRenderedQrPayload, qrPayload, StringComparison.Ordinal) && QrCodeImage.Source != null)
            {
                return;
            }

            try
            {
                QrCodeEncoder.QrMatrix matrix = QrCodeEncoder.EncodeText(qrPayload);
                const int quietZone = 4;
                int totalModules = matrix.Size + (quietZone * 2);
                int scale = Math.Max(4, 240 / totalModules);
                int pixelSize = totalModules * scale;

                byte[] pixels = new byte[pixelSize * pixelSize * 4];
                // Fill opaque white background (including 4-module quiet zone)
                for (int i = 0; i < pixels.Length; i++)
                {
                    pixels[i] = 255;
                }

                for (int row = 0; row < matrix.Size; row++)
                {
                    for (int col = 0; col < matrix.Size; col++)
                    {
                        if (!matrix.GetModule(row, col))
                        {
                            continue;
                        }
                        int startY = (row + quietZone) * scale;
                        int startX = (col + quietZone) * scale;
                        for (int dy = 0; dy < scale; dy++)
                        {
                            int rowOffset = (startY + dy) * pixelSize * 4;
                            for (int dx = 0; dx < scale; dx++)
                            {
                                int idx = rowOffset + ((startX + dx) * 4);
                                pixels[idx] = 0;
                                pixels[idx + 1] = 0;
                                pixels[idx + 2] = 0;
                                pixels[idx + 3] = 255;
                            }
                        }
                    }
                }

                WriteableBitmap bmp = new WriteableBitmap(pixelSize, pixelSize, 96, 96, PixelFormats.Bgra32, null);
                bmp.WritePixels(new Int32Rect(0, 0, pixelSize, pixelSize), pixels, pixelSize * 4, 0);
                bmp.Freeze();

                _lastRenderedQrPayload = qrPayload;
                QrCodeImage.Source = bmp;
            }
            catch
            {
                _lastRenderedQrPayload = null;
                QrCodeImage.Source = null;
            }
        }
    }
}
