using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ValheimServerPanel.Models;
using ValheimServerPanel.Services;

namespace ValheimServerPanel.Views
{
    public partial class ShareServerDialog : Window
    {
        private readonly string _toolsRoot;
        private readonly ServerConfig _config;
        private readonly ClientPackExporter _exporter;
        private readonly NetworkDiagnosticResult _netDiag;
        private readonly ZeroTierNetworkInfo _ztInfo;
        private readonly DispatcherTimer _copyResetTimer;
        private bool _isInitialized;

        public ShareServerDialog(string toolsRoot, ServerConfig config, NetworkDiagnosticResult? netDiag = null)
        {
            InitializeComponent();

            _toolsRoot = toolsRoot;
            _config = config ?? new ServerConfig();
            _exporter = new ClientPackExporter(_toolsRoot);

            int port = _config.Port > 0 ? _config.Port : 2456;
            _netDiag = netDiag ?? new NetworkService().Inspect(port);
            _ztInfo = ClientPackExporter.DetectZeroTierNetworkInfo(_netDiag);

            _copyResetTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2.5)
            };
            _copyResetTimer.Tick += (_, _) =>
            {
                _copyResetTimer.Stop();
                BtnCopyInvite.Content = "Скопировать приглашение для Telegram / Discord";
                BtnCopyInvite.Style = (Style)FindResource("GoldPrimaryButton");
                BtnCopyInvite.Foreground = new SolidColorBrush(Color.FromRgb(0x0B, 0x0D, 0x10));
                BtnCopyInvite.Background = (Brush)FindResource("AccentGoldBrush");
                BtnCopyInvite.BorderBrush = (Brush)FindResource("AccentGoldBrush");
            };

            SourceInitialized += (_, _) => NativeInterop.ApplyObsidianWindowChrome(this, applyRoundedCorners: true);
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    Close();
                }
            };
            Closed += (_, _) => _copyResetTimer.Stop();

            PopulateHeader();
            _isInitialized = true;
            RefreshInvitePreview();
        }

        private void PopulateHeader()
        {
            TxtHeaderMeta.Text = $"Сервер: {_config.ServerName} | Мир: {_config.WorldName} | UDP {_config.Port} | В ZIP встроен 2-секундный чекер готовности";

            string ztPart = _ztInfo.Connected && !string.IsNullOrWhiteSpace(_ztInfo.IpAddress)
                ? $"ZT: {_ztInfo.IpAddress}:{_config.Port}"
                : "ZT: нет связи";
            string lanPart = !string.IsNullOrWhiteSpace(_netDiag.LanIp)
                ? $"LAN: {_netDiag.LanIp}:{_config.Port}"
                : "LAN: -";

            TxtNetSummary.Text = $"{ztPart}  |  {lanPart}";

            if (!_ztInfo.Connected && !string.IsNullOrWhiteSpace(_netDiag.LanIp))
                RadIpLan.IsChecked = true;
        }

        private void RefreshInvitePreview()
        {
            if (!_isInitialized) return;

            var options = new ClientInviteOptions
            {
                HidePassword = ChkHidePassword.IsChecked == true,
                UseLanAsPrimary = RadIpLan.IsChecked == true,
                IncludeLanFallback = ChkIncludeLanFallback.IsChecked == true,
                IncludeZeroTierNetworkId = true
            };

            var mods = _exporter.ReadActiveMods(_config);
            TxtModsCountBadge.Text = $"Активных модов: {mods.Count}";
            TxtInvitePreview.Text = _exporter.BuildInviteCard(_config, _netDiag, options);
        }

        private void Option_Changed(object sender, RoutedEventArgs e)
        {
            RefreshInvitePreview();
        }

        private void BtnCopyInvite_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string text = TxtInvitePreview.Text;
                if (string.IsNullOrWhiteSpace(text)) return;

                Clipboard.SetText(text);
                BtnCopyInvite.Content = "Скопировано!";
                BtnCopyInvite.Background = (Brush)FindResource("OnlineGreenBgBrush");
                BtnCopyInvite.BorderBrush = (Brush)FindResource("OnlineGreenBrush");
                BtnCopyInvite.Foreground = (Brush)FindResource("OnlineGreenTextBrush");

                ShowBanner("Текст приглашения скопирован в буфер обмена. Можно вставлять в Telegram или Discord.", isError: false);
                _copyResetTimer.Stop();
                _copyResetTimer.Start();
            }
            catch (Exception ex)
            {
                ShowBanner("Не удалось скопировать текст: " + ex.Message, isError: true);
            }
        }

        private async void BtnExportZip_Click(object sender, RoutedEventArgs e)
        {
            BtnExportZip.IsEnabled = false;
            string prevLabel = BtnExportZip.Content?.ToString() ?? "Собрать ZIP-пакет конфигов и переводов для друзей";
            BtnExportZip.Content = "Сборка архива...";

            try
            {
                var result = await _exporter.ExportClientSyncPackAsync(_config, _netDiag);
                if (result.Ok)
                {
                    ShowBanner(result.Message, isError: false);
                    OpenExportsFolderInExplorer(result.ExportsDir, result.ArchivePath);
                }
                else
                {
                    ShowBanner(result.Message, isError: true);
                }
            }
            catch (Exception ex)
            {
                ShowBanner("Ошибка при экспорте пакета: " + ex.Message, isError: true);
            }
            finally
            {
                BtnExportZip.Content = prevLabel;
                BtnExportZip.IsEnabled = true;
            }
        }

        private void ShowBanner(string message, bool isError)
        {
            TxtStatusMessage.Text = message;
            if (isError)
            {
                BannerStatus.Background = (Brush)FindResource("DangerRedBgBrush");
                BannerStatus.BorderBrush = (Brush)FindResource("DangerRedBorderBrush");
                TxtStatusMessage.Foreground = (Brush)FindResource("DangerRedTextBrush");
            }
            else
            {
                BannerStatus.Background = (Brush)FindResource("OnlineGreenBgBrush");
                BannerStatus.BorderBrush = (Brush)FindResource("OnlineGreenBorderBrush");
                TxtStatusMessage.Foreground = (Brush)FindResource("OnlineGreenTextBrush");
            }
            BannerStatus.Visibility = Visibility.Visible;
        }

        private static void OpenExportsFolderInExplorer(string exportsDir, string archivePath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(archivePath) && File.Exists(archivePath))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{archivePath}\"",
                        UseShellExecute = true
                    });
                    return;
                }

                if (Directory.Exists(exportsDir))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{exportsDir}\"",
                        UseShellExecute = true
                    });
                }
            }
            catch
            {
            }
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.LeftButton == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
