using System;
using System.IO;
using System.Windows;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Нативный системный трей Windows (NotifyIcon + тёмное контекстное меню Nordic Obsidian)
    /// без сторонних NuGet-зависимостей и без утечек иконки при завершении.
    /// </summary>
    public sealed class TrayService : IDisposable
    {
        private readonly Forms.NotifyIcon _notifyIcon;
        private readonly Forms.ContextMenuStrip _menu;
        private readonly Forms.ToolStripMenuItem _itemOpen;
        private readonly Forms.ToolStripMenuItem _itemStatus;
        private readonly Forms.ToolStripMenuItem _itemStopServer;
        private readonly Forms.ToolStripMenuItem _itemExit;
        private readonly Drawing.Icon? _ownedIcon;
        private readonly Drawing.Font _boldFont;
        private bool _disposed;

        public bool IsIconLoaded => _notifyIcon.Icon != null;

        public event Action? OpenRequested;
        public event Action? StopServerRequested;
        public event Action? ExitRequested;

        public TrayService(bool visibleInitially = true)
        {
            _ownedIcon = LoadApplicationIcon();

            _menu = new Forms.ContextMenuStrip
            {
                ShowImageMargin = false,
                Renderer = new ObsidianMenuRenderer(),
                BackColor = Drawing.Color.FromArgb(0x11, 0x14, 0x1A),
                ForeColor = Drawing.Color.FromArgb(0xF3, 0xF4, 0xF6),
                Font = new Drawing.Font("Segoe UI", 9.5f)
            };

            _boldFont = new Drawing.Font(_menu.Font, Drawing.FontStyle.Bold);

            _itemOpen = new Forms.ToolStripMenuItem("Открыть панель")
            {
                Font = _boldFont,
                ForeColor = Drawing.Color.FromArgb(0xF3, 0xF4, 0xF6)
            };
            _itemOpen.Click += (_, _) => OpenRequested?.Invoke();

            _itemStatus = new Forms.ToolStripMenuItem("Сервер: Остановлен")
            {
                Enabled = false,
                ForeColor = Drawing.Color.FromArgb(0x8B, 0x94, 0xA5)
            };

            var sep = new Forms.ToolStripSeparator();

            _itemStopServer = new Forms.ToolStripMenuItem("Остановить сервер (с сохранением)")
            {
                Visible = false,
                ForeColor = Drawing.Color.FromArgb(0xE8, 0x8B, 0x8B)
            };
            _itemStopServer.Click += (_, _) => StopServerRequested?.Invoke();

            _itemExit = new Forms.ToolStripMenuItem("Выход")
            {
                ForeColor = Drawing.Color.FromArgb(0xF3, 0xF4, 0xF6)
            };
            _itemExit.Click += (_, _) => ExitRequested?.Invoke();

            _menu.Items.Add(_itemOpen);
            _menu.Items.Add(_itemStatus);
            _menu.Items.Add(sep);
            _menu.Items.Add(_itemStopServer);
            _menu.Items.Add(_itemExit);

            _notifyIcon = new Forms.NotifyIcon
            {
                Icon = _ownedIcon ?? Drawing.SystemIcons.Shield,
                Text = "Панель сервера Valheim - Остановлен",
                ContextMenuStrip = _menu,
                Visible = visibleInitially
            };

            _notifyIcon.MouseClick += (_, e) =>
            {
                if (e.Button == Forms.MouseButtons.Left)
                    OpenRequested?.Invoke();
            };
            _notifyIcon.DoubleClick += (_, _) => OpenRequested?.Invoke();
        }

        public void UpdateStatus(string statusLine, bool serverRunning, bool canStopNow)
        {
            if (_disposed) return;

            _itemStatus.Text = statusLine;
            _itemStopServer.Visible = serverRunning;
            _itemStopServer.Enabled = serverRunning && canStopNow;

            string tip = $"Панель сервера Valheim - {statusLine}";
            if (tip.Length > 63) tip = tip[..63];
            _notifyIcon.Text = tip;
        }

        public void ShowBalloon(string title, string text, bool isWarning = false)
        {
            if (_disposed || !_notifyIcon.Visible) return;
            try
            {
                _notifyIcon.ShowBalloonTip(
                    2600,
                    title,
                    text,
                    isWarning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
            }
            catch { }
        }

        private static Drawing.Icon? LoadApplicationIcon()
        {
            try
            {
                var uri = new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute);
                var streamInfo = Application.GetResourceStream(uri);
                if (streamInfo?.Stream != null)
                {
                    using (streamInfo.Stream)
                    {
                        return new Drawing.Icon(streamInfo.Stream);
                    }
                }
            }
            catch { }

            try
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    return Drawing.Icon.ExtractAssociatedIcon(exePath);
                }
            }
            catch { }

            return null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try { _notifyIcon.Visible = false; } catch { }
            try { _notifyIcon.Dispose(); } catch { }
            try { _menu.Dispose(); } catch { }
            try { _boldFont.Dispose(); } catch { }
            try { _ownedIcon?.Dispose(); } catch { }
        }

        private sealed class ObsidianMenuRenderer : Forms.ToolStripProfessionalRenderer
        {
            public ObsidianMenuRenderer() : base(new ObsidianColorTable()) { }

            protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
            {
                if (!e.Item.Enabled)
                {
                    return;
                }
                if (e.Item.Selected)
                {
                    var rect = new Drawing.Rectangle(3, 1, e.Item.Width - 6, e.Item.Height - 2);
                    using var brush = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x1C, 0x23, 0x30));
                    e.Graphics.FillRectangle(brush, rect);
                }
            }

            protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
            {
                int y = e.Item.Height / 2;
                using var pen = new Drawing.Pen(Drawing.Color.FromArgb(0x1F, 0x24, 0x2D));
                e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
            }

            protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
            {
                if (!e.Item.Enabled)
                {
                    e.TextColor = Drawing.Color.FromArgb(0x8B, 0x94, 0xA5);
                }
                base.OnRenderItemText(e);
            }
        }

        private sealed class ObsidianColorTable : Forms.ProfessionalColorTable
        {
            private static readonly Drawing.Color Bg = Drawing.Color.FromArgb(0x11, 0x14, 0x1A);
            private static readonly Drawing.Color Border = Drawing.Color.FromArgb(0x25, 0x2C, 0x38);

            public override Drawing.Color ToolStripDropDownBackground => Bg;
            public override Drawing.Color MenuBorder => Border;
            public override Drawing.Color MenuItemBorder => Drawing.Color.Transparent;
            public override Drawing.Color ImageMarginGradientBegin => Bg;
            public override Drawing.Color ImageMarginGradientMiddle => Bg;
            public override Drawing.Color ImageMarginGradientEnd => Bg;
        }
    }
}
