using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ValheimServerPanel.Models;
using ValheimServerPanel.Services;
using ValheimServerPanel.WebCompanion;

namespace ValheimServerPanel.Views
{
    public partial class AutomationAndDoctorView : UserControl
    {
        private string _toolsRoot = AppDomain.CurrentDomain.BaseDirectory;
        private SchedulerService? _scheduler;
        private WebhookNotificationService? _notifier;
        private DiscordBotService? _discordBot;
        private WebCompanionServerManager? _webCompanion;
        private HostFortressService? _hostFortress;
        private ZeroTierShieldService? _zeroTierShield;
        private Action? _onHostStateChanged;
        private AutomationHostCallbacks _callbacks = new();
        private readonly WorldAndNetworkDoctorService _doctor = new();
        private bool _botTokenVisible;
        private bool _discordSecretVisible;
        private bool _telegramSecretVisible;
        private bool _doctorHasRun;
        private bool _lastDoctorHasDefenderCard;
        private bool _webLoaded;
        private bool _initialized;
        private bool _suppressTokenValidation;
        private string _cachedDiscordBotId = "";
        private string _selectedDiscordChannelId = "";
        private string _discordGuildId = "";
        private string _discordControlPanelMessageId = "";
        private string _discordControlPanelChannelId = "";
        private string _discordStatusMessageId = "";
        private string _discordStatusChannelId = "";
        private string _discordLastSummaryDate = "";
        private readonly List<DiscordTextChannelItem> _discordChannels = new();

        public bool IsScheduleWithoutScrollbar =>
            ScrollSchedule.ComputedVerticalScrollBarVisibility == Visibility.Collapsed;

        public bool IsNotificationsScrollFree() =>
            ScrollNotifications.ScrollableHeight <= 1.0;

        public bool LastDoctorHasDefenderCard => _lastDoctorHasDefenderCard;

        public AutomationAndDoctorView()
        {
            InitializeComponent();
        }

        public void Initialize(
            string toolsRoot,
            SchedulerService scheduler,
            WebhookNotificationService notifier)
        {
            _toolsRoot = toolsRoot;
            if (_scheduler != null)
                _scheduler.StatusUpdated -= OnSchedulerStatusUpdated;

            _scheduler = scheduler;
            _notifier = notifier;
            _scheduler.StatusUpdated += OnSchedulerStatusUpdated;

            _initialized = true;
            LoadConfigToUi(_scheduler.Config);
            OnSchedulerStatusUpdated(_scheduler.GetStatusSnapshot());
        }

        public void AttachHostCallbacks(AutomationHostCallbacks callbacks)
        {
            _callbacks = callbacks ?? new AutomationHostCallbacks();
            _scheduler?.AttachHostCallbacks(_callbacks);
        }

        public void AttachV21Services(
            WebCompanionServerManager webCompanion,
            HostFortressService hostFortress,
            ZeroTierShieldService zeroTierShield)
        {
            _webCompanion = webCompanion;
            _hostFortress = hostFortress;
            _zeroTierShield = zeroTierShield;
            LoadWebCompanionConfigToUi();
            RefreshWebCompanionUi();
        }

        public void AttachDiscordBot(DiscordBotService discordBot, Action? onHostStateChanged = null)
        {
            if (_discordBot != null)
                _discordBot.StateChanged -= OnDiscordBotStateChanged;

            _discordBot = discordBot;
            _onHostStateChanged = onHostStateChanged;
            _discordBot.StateChanged += OnDiscordBotStateChanged;
            RefreshDiscordBotUi();
        }

        private void OnDiscordBotStateChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(OnDiscordBotStateChanged);
                return;
            }
            RefreshDiscordBotUi();
        }

        public void RefreshDiscordBotUi()
        {
            if (_discordBot == null || TxtDiscordBotStatus == null) return;

            bool connected = _discordBot.IsConnected;
            bool running = _discordBot.IsRunning;

            if (connected)
            {
                BadgeDiscordBotStatus.Background = (Brush)FindResource("OnlineGreenBgBrush");
                BadgeDiscordBotStatus.BorderBrush = (Brush)FindResource("OnlineGreenBorderBrush");
                TxtDiscordBotStatus.Foreground = (Brush)FindResource("OnlineGreenTextBrush");
            }
            else if (!string.IsNullOrWhiteSpace(_discordBot.LastError))
            {
                BadgeDiscordBotStatus.Background = (Brush)FindResource("WarnAmberBgBrush");
                BadgeDiscordBotStatus.BorderBrush = (Brush)FindResource("WarnAmberBorderBrush");
                TxtDiscordBotStatus.Foreground = (Brush)FindResource("WarnAmberTextBrush");
            }
            else
            {
                BadgeDiscordBotStatus.Background = (Brush)FindResource("BgInputBrush");
                BadgeDiscordBotStatus.BorderBrush = (Brush)FindResource("BorderControlBrush");
                TxtDiscordBotStatus.Foreground = (Brush)FindResource("TextSecondaryBrush");
            }

            TxtDiscordBotStatus.Text = string.IsNullOrWhiteSpace(_discordBot.StatusText)
                ? (running ? "Подключение..." : "Отключён")
                : _discordBot.StatusText;

            BtnToggleDiscordBot.Content = running ? "Остановить бота" : "Запустить бота";
            BtnToggleDiscordBot.Style = (Style)FindResource(running ? "QuietOutlineButton" : "GoldPrimaryButton");

            if (!string.IsNullOrWhiteSpace(_discordBot.LastError))
            {
                ShowBotBanner(_discordBot.LastError, isError: true, isWarn: false);
            }
        }

        public void SelectTab(int index)
        {
            switch (index)
            {
                case 0:
                    TabSchedule.IsChecked = true;
                    break;
                case 1:
                    TabNotifications.IsChecked = true;
                    break;
                case 2:
                    TabDoctor.IsChecked = true;
                    break;
                case 3:
                    TabWebCompanion.IsChecked = true;
                    break;
            }
        }

        public void OpenShareDialog()
        {
            if (_callbacks.OpenShareServerDialog != null)
            {
                _callbacks.OpenShareServerDialog();
                return;
            }

            try
            {
                var cfg = _callbacks.GetServerConfig?.Invoke() ?? new ServerConfig();
                var dlg = new ShareServerDialog(_toolsRoot, cfg)
                {
                    Owner = Window.GetWindow(this)
                };
                dlg.ShowDialog();
            }
            catch (Exception ex)
            {
                ShowNotifyBanner("Не удалось открыть окно приглашения: " + ex.Message, isError: true);
            }
        }

        private const string DoctorIdleButtonText = "Проверить сейчас";
        private bool _doctorRunning;

        public async Task WaitForDoctorIdleAsync()
        {
            while (_doctorRunning)
            {
                await Task.Delay(50);
            }
        }

        public async Task RunDoctorCheckAsync()
        {
            if (_doctorRunning)
            {
                return;
            }

            _doctorRunning = true;
            BtnRunDoctor.IsEnabled = false;
            BtnRunDoctor.Content = "Проверка...";

            try
            {
                var cfg = _callbacks.GetServerConfig?.Invoke() ?? new ServerConfig();
                string worldsDir = _callbacks.GetWorldsLocalDir?.Invoke()
                    ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"AppData\LocalLow\IronGate\Valheim\worlds_local");
                string backupsDir = _callbacks.GetBackupsDir?.Invoke()
                    ?? System.IO.Path.Combine(_toolsRoot, "backups");
                string serverBepDir = System.IO.Path.Combine(_toolsRoot, "server_bepinex");
                bool serverRunning = _callbacks.IsServerRunning?.Invoke() ?? false;

                DoctorReport report = await _doctor.RunFullCheckAsync(cfg, worldsDir, backupsDir, serverRunning, serverBepDir);
                _doctorHasRun = true;
                RenderDoctorReport(report);
            }
            catch (Exception ex)
            {
                TxtDoctorSummary.Text = "Ошибка диагностики: " + ex.Message;
                TxtDoctorSummary.Foreground = (Brush)FindResource("DangerRedTextBrush");
            }
            finally
            {
                _doctorRunning = false;
                BtnRunDoctor.Content = DoctorIdleButtonText;
                BtnRunDoctor.IsEnabled = true;
            }
        }

        private void LoadConfigToUi(AutomationConfig cfg)
        {
            // Расписание
            ChkRestartEnabled.IsChecked = cfg.ScheduledRestart.Enabled;
            SelectComboByTag(CmbRestartMode, cfg.ScheduledRestart.Mode);
            TxtDailyTime.Text = string.IsNullOrWhiteSpace(cfg.ScheduledRestart.DailyTime) ? "05:00" : cfg.ScheduledRestart.DailyTime;
            TxtIntervalHours.Text = Math.Clamp(cfg.ScheduledRestart.IntervalHours, 1, 168).ToString();
            ChkWarnInChat.IsChecked = cfg.ScheduledRestart.WarnInChat;
            ChkBackupBeforeRestart.IsChecked = cfg.ScheduledRestart.BackupBeforeRestart;
            ChkRestartOnlyWhenEmpty.IsChecked = cfg.ScheduledRestart.OnlyWhenEmpty;
            UpdateRestartModeFields();

            // Автостоп
            ChkIdleEnabled.IsChecked = cfg.IdleAutoStop.Enabled;
            SelectComboByTag(CmbIdleMinutes, cfg.IdleAutoStop.IdleMinutes.ToString());
            TxtGraceMinutes.Text = Math.Clamp(cfg.IdleAutoStop.StartupGraceMinutes, 0, 120).ToString();
            ChkSaveBeforeIdleStop.IsChecked = cfg.IdleAutoStop.SaveBeforeStop;

            // Объявления
            ChkAnnounceEnabled.IsChecked = cfg.PeriodicAnnouncements.Enabled;
            TxtAnnounceInterval.Text = Math.Clamp(cfg.PeriodicAnnouncements.IntervalMinutes, 5, 720).ToString();
            TxtAnnouncementsList.Text = string.Join(Environment.NewLine, cfg.PeriodicAnnouncements.Messages ?? new List<string>());

            // Уведомления и Discord-бот
            var bot = cfg.DiscordBot ?? new DiscordBotConfig();
            _suppressTokenValidation = true;
            try
            {
                ChkDiscordBotEnabled.IsChecked = bot.DiscordBotEnabled;
                PwdDiscordBotToken.Password = bot.DiscordBotTokenProtected ?? "";
                TxtDiscordBotTokenPlain.Text = bot.DiscordBotTokenProtected ?? "";
            }
            finally
            {
                _suppressTokenValidation = false;
            }
            _selectedDiscordChannelId = (bot.DiscordChannelId ?? "").Trim();
            _discordGuildId = (bot.DiscordGuildId ?? "").Trim();
            _discordControlPanelMessageId = (bot.DiscordControlPanelMessageId ?? "").Trim();
            _discordControlPanelChannelId = (bot.DiscordControlPanelChannelId ?? "").Trim();
            _discordStatusMessageId = (bot.DiscordStatusMessageId ?? "").Trim();
            _discordStatusChannelId = (bot.DiscordStatusChannelId ?? "").Trim();
            _discordLastSummaryDate = (bot.DiscordLastSummaryDate ?? "").Trim();
            CmbDiscordChannels.SelectedItem = null;
            CmbDiscordChannels.Text = _selectedDiscordChannelId;
            ChkDiscordBridgeEvents.IsChecked = bot.DiscordBridgeEvents;
            ChkDiscordAutoStart.IsChecked = bot.DiscordAutoStartWithServer;
            ChkDiscordDailySummary.IsChecked = bot.DiscordDailySummaryEnabled;
            TxtDiscordSummaryTime.Text = string.IsNullOrWhiteSpace(bot.DiscordDailySummaryTime) ? "05:00" : bot.DiscordDailySummaryTime;
            ChkDiscordSkipEmpty.IsChecked = bot.DiscordSkipEmptyDailySummary;
            UpdateBotTokenHintState(showBannerOnError: false);

            var n = cfg.Notifications;
            ChkNotifyEnabled.IsChecked = n.Enabled;
            if (string.Equals(n.Channel, "Telegram", StringComparison.OrdinalIgnoreCase))
                RadChannelTelegram.IsChecked = true;
            else
                RadChannelDiscord.IsChecked = true;

            PwdDiscordWebhook.Password = n.DiscordWebhookUrl ?? "";
            TxtDiscordWebhookPlain.Text = n.DiscordWebhookUrl ?? "";
            PwdTelegramToken.Password = n.TelegramBotToken ?? "";
            TxtTelegramTokenPlain.Text = n.TelegramBotToken ?? "";
            TxtTelegramChatId.Text = n.TelegramChatId ?? "";
            int cooldownMin = Math.Clamp((int)Math.Round(n.CooldownSeconds / 60.0), 0, 60);
            TxtCooldownMin.Text = cooldownMin.ToString();

            ChkEvStarted.IsChecked = n.NotifyServerStarted;
            ChkEvStopped.IsChecked = n.NotifyServerStopped;
            ChkEvCrashed.IsChecked = n.NotifyServerCrashed;
            ChkEvPlayers.IsChecked = n.NotifyPlayerJoinLeave;
            ChkEvBackup.IsChecked = n.NotifyBackupCreated;
            ChkEvHealth.IsChecked = n.NotifyHealthAlert;
            UpdateNotificationChannelFields();
        }

        private AutomationConfig BuildConfigFromUi()
        {
            string mode = (CmbRestartMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "DailyTime";
            int intervalHours = int.TryParse(TxtIntervalHours.Text.Trim(), out int ih) ? Math.Clamp(ih, 1, 168) : 12;
            string dailyTime = SchedulerService.ParseDailyTime(TxtDailyTime.Text).ToString(@"hh\:mm");

            int idleMin = int.TryParse((CmbIdleMinutes.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int im) ? im : 60;
            int graceMin = int.TryParse(TxtGraceMinutes.Text.Trim(), out int gm) ? Math.Clamp(gm, 0, 120) : 15;
            int announceMin = int.TryParse(TxtAnnounceInterval.Text.Trim(), out int am) ? Math.Clamp(am, 5, 720) : 45;
            int cooldownMin = int.TryParse(TxtCooldownMin.Text.Trim(), out int cm) ? Math.Clamp(cm, 0, 60) : 1;
            int cooldownSec = cooldownMin * 60;

            var messages = TxtAnnouncementsList.Text
                .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();

            string rawBotToken = GetCurrentBotTokenRaw();
            var tokValidation = DiscordBotService.ValidateTokenFormat(rawBotToken);
            string botToken = tokValidation.CleanToken;
            string channelId = GetSelectedDiscordChannelId();
            string discordUrl = _discordSecretVisible ? TxtDiscordWebhookPlain.Text.Trim() : PwdDiscordWebhook.Password.Trim();
            string tgToken = _telegramSecretVisible ? TxtTelegramTokenPlain.Text.Trim() : PwdTelegramToken.Password.Trim();

            return new AutomationConfig
            {
                ScheduledRestart = new ScheduledRestartConfig
                {
                    Enabled = ChkRestartEnabled.IsChecked == true,
                    Mode = mode,
                    DailyTime = dailyTime,
                    IntervalHours = intervalHours,
                    WarnInChat = ChkWarnInChat.IsChecked == true,
                    BackupBeforeRestart = ChkBackupBeforeRestart.IsChecked == true,
                    OnlyWhenEmpty = ChkRestartOnlyWhenEmpty.IsChecked == true
                },
                IdleAutoStop = new IdleAutoStopConfig
                {
                    Enabled = ChkIdleEnabled.IsChecked == true,
                    IdleMinutes = idleMin,
                    StartupGraceMinutes = graceMin,
                    SaveBeforeStop = ChkSaveBeforeIdleStop.IsChecked == true
                },
                PeriodicAnnouncements = new PeriodicAnnouncementConfig
                {
                    Enabled = ChkAnnounceEnabled.IsChecked == true,
                    IntervalMinutes = announceMin,
                    Messages = messages
                },
                DiscordBot = new DiscordBotConfig
                {
                    DiscordBotEnabled = ChkDiscordBotEnabled.IsChecked == true,
                    DiscordBotTokenProtected = botToken,
                    DiscordChannelId = channelId,
                    DiscordGuildId = _discordGuildId,
                    DiscordControlPanelMessageId = _discordControlPanelMessageId,
                    DiscordControlPanelChannelId = _discordControlPanelChannelId,
                    DiscordStatusMessageId = _discordStatusMessageId,
                    DiscordStatusChannelId = _discordStatusChannelId,
                    DiscordAutoStartWithServer = ChkDiscordAutoStart.IsChecked == true,
                    DiscordBridgeEvents = ChkDiscordBridgeEvents.IsChecked == true,
                    DiscordDailySummaryEnabled = ChkDiscordDailySummary.IsChecked == true,
                    DiscordDailySummaryTime = SchedulerService.ParseDailyTime(TxtDiscordSummaryTime.Text).ToString(@"hh\:mm"),
                    DiscordSkipEmptyDailySummary = ChkDiscordSkipEmpty.IsChecked == true,
                    DiscordLastSummaryDate = _discordLastSummaryDate
                },
                Notifications = new NotificationConfig
                {
                    Enabled = ChkNotifyEnabled.IsChecked == true,
                    Channel = RadChannelTelegram.IsChecked == true ? "Telegram" : "Discord",
                    DiscordWebhookUrl = discordUrl,
                    TelegramBotToken = tgToken,
                    TelegramChatId = TxtTelegramChatId.Text.Trim(),
                    NotifyServerStarted = ChkEvStarted.IsChecked == true,
                    NotifyServerStopped = ChkEvStopped.IsChecked == true,
                    NotifyServerCrashed = ChkEvCrashed.IsChecked == true,
                    NotifyPlayerJoinLeave = ChkEvPlayers.IsChecked == true,
                    NotifyBackupCreated = ChkEvBackup.IsChecked == true,
                    NotifyHealthAlert = ChkEvHealth.IsChecked == true,
                    CooldownSeconds = cooldownSec
                }
            };
        }

        private void OnSchedulerStatusUpdated(SchedulerStatusSnapshot snap)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(() => OnSchedulerStatusUpdated(snap));
                return;
            }

            TxtNextRestartStatus.Text = snap.NextRestartText;
            TxtIdleStopStatus.Text = snap.IdleStatusText;
            TxtSchedulerLastAction.Text = snap.LastActionText;
        }

        private void RenderDoctorReport(DoctorReport report)
        {
            _lastDoctorHasDefenderCard = report.Checks.Any(c => string.Equals(c.Id, "host_defender", StringComparison.OrdinalIgnoreCase));
            PanelDoctorCards.Children.Clear();

            string summary = $"Итог проверки: в норме {report.OkCount}, предупреждений {report.WarningCount}, ошибок {report.ErrorCount}";
            TxtDoctorSummary.Text = summary;
            TxtDoctorSummary.Foreground = report.ErrorCount > 0
                ? (Brush)FindResource("DangerRedTextBrush")
                : (report.WarningCount > 0
                    ? (Brush)FindResource("WarnAmberTextBrush")
                    : (Brush)FindResource("OnlineGreenTextBrush"));
            TxtDoctorTimestamp.Text = $"Проверено в {report.CheckedAtLocal:HH:mm:ss}";

            foreach (var check in report.Checks)
            {
                PanelDoctorCards.Children.Add(BuildDoctorCard(check));
            }
        }

        private Border BuildDoctorCard(DoctorCheckItem item)
        {
            var (badgeBg, badgeBorder, badgeFg, badgeText, dotBrush) = item.Status switch
            {
                DoctorCheckStatus.Ok => (
                    (Brush)FindResource("OnlineGreenBgBrush"),
                    (Brush)FindResource("OnlineGreenBorderBrush"),
                    (Brush)FindResource("OnlineGreenTextBrush"),
                    "НОРМА",
                    (Brush)FindResource("OnlineGreenBrush")),
                DoctorCheckStatus.Info => (
                    new SolidColorBrush(Color.FromRgb(0x13, 0x1D, 0x2B)),
                    new SolidColorBrush(Color.FromRgb(0x27, 0x3D, 0x5B)),
                    new SolidColorBrush(Color.FromRgb(0x8E, 0xB8, 0xEB)),
                    "ИНФО",
                    new SolidColorBrush(Color.FromRgb(0x5B, 0x9B, 0xD5))),
                DoctorCheckStatus.Warning => (
                    (Brush)FindResource("WarnAmberBgBrush"),
                    (Brush)FindResource("WarnAmberBorderBrush"),
                    (Brush)FindResource("WarnAmberTextBrush"),
                    "ВНИМАНИЕ",
                    (Brush)FindResource("WarnAmberBrush")),
                _ => (
                    (Brush)FindResource("DangerRedBgBrush"),
                    (Brush)FindResource("DangerRedBorderBrush"),
                    (Brush)FindResource("DangerRedTextBrush"),
                    "ОШИБКА",
                    (Brush)FindResource("DangerRedBrush"))
            };

            var card = new Border
            {
                Style = (Style)FindResource("SurfaceCard"),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 0, 0, 9)
            };

            var root = new Grid();
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Border
            {
                Width = 10,
                Height = 10,
                CornerRadius = new CornerRadius(5),
                Background = dotBrush,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 6, 12, 0)
            };
            Grid.SetColumn(dot, 0);
            root.Children.Add(dot);

            var stack = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            var headerRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            headerRow.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            });

            var statusPill = new Border
            {
                Background = badgeBg,
                BorderBrush = badgeBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 1, 7, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = badgeText,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = badgeFg
                }
            };
            headerRow.Children.Add(statusPill);
            stack.Children.Add(headerRow);

            stack.Children.Add(new TextBlock
            {
                Text = item.Summary,
                FontSize = 12.5,
                Foreground = badgeFg,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 2)
            });

            if (!string.IsNullOrWhiteSpace(item.Details))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = item.Details,
                    FontSize = 11.5,
                    FontFamily = (FontFamily)FindResource("MonoFontFamily"),
                    Foreground = (Brush)FindResource("TextSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 2)
                });
            }

            if (!string.IsNullOrWhiteSpace(item.Advice))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = item.Advice,
                    FontSize = 11.5,
                    Foreground = (Brush)FindResource("TextMutedBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }

            Grid.SetColumn(stack, 1);
            root.Children.Add(stack);

            if (item.CanAutoFixFirewall)
            {
                var btnFix = new Button
                {
                    Content = "Открыть порты (админ)",
                    Style = (Style)FindResource("GoldOutlineButton"),
                    Padding = new Thickness(12, 6, 12, 6),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                btnFix.Click += async (_, _) =>
                {
                    btnFix.IsEnabled = false;
                    ShowDoctorBanner("Открываем порты UDP в Брандмауэре Windows...", isError: false, isInfo: true);
                    int port = _callbacks.GetPort?.Invoke() ?? _callbacks.GetServerConfig?.Invoke()?.Port ?? 2456;
                    var res = await new NetworkService().OpenFirewallPortsElevatedAsync(port);
                    ShowDoctorBanner(res.Message, isError: !res.Ok);
                    await RunDoctorCheckAsync();
                    _onHostStateChanged?.Invoke();
                };
                Grid.SetColumn(btnFix, 2);
                root.Children.Add(btnFix);
            }
            else if (item.CanAutoFixZeroTierPrivate && item.ZeroTierInterfaceIndex > 0)
            {
                var btnFixZt = new Button
                {
                    Content = "Сделать Private (админ)",
                    Style = (Style)FindResource("GoldOutlineButton"),
                    Padding = new Thickness(12, 6, 12, 6),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0)
                };
                btnFixZt.Click += async (_, _) =>
                {
                    btnFixZt.IsEnabled = false;
                    ShowDoctorBanner("Запрос прав администратора для перевода ZeroTier в частную сеть...", isError: false, isInfo: true);
                    var svc = _zeroTierShield ?? new ZeroTierShieldService();
                    var res = await svc.FixZeroTierToPrivateUacAsync(item.ZeroTierInterfaceIndex);
                    ShowDoctorBanner(res.Message, isError: !res.Ok);
                    await RunDoctorCheckAsync();
                    _onHostStateChanged?.Invoke();
                };
                Grid.SetColumn(btnFixZt, 2);
                root.Children.Add(btnFixZt);
            }

            card.Child = root;
            return card;
        }

        private async void SubTab_Checked(object sender, RoutedEventArgs e)
        {
            if (PanelSchedule == null || PanelNotifications == null || PanelDoctor == null || PanelWebCompanion == null)
                return;

            PanelSchedule.Visibility = TabSchedule.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelNotifications.Visibility = TabNotifications.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelDoctor.Visibility = TabDoctor.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelWebCompanion.Visibility = TabWebCompanion.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

            if (TabDoctor.IsChecked == true && !_doctorHasRun && _initialized)
            {
                await RunDoctorCheckAsync();
            }
            else if (TabWebCompanion.IsChecked == true)
            {
                if (!_webLoaded) LoadWebCompanionConfigToUi();
                RefreshWebCompanionUi();
            }
        }

        private void LoadWebCompanionConfigToUi()
        {
            if (_webCompanion == null || TxtWebPort == null) return;
            var cfg = _webCompanion.CurrentConfig;
            TxtWebPort.Text = (cfg.Port is >= 1024 and <= 65535 ? cfg.Port : 8088).ToString();
            ChkWebAutoStart.IsChecked = cfg.AutoStartWithServer;
            _webLoaded = true;
        }

        public void RefreshWebCompanionUi()
        {
            if (_webCompanion == null || TxtWebStatus == null) return;
            bool running = _webCompanion.IsRunning;

            BadgeWebStatus.Background = (Brush)FindResource(running ? "OnlineGreenBgBrush" : "BgInputBrush");
            BadgeWebStatus.BorderBrush = (Brush)FindResource(running ? "OnlineGreenBorderBrush" : "BorderControlBrush");
            TxtWebStatus.Foreground = (Brush)FindResource(running ? "OnlineGreenTextBrush" : "TextSecondaryBrush");
            TxtWebStatus.Text = running ? $"Запущен на порту {_webCompanion.Port}" : "Остановлен";

            BtnToggleWebCompanion.Content = running ? "Остановить веб-пульт" : "Запустить веб-пульт";
            BtnToggleWebCompanion.Style = (Style)FindResource(running ? "QuietOutlineButton" : "GoldPrimaryButton");

            TxtWebAssetsWarning.Visibility = _webCompanion.WebAssetsFound ? Visibility.Collapsed : Visibility.Visible;
            TxtWebFriendUrl.Text = _webCompanion.UrlForFriends;
            TxtWebAltUrls.Text = $"Локально: {_webCompanion.UrlForLocal}  |  LAN: {_webCompanion.UrlForLan}";
        }

        private async void BtnToggleWebCompanion_Click(object sender, RoutedEventArgs e)
        {
            if (_webCompanion == null) return;
            BtnToggleWebCompanion.IsEnabled = false;
            try
            {
                if (_webCompanion.IsRunning)
                {
                    await _webCompanion.StopAsync();
                    var cfg = _webCompanion.CurrentConfig;
                    cfg.Enabled = false;
                    _webCompanion.SaveConfig(cfg);
                    ShowWebBanner("Веб-пульт остановлен и порт освобождён.", isError: false, isWarn: false);
                }
                else
                {
                    if (!TrySaveWebFormToConfig(out string errMsg))
                    {
                        ShowWebBanner(errMsg, isError: true, isWarn: false);
                        return;
                    }
                    var cfg = _webCompanion.CurrentConfig;
                    cfg.Enabled = true;
                    _webCompanion.SaveConfig(cfg);

                    var (ok, msg) = await _webCompanion.StartFromConfigAsync();
                    if (ok && _webCompanion.PinWasAutoGenerated && !string.IsNullOrWhiteSpace(_webCompanion.LastGeneratedPin))
                    {
                        ShowWebBanner($"Веб-пульт запущен! Сгенерирован одноразовый PIN администратора: {_webCompanion.LastGeneratedPin} (запишите его, на диске он хранится только в зашифрованном виде).", isError: false, isWarn: true);
                    }
                    else
                    {
                        ShowWebBanner(msg, isError: !ok, isWarn: false);
                    }
                }
            }
            catch (Exception ex)
            {
                ShowWebBanner("Ошибка управления веб-пультом: " + ex.Message, isError: true, isWarn: false);
            }
            finally
            {
                RefreshWebCompanionUi();
                BtnToggleWebCompanion.IsEnabled = true;
            }
        }

        private void BtnSaveWebSettings_Click(object sender, RoutedEventArgs e)
        {
            if (_webCompanion == null) return;
            if (!TrySaveWebFormToConfig(out string errMsg))
            {
                ShowWebBanner(errMsg, isError: true, isWarn: false);
                return;
            }

            TxtWebSaveInfo.Text = $"Настройки веб-пульта сохранены ({DateTime.Now:HH:mm:ss})";
            TxtWebSaveInfo.Foreground = (Brush)FindResource("OnlineGreenTextBrush");
            ShowWebBanner("Настройки веб-пульта сохранены.", isError: false, isWarn: false);
            RefreshWebCompanionUi();
        }

        private bool TrySaveWebFormToConfig(out string error)
        {
            error = "";
            if (_webCompanion == null) { error = "Менеджер веб-пульта не инициализирован."; return false; }

            if (!int.TryParse(TxtWebPort.Text.Trim(), out int port) || port < 1024 || port > 65535)
            {
                error = "Порт веб-пульта должен быть числом от 1024 до 65535.";
                return false;
            }

            var cfg = _webCompanion.CurrentConfig;
            cfg.Port = port;
            cfg.AutoStartWithServer = ChkWebAutoStart.IsChecked == true;
            _webCompanion.SaveConfig(cfg);

            string newPin = PwdWebAdminPin.Password.Trim();
            if (newPin.Length > 0)
            {
                if (newPin.Length < 4 || newPin.Length > 24)
                {
                    error = "PIN-код администратора должен содержать от 4 до 24 символов.";
                    return false;
                }
                _webCompanion.SetAdminPin(newPin);
                PwdWebAdminPin.Password = "";
            }
            return true;
        }

        private void BtnCopyWebUrl_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string url = TxtWebFriendUrl.Text;
                if (string.IsNullOrWhiteSpace(url)) return;
                Clipboard.SetText(url);
                ShowWebBanner($"Ссылка скопирована: {url}", isError: false, isWarn: false);
            }
            catch (Exception ex)
            {
                ShowWebBanner("Не удалось скопировать ссылку: " + ex.Message, isError: true, isWarn: false);
            }
        }

        private void BtnOpenWebUrl_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string url = _webCompanion?.UrlForLocal ?? TxtWebFriendUrl.Text;
                if (string.IsNullOrWhiteSpace(url)) return;
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ShowWebBanner("Не удалось открыть браузер: " + ex.Message, isError: true, isWarn: false);
            }
        }

        private void ShowWebBanner(string message, bool isError, bool isWarn)
        {
            TxtWebResult.Text = message;
            if (isError)
            {
                BannerWebResult.Background = (Brush)FindResource("DangerRedBgBrush");
                BannerWebResult.BorderBrush = (Brush)FindResource("DangerRedBorderBrush");
                TxtWebResult.Foreground = (Brush)FindResource("DangerRedTextBrush");
            }
            else if (isWarn)
            {
                BannerWebResult.Background = (Brush)FindResource("WarnAmberBgBrush");
                BannerWebResult.BorderBrush = (Brush)FindResource("WarnAmberBorderBrush");
                TxtWebResult.Foreground = (Brush)FindResource("WarnAmberTextBrush");
            }
            else
            {
                BannerWebResult.Background = (Brush)FindResource("OnlineGreenBgBrush");
                BannerWebResult.BorderBrush = (Brush)FindResource("OnlineGreenBorderBrush");
                TxtWebResult.Foreground = (Brush)FindResource("OnlineGreenTextBrush");
            }
            BannerWebResult.Visibility = Visibility.Visible;
        }

        private void CmbRestartMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateRestartModeFields();
        }

        private void UpdateRestartModeFields()
        {
            if (PanelDailyTime == null || PanelIntervalHours == null || CmbRestartMode == null)
                return;
            string mode = (CmbRestartMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "DailyTime";
            bool isDaily = string.Equals(mode, "DailyTime", StringComparison.OrdinalIgnoreCase);
            PanelDailyTime.IsEnabled = isDaily;
            PanelDailyTime.Opacity = isDaily ? 1.0 : 0.45;
            PanelIntervalHours.IsEnabled = !isDaily;
            PanelIntervalHours.Opacity = !isDaily ? 1.0 : 0.45;
        }

        private void NotifyChannel_Changed(object sender, RoutedEventArgs e)
        {
            UpdateNotificationChannelFields();
        }

        private void UpdateNotificationChannelFields()
        {
            if (PanelDiscordFields == null || PanelTelegramFields == null) return;
            bool isTg = RadChannelTelegram.IsChecked == true;
            PanelDiscordFields.Visibility = isTg ? Visibility.Collapsed : Visibility.Visible;
            PanelTelegramFields.Visibility = isTg ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BtnToggleDiscordSecret_Click(object sender, RoutedEventArgs e)
        {
            _discordSecretVisible = !_discordSecretVisible;
            if (_discordSecretVisible)
            {
                TxtDiscordWebhookPlain.Text = PwdDiscordWebhook.Password;
                PwdDiscordWebhook.Visibility = Visibility.Collapsed;
                TxtDiscordWebhookPlain.Visibility = Visibility.Visible;
                BtnToggleDiscordSecret.Content = "Скрыть";
            }
            else
            {
                PwdDiscordWebhook.Password = TxtDiscordWebhookPlain.Text;
                TxtDiscordWebhookPlain.Visibility = Visibility.Collapsed;
                PwdDiscordWebhook.Visibility = Visibility.Visible;
                BtnToggleDiscordSecret.Content = "Показать";
            }
        }

        private void BtnToggleTelegramSecret_Click(object sender, RoutedEventArgs e)
        {
            _telegramSecretVisible = !_telegramSecretVisible;
            if (_telegramSecretVisible)
            {
                TxtTelegramTokenPlain.Text = PwdTelegramToken.Password;
                PwdTelegramToken.Visibility = Visibility.Collapsed;
                TxtTelegramTokenPlain.Visibility = Visibility.Visible;
                BtnToggleTelegramSecret.Content = "Скрыть";
            }
            else
            {
                PwdTelegramToken.Password = TxtTelegramTokenPlain.Text;
                TxtTelegramTokenPlain.Visibility = Visibility.Collapsed;
                PwdTelegramToken.Visibility = Visibility.Visible;
                BtnToggleTelegramSecret.Content = "Показать";
            }
        }

        private void BtnSaveAutomation_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var updated = BuildConfigFromUi();
                if (_scheduler != null)
                {
                    _scheduler.SaveConfig(updated);
                }
                else
                {
                    AutomationConfigStore.Save(_toolsRoot, updated);
                    _notifier?.UpdateConfig(updated.Notifications);
                }

                _discordBot?.UpdateConfig(updated.DiscordBot);

                TxtScheduleSaveInfo.Text = $"Настройки сохранены ({DateTime.Now:HH:mm:ss})";
                TxtScheduleSaveInfo.Foreground = (Brush)FindResource("OnlineGreenTextBrush");
                ShowNotifyBanner("Настройки сохранены. Токены и адреса хранятся в зашифрованном виде на этом ПК.", isError: false);
            }
            catch (Exception ex)
            {
                TxtScheduleSaveInfo.Text = "Ошибка сохранения: " + ex.Message;
                TxtScheduleSaveInfo.Foreground = (Brush)FindResource("DangerRedTextBrush");
                ShowNotifyBanner("Ошибка сохранения: " + ex.Message, isError: true);
            }
        }

        private async void BtnTestNotification_Click(object sender, RoutedEventArgs e)
        {
            BtnTestNotification.IsEnabled = false;
            string prevLabel = BtnTestNotification.Content?.ToString() ?? "Отправить тестовое уведомление";
            BtnTestNotification.Content = "Отправка...";

            try
            {
                var draft = BuildConfigFromUi().Notifications;
                var notifier = _notifier ?? new WebhookNotificationService();
                bool disposeLocal = _notifier == null;
                try
                {
                    var res = await notifier.SendTestAsync(draft);
                    ShowNotifyBanner(res.Message, isError: !res.Ok);
                }
                finally
                {
                    if (disposeLocal)
                        notifier.Dispose();
                }
            }
            catch (Exception ex)
            {
                ShowNotifyBanner("Ошибка тестовой отправки: " + ex.Message, isError: true);
            }
            finally
            {
                BtnTestNotification.Content = prevLabel;
                BtnTestNotification.IsEnabled = true;
            }
        }

        private async void BtnRunDoctor_Click(object sender, RoutedEventArgs e)
        {
            await RunDoctorCheckAsync();
        }

        private void BtnOpenShareDialog_Click(object sender, RoutedEventArgs e)
        {
            OpenShareDialog();
        }

        private string GetCurrentBotTokenRaw()
        {
            return _botTokenVisible ? TxtDiscordBotTokenPlain.Text : PwdDiscordBotToken.Password;
        }

        private string GetSelectedDiscordChannelId()
        {
            if (CmbDiscordChannels.SelectedItem is DiscordTextChannelItem item && !string.IsNullOrWhiteSpace(item.ChannelId))
                return item.ChannelId.Trim();

            string typed = (CmbDiscordChannels.Text ?? "").Trim();
            if (typed.All(ch => ch >= '0' && ch <= '9') && typed.Length >= 10)
                return typed;

            var match = _discordChannels.FirstOrDefault(c => string.Equals(c.DisplayLabel, typed, StringComparison.OrdinalIgnoreCase));
            if (match != null)
                return match.ChannelId;

            return _selectedDiscordChannelId;
        }

        private void DiscordBotToken_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressTokenValidation) return;
            UpdateBotTokenHintState(showBannerOnError: true);
        }

        private void UpdateBotTokenHintState(bool showBannerOnError)
        {
            string raw = GetCurrentBotTokenRaw();
            var validation = DiscordBotService.ValidateTokenFormat(raw);
            if (!validation.IsValid)
            {
                _cachedDiscordBotId = "";
                if (BtnInviteDiscordBot != null)
                    BtnInviteDiscordBot.Opacity = 0.72;
                if (showBannerOnError && !string.IsNullOrWhiteSpace(raw))
                    ShowBotBanner(validation.ErrorMessage ?? "Неверный формат токена.", isError: false, isWarn: true);
                return;
            }

            string? extractedId = DiscordBotService.ExtractBotIdFromToken(validation.CleanToken);
            if (!string.IsNullOrWhiteSpace(extractedId))
                _cachedDiscordBotId = extractedId;

            if (BtnInviteDiscordBot != null)
                BtnInviteDiscordBot.Opacity = 1.0;
        }

        private void CmbDiscordChannels_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbDiscordChannels.SelectedItem is DiscordTextChannelItem item)
            {
                _selectedDiscordChannelId = item.ChannelId;
                if (!string.IsNullOrWhiteSpace(item.GuildId))
                    _discordGuildId = item.GuildId;
            }
        }

        private void ApplyFetchedDiscordChannels(List<DiscordTextChannelItem> channels)
        {
            string keepId = GetSelectedDiscordChannelId();
            _discordChannels.Clear();
            _discordChannels.AddRange(channels);
            CmbDiscordChannels.ItemsSource = null;
            CmbDiscordChannels.ItemsSource = _discordChannels;

            if (channels.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(keepId))
                    CmbDiscordChannels.Text = keepId;
                return;
            }

            DiscordTextChannelItem? toSelect = null;
            if (!string.IsNullOrWhiteSpace(keepId))
                toSelect = channels.FirstOrDefault(c => string.Equals(c.ChannelId, keepId, StringComparison.Ordinal));

            toSelect ??= channels[0];
            CmbDiscordChannels.SelectedItem = toSelect;
            _selectedDiscordChannelId = toSelect.ChannelId;
            if (!string.IsNullOrWhiteSpace(toSelect.GuildId))
                _discordGuildId = toSelect.GuildId;
        }

        private void BtnToggleBotToken_Click(object sender, RoutedEventArgs e)
        {
            _suppressTokenValidation = true;
            try
            {
                _botTokenVisible = !_botTokenVisible;
                if (_botTokenVisible)
                {
                    TxtDiscordBotTokenPlain.Text = PwdDiscordBotToken.Password;
                    PwdDiscordBotToken.Visibility = Visibility.Collapsed;
                    TxtDiscordBotTokenPlain.Visibility = Visibility.Visible;
                    BtnToggleBotToken.Content = "Скрыть";
                }
                else
                {
                    PwdDiscordBotToken.Password = TxtDiscordBotTokenPlain.Text;
                    TxtDiscordBotTokenPlain.Visibility = Visibility.Collapsed;
                    PwdDiscordBotToken.Visibility = Visibility.Visible;
                    BtnToggleBotToken.Content = "Показать";
                }
            }
            finally
            {
                _suppressTokenValidation = false;
            }
            UpdateBotTokenHintState(showBannerOnError: false);
        }

        private async void BtnInviteDiscordBot_Click(object sender, RoutedEventArgs e)
        {
            string raw = GetCurrentBotTokenRaw();
            var validation = DiscordBotService.ValidateTokenFormat(raw);
            if (!validation.IsValid)
            {
                string msg = string.IsNullOrWhiteSpace(raw)
                    ? "Сначала вставьте токен со вкладки Bot -> Reset Token, и панель сама создаст ссылку приглашения."
                    : (validation.ErrorMessage ?? "Проверьте токен бота.");
                ShowBotBanner(msg, isError: false, isWarn: true);
                return;
            }

            string? botId = DiscordBotService.ExtractBotIdFromToken(validation.CleanToken);
            if (string.IsNullOrWhiteSpace(botId))
                botId = _cachedDiscordBotId;

            if (string.IsNullOrWhiteSpace(botId) && _discordBot != null)
            {
                BtnInviteDiscordBot.IsEnabled = false;
                try
                {
                    var fetched = await _discordBot.FetchAccessibleTextChannelsAsync(validation.CleanToken);
                    if (!string.IsNullOrWhiteSpace(fetched.BotId))
                    {
                        botId = fetched.BotId;
                        _cachedDiscordBotId = fetched.BotId;
                    }
                    if (!fetched.Ok)
                    {
                        ShowBotBanner(fetched.Message, isError: true, isWarn: false);
                        return;
                    }
                }
                finally
                {
                    BtnInviteDiscordBot.IsEnabled = true;
                }
            }

            if (string.IsNullOrWhiteSpace(botId))
            {
                ShowBotBanner("Не удалось определить ID бота из токена. Нажмите \"Обновить список чатов\" или проверьте, что токен скопирован полностью.", isError: true, isWarn: false);
                return;
            }

            try
            {
                string inviteUrl = DiscordBotService.BuildBotInviteUrl(botId);
                Process.Start(new ProcessStartInfo(inviteUrl) { UseShellExecute = true });
                ShowBotBanner("Открыта страница приглашения бота в браузере. Выберите ваш сервер Discord, подтвердите права и нажмите \"Обновить список чатов\".", isError: false, isWarn: false);
            }
            catch (Exception ex)
            {
                ShowBotBanner("Не удалось открыть браузер: " + ex.Message, isError: true, isWarn: false);
            }
        }

        private async void BtnRefreshDiscordChannels_Click(object sender, RoutedEventArgs e)
        {
            if (_discordBot == null) return;
            string raw = GetCurrentBotTokenRaw();
            var validation = DiscordBotService.ValidateTokenFormat(raw);
            if (!validation.IsValid)
            {
                ShowBotBanner(validation.ErrorMessage ?? "Проверьте токен бота.", isError: false, isWarn: true);
                return;
            }

            BtnRefreshDiscordChannels.IsEnabled = false;
            ShowBotBanner("Загружаем список серверов и текстовых чатов...", isError: false, isWarn: false);
            try
            {
                var res = await _discordBot.FetchAccessibleTextChannelsAsync(validation.CleanToken);
                if (!string.IsNullOrWhiteSpace(res.BotId))
                    _cachedDiscordBotId = res.BotId;

                if (!res.Ok)
                {
                    ShowBotBanner(res.Message, isError: true, isWarn: false);
                    return;
                }

                ApplyFetchedDiscordChannels(res.Channels);
                ShowBotBanner(res.Message, isError: false, isWarn: res.GuildCount == 0 || res.Channels.Count == 0);
            }
            catch (Exception ex)
            {
                ShowBotBanner("Ошибка обновления списка чатов: " + ex.Message, isError: true, isWarn: false);
            }
            finally
            {
                BtnRefreshDiscordChannels.IsEnabled = true;
            }
        }

        private async void BtnVerifyDiscordBot_Click(object sender, RoutedEventArgs e)
        {
            if (_discordBot == null) return;
            string raw = GetCurrentBotTokenRaw();
            var validation = DiscordBotService.ValidateTokenFormat(raw);
            if (!validation.IsValid)
            {
                ShowBotBanner(validation.ErrorMessage ?? "Проверьте токен бота.", isError: false, isWarn: true);
                return;
            }

            BtnVerifyDiscordBot.IsEnabled = false;
            ShowBotBanner("Проверяем токен и загружаем текстовые чаты...", isError: false, isWarn: false);
            try
            {
                var listRes = await _discordBot.FetchAccessibleTextChannelsAsync(validation.CleanToken);
                if (!string.IsNullOrWhiteSpace(listRes.BotId))
                    _cachedDiscordBotId = listRes.BotId;

                if (!listRes.Ok)
                {
                    ShowBotBanner(listRes.Message, isError: true, isWarn: false);
                    return;
                }

                ApplyFetchedDiscordChannels(listRes.Channels);

                if (listRes.GuildCount == 0 || listRes.Channels.Count == 0)
                {
                    ShowBotBanner(listRes.Message, isError: false, isWarn: true);
                    return;
                }

                string channelId = GetSelectedDiscordChannelId();
                var res = await _discordBot.VerifyConnectionAsync(validation.CleanToken, channelId);
                if (!string.IsNullOrWhiteSpace(res.GuildId))
                    _discordGuildId = res.GuildId;
                ShowBotBanner(res.Message, isError: !res.Ok, isWarn: false);
            }
            catch (Exception ex)
            {
                ShowBotBanner("Ошибка проверки: " + ex.Message, isError: true, isWarn: false);
            }
            finally
            {
                BtnVerifyDiscordBot.IsEnabled = true;
            }
        }

        private async void BtnPublishDiscordPanel_Click(object sender, RoutedEventArgs e)
        {
            if (_discordBot == null) return;
            var validation = DiscordBotService.ValidateTokenFormat(GetCurrentBotTokenRaw());
            if (!validation.IsValid)
            {
                ShowBotBanner(validation.ErrorMessage ?? "Проверьте токен бота.", isError: false, isWarn: true);
                return;
            }

            string channelId = GetSelectedDiscordChannelId();
            BtnPublishDiscordPanel.IsEnabled = false;
            ShowBotBanner("Публикуем карточку пульта с кнопками в Discord...", isError: false, isWarn: false);
            try
            {
                var cfgLatest = _scheduler?.Config.DiscordBot;
                string prevMsgId = !string.IsNullOrWhiteSpace(cfgLatest?.DiscordControlPanelMessageId)
                    ? cfgLatest!.DiscordControlPanelMessageId
                    : _discordControlPanelMessageId;
                string prevChId = !string.IsNullOrWhiteSpace(cfgLatest?.DiscordControlPanelChannelId)
                    ? cfgLatest!.DiscordControlPanelChannelId
                    : _discordControlPanelChannelId;

                var res = await _discordBot.PostOrUpdateControlPanelAsync(
                    validation.CleanToken,
                    channelId,
                    prevMsgId,
                    prevChId);

                if (res.Ok)
                {
                    if (!string.IsNullOrWhiteSpace(res.MessageId))
                    {
                        _discordControlPanelMessageId = res.MessageId;
                        _discordControlPanelChannelId = channelId;
                    }
                    if (_scheduler != null && !string.IsNullOrWhiteSpace(_scheduler.Config.DiscordBot.DiscordGuildId))
                        _discordGuildId = _scheduler.Config.DiscordBot.DiscordGuildId;
                }

                ShowBotBanner(res.Message, isError: !res.Ok, isWarn: false);
            }
            catch (Exception ex)
            {
                ShowBotBanner("Ошибка публикации пульта: " + ex.Message, isError: true, isWarn: false);
            }
            finally
            {
                BtnPublishDiscordPanel.IsEnabled = true;
            }
        }

        private async void BtnSendChronicleNow_Click(object sender, RoutedEventArgs e)
        {
            if (_discordBot == null) return;
            var validation = DiscordBotService.ValidateTokenFormat(GetCurrentBotTokenRaw());
            if (!validation.IsValid)
            {
                ShowBotBanner(validation.ErrorMessage ?? "Проверьте токен бота.", isError: false, isWarn: true);
                return;
            }

            string channelId = GetSelectedDiscordChannelId();
            BtnSendChronicleNow.IsEnabled = false;
            ShowBotBanner("Отправляем промежуточную летопись текущих суток...", isError: false, isWarn: false);
            try
            {
                var res = await _discordBot.SendCurrentChroniclePreviewAsync(validation.CleanToken, channelId);
                ShowBotBanner(res.Message, isError: !res.Ok, isWarn: false);
            }
            catch (Exception ex)
            {
                ShowBotBanner("Ошибка отправки летописи: " + ex.Message, isError: true, isWarn: false);
            }
            finally
            {
                BtnSendChronicleNow.IsEnabled = true;
            }
        }

        private async void BtnTestDiscordBot_Click(object sender, RoutedEventArgs e)
        {
            if (_discordBot == null) return;
            string raw = GetCurrentBotTokenRaw();
            var validation = DiscordBotService.ValidateTokenFormat(raw);
            if (!validation.IsValid)
            {
                ShowBotBanner(validation.ErrorMessage ?? "Проверьте токен бота.", isError: false, isWarn: true);
                return;
            }

            BtnTestDiscordBot.IsEnabled = false;
            ShowBotBanner("Отправка тестового сообщения в чат Discord...", isError: false, isWarn: false);
            try
            {
                string channelId = GetSelectedDiscordChannelId();
                var res = await _discordBot.SendTestMessageAsync(validation.CleanToken, channelId);
                ShowBotBanner(res.Message, isError: !res.Ok, isWarn: false);
            }
            catch (Exception ex)
            {
                ShowBotBanner("Ошибка отправки теста: " + ex.Message, isError: true, isWarn: false);
            }
            finally
            {
                BtnTestDiscordBot.IsEnabled = true;
            }
        }

        private async void BtnToggleDiscordBot_Click(object sender, RoutedEventArgs e)
        {
            if (_discordBot == null) return;
            BtnToggleDiscordBot.IsEnabled = false;
            try
            {
                if (_discordBot.IsRunning)
                {
                    await _discordBot.StopAsync();
                    ShowBotBanner("Бот Discord остановлен.", isError: false, isWarn: false);
                }
                else
                {
                    var validation = DiscordBotService.ValidateTokenFormat(GetCurrentBotTokenRaw());
                    if (!validation.IsValid)
                    {
                        ShowBotBanner(validation.ErrorMessage ?? "Проверьте токен бота.", isError: false, isWarn: true);
                        return;
                    }

                    var updated = BuildConfigFromUi();
                    updated.DiscordBot.DiscordBotEnabled = true;
                    ChkDiscordBotEnabled.IsChecked = true;
                    if (_scheduler != null)
                        _scheduler.SaveConfig(updated);
                    else
                        AutomationConfigStore.Save(_toolsRoot, updated);

                    await _discordBot.StartAsync(updated.DiscordBot);
                    ShowBotBanner("Бот Discord запускается...", isError: false, isWarn: false);
                }
                RefreshDiscordBotUi();
            }
            catch (Exception ex)
            {
                ShowBotBanner("Ошибка управления ботом: " + ex.Message, isError: true, isWarn: false);
            }
            finally
            {
                BtnToggleDiscordBot.IsEnabled = true;
            }
        }

        private void ShowBotBanner(string message, bool isError, bool isWarn)
        {
            TxtBotStatusBanner.Text = message;
            if (isError)
            {
                BannerBotStatus.Background = (Brush)FindResource("DangerRedBgBrush");
                BannerBotStatus.BorderBrush = (Brush)FindResource("DangerRedBorderBrush");
                TxtBotStatusBanner.Foreground = (Brush)FindResource("DangerRedTextBrush");
            }
            else if (isWarn)
            {
                BannerBotStatus.Background = (Brush)FindResource("WarnAmberBgBrush");
                BannerBotStatus.BorderBrush = (Brush)FindResource("WarnAmberBorderBrush");
                TxtBotStatusBanner.Foreground = (Brush)FindResource("WarnAmberTextBrush");
            }
            else
            {
                BannerBotStatus.Background = (Brush)FindResource("OnlineGreenBgBrush");
                BannerBotStatus.BorderBrush = (Brush)FindResource("OnlineGreenBorderBrush");
                TxtBotStatusBanner.Foreground = (Brush)FindResource("OnlineGreenTextBrush");
            }
            BannerBotStatus.Visibility = Visibility.Visible;
        }

        private void ShowDoctorBanner(string message, bool isError, bool isInfo = false)
        {
            TxtDoctorResult.Text = message;
            if (isError)
            {
                BannerDoctorResult.Background = (Brush)FindResource("DangerRedBgBrush");
                BannerDoctorResult.BorderBrush = (Brush)FindResource("DangerRedBorderBrush");
                TxtDoctorResult.Foreground = (Brush)FindResource("DangerRedTextBrush");
            }
            else if (isInfo)
            {
                BannerDoctorResult.Background = new SolidColorBrush(Color.FromRgb(0x13, 0x1D, 0x2B));
                BannerDoctorResult.BorderBrush = new SolidColorBrush(Color.FromRgb(0x27, 0x3D, 0x5B));
                TxtDoctorResult.Foreground = new SolidColorBrush(Color.FromRgb(0x8E, 0xB8, 0xEB));
            }
            else
            {
                BannerDoctorResult.Background = (Brush)FindResource("OnlineGreenBgBrush");
                BannerDoctorResult.BorderBrush = (Brush)FindResource("OnlineGreenBorderBrush");
                TxtDoctorResult.Foreground = (Brush)FindResource("OnlineGreenTextBrush");
            }
            BannerDoctorResult.Visibility = Visibility.Visible;
        }

        private void BtnCloseDoctorBanner_Click(object sender, RoutedEventArgs e)
        {
            BannerDoctorResult.Visibility = Visibility.Collapsed;
        }

        private void ShowNotifyBanner(string message, bool isError)
        {
            TxtNotifyResult.Text = message;
            if (isError)
            {
                BannerNotifyResult.Background = (Brush)FindResource("DangerRedBgBrush");
                BannerNotifyResult.BorderBrush = (Brush)FindResource("DangerRedBorderBrush");
                TxtNotifyResult.Foreground = (Brush)FindResource("DangerRedTextBrush");
            }
            else
            {
                BannerNotifyResult.Background = (Brush)FindResource("OnlineGreenBgBrush");
                BannerNotifyResult.BorderBrush = (Brush)FindResource("OnlineGreenBorderBrush");
                TxtNotifyResult.Foreground = (Brush)FindResource("OnlineGreenTextBrush");
            }
            BannerNotifyResult.Visibility = Visibility.Visible;
        }

        private static void SelectComboByTag(ComboBox combo, string? tag)
        {
            if (combo == null) return;
            foreach (object obj in combo.Items)
            {
                if (obj is ComboBoxItem item &&
                    string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }
            if (combo.Items.Count > 0)
                combo.SelectedIndex = 0;
        }

        // =========================================================================
        // СТЕРИЛЬНЫЕ ДЕМО-СОСТОЯНИЯ ДЛЯ --public-previews (ничего не сохраняется)
        // =========================================================================
        public void ApplyPublicPreviewDiscordDemoState()
        {
            _suppressTokenValidation = true;
            try
            {
                _botTokenVisible = false;
                ChkDiscordBotEnabled.IsChecked = true;
                TxtDiscordBotTokenPlain.Visibility = Visibility.Collapsed;
                PwdDiscordBotToken.Visibility = Visibility.Visible;
                BtnToggleBotToken.Content = "Показать";
                PwdDiscordBotToken.Password = "demo_token_placeholder_000000000000000000000000000000000000";
                TxtDiscordBotTokenPlain.Text = "";

                CmbDiscordChannels.ItemsSource = null;
                CmbDiscordChannels.SelectedItem = null;
                CmbDiscordChannels.Text = "1234567890123456789";

                ChkDiscordAutoStart.IsChecked = true;
                ChkDiscordBridgeEvents.IsChecked = true;
                ChkDiscordDailySummary.IsChecked = true;
                TxtDiscordSummaryTime.Text = "05:00";
                ChkDiscordSkipEmpty.IsChecked = true;

                BadgeDiscordBotStatus.Background = (Brush)FindResource("OnlineGreenBgBrush");
                BadgeDiscordBotStatus.BorderBrush = (Brush)FindResource("OnlineGreenBorderBrush");
                TxtDiscordBotStatus.Foreground = (Brush)FindResource("OnlineGreenTextBrush");
                TxtDiscordBotStatus.Text = "В сети (пульт и летопись активны)";
                BtnToggleDiscordBot.Content = "Остановить бота";
                BtnToggleDiscordBot.Style = (Style)FindResource("QuietOutlineButton");
                BannerBotStatus.Visibility = Visibility.Collapsed;
            }
            finally
            {
                _suppressTokenValidation = false;
            }
        }

        public void ApplyPublicPreviewDoctorDemoState()
        {
            _doctorHasRun = true;
            var demoReport = new DoctorReport();
            demoReport.Checks.Add(new DoctorCheckItem
            {
                Id = "zerotier",
                Title = "Сеть ZeroTier",
                Status = DoctorCheckStatus.Ok,
                Summary = "Подключено к общей сети",
                Details = "IP: 10.147.20.15:2456 | Network ID: 8056c2e21c000001 | LAN: 192.168.1.50",
                Advice = "Друзья могут подключаться напрямую по адресу ZeroTier без crossplay."
            });
            demoReport.Checks.Add(new DoctorCheckItem
            {
                Id = "firewall_ports",
                Title = "Порты брандмауэра Windows (UDP 2456-2458)",
                Status = DoctorCheckStatus.Ok,
                Summary = "Порты 2456-2458 открыты",
                Details = "Private: открыты | Public: открыты",
                Advice = "Входящие правила UDP настроены для прямого подключения."
            });
            demoReport.Checks.Add(new DoctorCheckItem
            {
                Id = "firewall_exe",
                Title = "Правила для valheim_server.exe",
                Status = DoctorCheckStatus.Ok,
                Summary = "Блокирующих правил нет",
                Details = @"C:\Program Files (x86)\Steam\steamapps\common\Valheim dedicated server\valheim_server.exe",
                Advice = "Запуск сервера не блокируется брандмауэром Windows."
            });
            demoReport.Checks.Add(new DoctorCheckItem
            {
                Id = "udp_ports",
                Title = "Занятость UDP-портов 2456/2457",
                Status = DoctorCheckStatus.Ok,
                Summary = "Порты свободны (или заняты сервером)",
                Details = "UDP 2456: OK | UDP 2457: OK",
                Advice = "Конфликтов с другими программами не обнаружено."
            });
            demoReport.Checks.Add(new DoctorCheckItem
            {
                Id = "disk_worlds",
                Title = "Диск сохранений мира",
                Status = DoctorCheckStatus.Ok,
                Summary = "Свободно 284,5 ГБ из 465,8 ГБ (диск C:\\)",
                Details = @"C:\Users\Player\AppData\LocalLow\IronGate\Valheim\worlds_local",
                Advice = "Достаточно места для сохранения мира и автоснимков."
            });
            demoReport.Checks.Add(new DoctorCheckItem
            {
                Id = "disk_backups",
                Title = "Диск резервных копий",
                Status = DoctorCheckStatus.Ok,
                Summary = "Свободно 612,0 ГБ из 931,5 ГБ (архивов: 12, 48,3 МБ)",
                Details = @"D:\ValheimLocalServer\backups",
                Advice = "Ротация настроена: хранятся последние 15 копий и все закреплённые."
            });
            demoReport.Checks.Add(new DoctorCheckItem
            {
                Id = "world_integrity",
                Title = "Целостность мира Midgard",
                Status = DoctorCheckStatus.Ok,
                Summary = "Формат чанков 1.0 в порядке",
                Details = @"C:\Users\Player\AppData\LocalLow\IronGate\Valheim\worlds_local\Midgard",
                Advice = "Последний снимок _main.fwl2 и _main.db2 проверен успешно."
            });
            demoReport.Checks.Add(new DoctorCheckItem
            {
                Id = "zt_shield",
                Title = "Настройки сети ZeroTier",
                Status = DoctorCheckStatus.Ok,
                Summary = "Профиль Private, оптимальный MTU 2800",
                Details = "Network ID: 8056c2e21c000001 | Адаптер: ZeroTier One",
                Advice = "Лишняя фрагментация пакетов и блокировка профилем Public не обнаружены."
            });

            BannerDoctorResult.Visibility = Visibility.Collapsed;
            RenderDoctorReport(demoReport);
        }

        public void ApplyPublicPreviewWebCompanionDemoState()
        {
            BadgeWebStatus.Background = (Brush)FindResource("OnlineGreenBgBrush");
            BadgeWebStatus.BorderBrush = (Brush)FindResource("OnlineGreenBorderBrush");
            TxtWebStatus.Foreground = (Brush)FindResource("OnlineGreenTextBrush");
            TxtWebStatus.Text = "Запущен на порту 8088";

            BtnToggleWebCompanion.Content = "Остановить веб-пульт";
            BtnToggleWebCompanion.Style = (Style)FindResource("QuietOutlineButton");

            TxtWebAssetsWarning.Visibility = Visibility.Collapsed;
            TxtWebPort.Text = "8088";
            ChkWebAutoStart.IsChecked = true;
            TxtWebFriendUrl.Text = "http://10.147.20.15:8088";
            TxtWebAltUrls.Text = "Локально: http://127.0.0.1:8088  |  LAN: http://192.168.1.50:8088";
            BannerWebResult.Visibility = Visibility.Collapsed;
        }
    }
}
