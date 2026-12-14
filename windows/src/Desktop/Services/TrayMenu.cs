using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using PhoneBridge.Desktop.Contracts;
using PhoneBridge.Desktop.ViewModels;

namespace PhoneBridge.Desktop.Services
{
    // Keep the native dropdown's keyboard navigation, accessibility and monitor positioning.
    internal sealed class TrayMenu : ContextMenuStrip
    {
        private readonly MainViewModel _state;
        private readonly Icon _logo;

        internal const string Sound = "\uE7F6", Quiet = "\uE708", Exit = "\uE7E8";

        internal TrayMenu(MainViewModel state, Icon logo)
        {
            _state = state;
            _logo = logo;
            AccessibleName = "PhoneBridge";
            ShowImageMargin = ShowCheckMargin = false;
            ShowItemToolTips = false;
            AutoSize = false;
            Renderer = new MenuRenderer();
        }

        private int Px(int value) => (int)Math.Round(value * DeviceDpi / 96.0);

        internal void Prepare()
        {
            int width = Px(292);
            Padding = new Padding(Px(8));
            int height = Padding.Vertical;
            foreach (ToolStripItem item in Items)
            {
                int h = item is ToolStripSeparator ? 11 : item == Items[0] ? 68 : 43;
                item.AutoSize = false;
                item.Margin = Padding.Empty;
                item.Size = new Size(width - Padding.Horizontal, Px(h));
                height += Px(h);
            }
            Size = new Size(width, height);
            using (var outline = Round(0, 0, Width, Height, Px(19)))
                Region = new Region(outline);
            PerformLayout();
            Invalidate();
        }

        protected override void OnDpiChangedAfterParent(EventArgs e)
        {
            base.OnDpiChangedAfterParent(e);
            if (Items.Count != 0) Prepare();
        }

        private static GraphicsPath Round(float x, float y, float w, float h, float radius)
        {
            var path = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(w, h));
            path.AddArc(x, y, d, d, 180, 90);
            path.AddArc(x + w - d, y, d, d, 270, 90);
            path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            path.AddArc(x, y + h - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private sealed class MenuRenderer : ToolStripRenderer
        {
            private static Color Tone(int light, int dark) =>
                Color.FromArgb(unchecked((int)0xff000000) | (ThemeManager.IsDarkTheme ? dark : light));
            private static Color Surface => Tone(0xFAFCFF, 0x191A1E);
            private static Color Primary => Tone(0x16233B, 0xF5F5F6);
            private static Color Secondary => Tone(0x526582, 0xB4B4BE);
            private static Color Accent => Tone(0x1268EB, 0xFFCB7A);
            private static Color Rule => Tone(0xDFE7F3, 0x333439);
            private static Color Red => Tone(0xBA373D, 0xFF898A);

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                using (var brush = new SolidBrush(Surface))
                    e.Graphics.FillRectangle(brush, e.AffectedBounds);
            }

            protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
            {
                var menu = (TrayMenu)e.ToolStrip;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var pen = new Pen(Rule, menu.Px(1)))
                using (var outline = Round(.7f, .7f, menu.Width - 1.4f, menu.Height - 1.4f, menu.Px(18)))
                    e.Graphics.DrawPath(pen, outline);
            }

            protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
            {
                var menu = (TrayMenu)e.ToolStrip;
                int y = e.Item.Height / 2;
                using (var pen = new Pen(Rule, menu.Px(1)))
                    e.Graphics.DrawLine(pen, menu.Px(12), y, e.Item.Width - menu.Px(12), y);
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e) { }

            protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
            {
                var menu = (TrayMenu)e.ToolStrip;
                var item = (ToolStripMenuItem)e.Item;
                var state = menu._state;
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int w = item.Width, h = item.Height, cy = h / 2; // Menu item coordinates are local to the row.
                int P(int n) => menu.Px(n);
                void Label(string value, int left, int right, int y, int size, Color color,
                    string family = "Microsoft YaHei UI", FontStyle weight = FontStyle.Regular)
                {
                    using (var font = new Font(family, P(size), weight, GraphicsUnit.Pixel))
                        TextRenderer.DrawText(g, value, font, new Rectangle(left, y - P(14), Math.Max(1, right-left), P(28)),
                            color, TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsClipping);
                }
                if (item == menu.Items[0])
                {
                    using (var fill = new LinearGradientBrush(new Rectangle(0,0,w,h),
                        Tone(0xE3EFFF,0x35302B), Tone(0xF1EEFF,0x26272C), 22f))
                    using (var card = Round(P(6), P(5), w-P(6), h-P(7), P(14))) g.FillPath(fill, card);
                    using (var logo = menu._logo.ToBitmap())
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(logo, new Rectangle(P(17), cy-P(16), P(36), P(36)));
                    }
                    Label(state.IsBoundSummaryVisible ? state.DashboardDeviceName : "PhoneBridge", P(66), w-P(10), cy-P(9), 16, Primary, "Segoe UI", FontStyle.Bold);
                    var dot = state.Link.Mode == LinkMode.DISCONNECTED ? Secondary :
                        state.Link.Mode == LinkMode.BLUETOOTH_ONLY ? Tone(0x2373D9,0x89B9FF) : Tone(0x0AAA77,0x52E4AE);
                    using (var brush = new SolidBrush(dot)) g.FillEllipse(brush, P(67), cy+P(10), P(7), P(7));
                    Label(state.LinkBadgeText, P(81), w-P(10), cy+P(13), 12, Secondary);
                    return;
                }
                bool exit = item.Tag as string == Exit;
                bool toggle = item.Tag as string == Quiet || item.Tag as string == Sound;
                bool hot = item.Selected && item.Enabled;
                if (hot)
                {
                    var hover = exit ? Tone(0xFFECEE,0x40282F) : Tone(0xE6F0FF,0x36312B);
                    using (var brush = new SolidBrush(hover))
                    using (var shape = Round(P(6), P(1), w-P(6), h-P(2), P(11))) g.FillPath(brush, shape);
                }
                var ink = !item.Enabled ? Tone(0x8794AA,0x85868F) : exit ? Red : hot ? Accent : Primary;
                Label((string)item.Tag, P(18), P(42), cy, 17, !item.Enabled || exit ? ink : Accent, "Segoe MDL2 Assets");
                Label(item.Text, P(50), w-P(toggle ? 58 : exit ? 112 : 14), cy, 14, ink);
                if (toggle)
                {
                    int x = w-P(49);
                    using (var track = new SolidBrush(!item.Enabled ? Rule : item.Checked ? Accent : Tone(0xBBC7D9,0x4B4B54)))
                    using (var path = Round(x, cy-P(10), P(36), P(20), P(10)))
                        g.FillPath(track, path);
                    g.FillEllipse(item.Checked && ThemeManager.IsDarkTheme ? Brushes.Black : Brushes.White,
                        x + P(item.Checked ? 19 : 3), cy-P(7), P(14), P(14));
                    if (item.Tag as string == Sound && state.Audio.Actual != AudioActualState.OFF)
                    {
                        string status = state.Audio.Actual == AudioActualState.PLAYING_READY ? "就绪" :
                            state.Audio.Actual == AudioActualState.WAITING_FOR_DEVICE ? "等待手机" :
                            state.Audio.Actual == AudioActualState.OPENING ? "连接中" : "异常";
                        Label(status, w-P(status.Length < 3 ? 91 : 115), w-P(55), cy, 12, Secondary);
                    }
                }
                if (exit) Label("清空内存历史", w-P(94), w-P(8), cy, 12, Secondary);
            }
        }
    }
}
