using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using PhoneBridge.Desktop.ViewModels;

namespace PhoneBridge.Desktop.Services
{
    /// <summary>
    /// Native Windows system tray controller bound strictly to MainViewModel's single UI v1 snapshot.
    /// Supports SEND_CLIPBOARD directly from tray (without reading clipboard on menu open, keeping
    /// MainWindow closed, routing feedback to non-activating card or DND tray tooltip).
    /// </summary>
    public sealed class TrayIconController : IDisposable
    {
        private readonly MainViewModel _viewModel;
        private readonly Action _showMainWindow;
        private readonly Action _exitApplication;
        private readonly NotifyIcon _notifyIcon;
        private readonly Icon _applicationIcon;
        private readonly Icon _menuIcon;
        private readonly TrayMenu _menu;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _sendClipboardItem;
        private readonly ToolStripMenuItem _dndItem;
        private readonly ToolStripMenuItem _audioItem;
        private bool _menuOpen;
        private bool _disposed;

        public TrayIconController(
            MainViewModel viewModel,
            Action showMainWindow,
            Action exitApplication)
        {
            _viewModel = viewModel;
            _showMainWindow = showMainWindow;
            _exitApplication = exitApplication;

                        var iconResource = System.Windows.Application.GetResourceStream(
                new Uri("/PhoneBridge.Desktop;component/Assets/PhoneBridge.ico", UriKind.Relative));
            using (var stream = iconResource.Stream)
            {
                using (var source = new Icon(stream, 64, 64))
                {
                    _applicationIcon = new Icon(source, SystemInformation.SmallIconSize);
                    _menuIcon = (Icon)source.Clone();
                }
            }
            _menu = new TrayMenu(viewModel, _menuIcon);
            var menu = _menu;
            menu.Opening += delegate
            {
                _sendClipboardItem.Enabled = _viewModel.CanSendClipboard;
                menu.Prepare();
            };
            menu.Opened += delegate { _menuOpen = true; };
            menu.Closed += delegate
            {
                _menuOpen = false;
                System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(new Action(SyncFromViewModel));
            };

            _statusItem = new ToolStripMenuItem("PhoneBridge · 初始化中");
            _statusItem.Enabled = false;
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem openItem = new ToolStripMenuItem("打开主面板") { Tag = "\uE80F" };
            openItem.Click += delegate { _showMainWindow(); };
            menu.Items.Add(openItem);

            // Shares SEND_CLIPBOARD command with main panel; never inspects clipboard on menu open
            _sendClipboardItem = new ToolStripMenuItem("发送电脑剪贴板") { Tag = "\uE77F" };
            _sendClipboardItem.Click += delegate
            {
                _viewModel.SendClipboardFromTray();
            };
            menu.Items.Add(_sendClipboardItem);

            _dndItem = new ToolStripMenuItem("勿扰模式") { Tag = TrayMenu.Quiet };
            _dndItem.Click += delegate { _viewModel.ToggleDoNotDisturbCommand.Execute(null); };
            menu.Items.Add(_dndItem);

            _audioItem = new ToolStripMenuItem("播放手机音频") { Tag = TrayMenu.Sound };
            _audioItem.Click += delegate
            {
                if (_viewModel.ToggleAudioEnabledCommand.CanExecute(null))
                {
                    _viewModel.ToggleAudioEnabledCommand.Execute(null);
                }
            };
            menu.Items.Add(_audioItem);

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem exitItem = new ToolStripMenuItem("退出") { Tag = TrayMenu.Exit, AccessibleName = "退出并清空内存历史" };
            exitItem.Click += delegate { _exitApplication(); };
            menu.Items.Add(exitItem);
            menu.Prepare();

            _notifyIcon = new NotifyIcon();
            _notifyIcon.Icon = _applicationIcon;
            _notifyIcon.ContextMenuStrip = menu;
            _notifyIcon.Visible = true;
            _notifyIcon.DoubleClick += delegate { _showMainWindow(); };

            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            SyncFromViewModel();
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            SyncFromViewModel();
        }

        private void SyncFromViewModel()
        {
            if (_disposed)
            {
                return;
            }

            _statusItem.Text = _viewModel.DashboardDeviceName + " · " + _viewModel.LinkBadgeText;
            if (!_menuOpen) _sendClipboardItem.Enabled = _viewModel.CanSendClipboard;
            _dndItem.Checked = _viewModel.DoNotDisturb;
            _audioItem.Checked = _viewModel.AudioDesiredEnabled;
            _audioItem.Enabled = _viewModel.CanToggleAudio;
            _audioItem.AccessibleDescription = _viewModel.AudioFriendlyStatusText;
            if (_menuOpen) _menu.Invalidate();
            _notifyIcon.Text = _viewModel.TrayTooltipText;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _menu.Dispose();
            _menuIcon.Dispose();
            _applicationIcon.Dispose();
        }
    }
}
