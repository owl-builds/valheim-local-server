using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using ValheimServerPanel.Models;
using ValheimServerPanel.Services;
using ValheimServerPanel.Views;
using ValheimServerPanel.WebCompanion;

namespace ValheimServerPanel
{
    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        private static readonly List<SlashCommandSuggestion> AllSlashCommands = new()
        {
            new() { Command = "save",        Description = "Принудительно сохранить мир" },
            new() { Command = "players",     Description = "Показать список игроков в сети" },
            new() { Command = "stopevent",   Description = "Остановить активный рейд" },
            new() { Command = "randomevent", Description = "Запустить случайный рейд" },
            new() { Command = "sleep",       Description = "Пропустить ночь до утра" },
            new() { Command = "skiptime",    Description = "Перемотать игровое время (в секундах)" },
            new() { Command = "info",        Description = "Показать состояние мира и сервера" },
            new() { Command = "listkeys",    Description = "Показать глобальные ключи мира" }
        };

        private static readonly ModifierOptionItem[] PresetOptions =
        {
            new() { Value = "", Label = "По умолчанию (Обычный)" },
            new() { Value = "normal", Label = "Обычный" },
            new() { Value = "casual", Label = "Казуальный" },
            new() { Value = "easy", Label = "Лёгкий" },
            new() { Value = "hard", Label = "Сложный" },
            new() { Value = "hardcore", Label = "Хардкор" },
            new() { Value = "hammer", Label = "Строительство (Молот)" }
        };

        private static readonly ModifierOptionItem[] CombatOptions =
        {
            new() { Value = "", Label = "По умолчанию (Обычная)" },
            new() { Value = "veryeasy", Label = "Очень легко" },
            new() { Value = "easy", Label = "Легко" },
            new() { Value = "default", Label = "Обычно" },
            new() { Value = "hard", Label = "Сложно" },
            new() { Value = "veryhard", Label = "Очень сложно" }
        };

        private static readonly ModifierOptionItem[] DeathPenaltyOptions =
        {
            new() { Value = "", Label = "По умолчанию (Обычный: вещи в могиле)" },
            new() { Value = "casual", Label = "Казуально" },
            new() { Value = "veryeasy", Label = "Очень легко" },
            new() { Value = "easy", Label = "Легко" },
            new() { Value = "default", Label = "Обычно" },
            new() { Value = "hard", Label = "Сложно" },
            new() { Value = "hardcore", Label = "Хардкор" }
        };

        private static readonly ModifierOptionItem[] ResourcesOptions =
        {
            new() { Value = "", Label = "По умолчанию (x1: стандарт)" },
            new() { Value = "muchless", Label = "x0.5 (Минимум)" },
            new() { Value = "default", Label = "x1 (Обычно)" },
            new() { Value = "more", Label = "x1.5 (Больше)" },
            new() { Value = "muchmore", Label = "x2 (Много)" },
            new() { Value = "most", Label = "x3 (Максимум)" }
        };

        private static readonly ModifierOptionItem[] RaidsOptions =
        {
            new() { Value = "", Label = "По умолчанию (Обычная)" },
            new() { Value = "none", Label = "Отключены" },
            new() { Value = "less", Label = "Реже" },
            new() { Value = "default", Label = "Обычно" },
            new() { Value = "more", Label = "Чаще" },
            new() { Value = "muchmore", Label = "Намного чаще" }
        };

        private static readonly ModifierOptionItem[] PortalsOptions =
        {
            new() { Value = "", Label = "По умолчанию (Обычные: без металлов)" },
            new() { Value = "default", Label = "Обычные (без металлов)" },
            new() { Value = "casual", Label = "Свободные (металлы разрешены)" },
            new() { Value = "veryhard", Label = "Без порталов" }
        };

        private static readonly Brush PillOnlineBg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x28, 0x1B)));
        private static readonly Brush PillOnlineBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x1F, 0x5C, 0x3B)));
        private static readonly Brush PillStoppedBg = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x1B, 0x23)));
        private static readonly Brush PillStoppedBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x25, 0x2D, 0x3A)));
        private static readonly Brush PillStoppedFg = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x94, 0xA5)));
        private static readonly Brush DotStopped = Freeze(new SolidColorBrush(Color.FromRgb(0x6C, 0x76, 0x89)));

        private static readonly Brush PillAmberBg = Freeze(new SolidColorBrush(Color.FromRgb(0x28, 0x20, 0x12)));
        private static readonly Brush PillAmberBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x5A, 0x44, 0x1E)));
        private static readonly Brush PillAmberFg = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xC5, 0x7C)));

        private static readonly Brush BannerBlockerBg = Freeze(new SolidColorBrush(Color.FromRgb(0x29, 0x13, 0x16)));
        private static readonly Brush BannerBlockerBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x59, 0x24, 0x2A)));
        private static readonly Brush BannerBlockerFg = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xA0, 0xA0)));

        private static readonly Brush MetricOk = Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)));
        private static readonly Brush MetricWarn = Freeze(new SolidColorBrush(Color.FromRgb(0xD9, 0x9B, 0x26)));
        private static readonly Brush MetricCrit = Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)));

        private static readonly Brush ToastGold = Freeze(new SolidColorBrush(Color.FromRgb(0xC9, 0x9A, 0x49)));
        private static readonly Brush ToastGreen = Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)));
        private static readonly Brush ToastRed = Freeze(new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)));

        private static readonly Geometry GeoPowerPlay = Geometry.Parse("M 4,2.5 L 12,7.5 L 4,12.5 Z");
        private static readonly Geometry GeoPowerStop = Geometry.Parse("M 3,3 L 11,3 L 11,11 L 3,11 Z");

        private readonly bool _selfTestMode;
        private readonly bool _publicPreviewsMode;
        private readonly ServerManager _manager;
        private readonly LogReaderService _logReader = new();
        private readonly TrayService _tray;
        private readonly AiAssistantService _aiAssistantService = new();
        private readonly OnboardingService _onboardingService = new();
        private readonly AutoUpdateService _autoUpdateService = new();
        private readonly WebhookNotificationService _notifier;
        private readonly SchedulerService _scheduler;
        private readonly DiscordBotService _discordBot = new();
        private readonly ZeroTierShieldService _zeroTierShield = new();
        private readonly WebCompanionServerManager _webCompanion;
        private readonly DispatcherTimer _pollTimer;
        private readonly DispatcherTimer _toastTimer;
        private readonly DispatcherTimer _copiedBadgeTimer;
        private readonly ObservableCollection<LogLineItem> _visibleLogs = new();
        private readonly List<string> _cmdHistory = new();
        private readonly List<ModSyncItem> _allModsCache = new();
        private AiAssistantWindow? _aiAssistantWindow;

        private int _cmdHistoryIdx = -1;
        private int _activeLogSourceIndex; // 0 = Игровой сервер, 1 = Загрузчик модов, 2 = Синхронизация, 3 = Проблемы
        private int _activeLogLevelMode;
        private string _activeAccessFile = "adminlist.txt";
        private string _activeModsFilter = "All";
        private bool _pollInProgress;
        private bool _isExplicitExit;
        private bool _exitFlowInProgress;
        private bool _passwordVisible;
        private bool _canRestoreBackups = true;
        private bool _suppressGaleComboEvent;
        private bool _inspectorCollapsed;
        private bool _smartRestartInProgress;

        private DateTime _lastNetCheckUtc = DateTime.MinValue;
        private DateTime _lastAutoBackupUtc = DateTime.UtcNow;
        private DateTime _lastPlayersRefreshUtc = DateTime.MinValue;
        private DateTime _lastDiagnosticsUtc = DateTime.MinValue;
        private DateTime _lastAutoGcUtc = DateTime.MinValue;
        private DateTime _ramOverBudgetSinceUtc = DateTime.MinValue;
        private DateTime _lastHealthAlertUtc = DateTime.MinValue;
        private DateTime _lastHostCheckUtc = DateTime.MinValue;
        private DateTime _lastPeerRadarUtc = DateTime.MinValue;
        private bool _prefabGuardAutoPinnedThisSession;
        private bool _hostCheckInProgress;
        private bool _peerRadarInProgress;

        private ServerStateKind _prevNotifiedState = ServerStateKind.Stopped;
        private HashSet<string> _prevOnlinePlayerKeys = new(StringComparer.OrdinalIgnoreCase);
        private ProcessSnapshot _lastProcessSnap;

        private NetworkDiagnosticResult _lastNetDiag = new();
        private BridgeStatusResponse? _lastBridgeStatus;
        private DiagnosticsReport _lastDiagnostics = new();
        private DiagnosticIssue? _currentPrimaryIssue;
        private HostReadinessReport? _lastHostReadiness;
        private ZeroTierAdapterAudit? _lastZtAudit;
        private ZeroTierPeerRadarResult? _lastPeerRadar;
        private List<GaleProfileInfo> _galeProfiles = new();
        private List<RecentPlayerEntry> _recentPickerItems = new();

        public event PropertyChangedEventHandler? PropertyChanged;

        public bool CanRestoreBackups
        {
            get => _canRestoreBackups;
            private set
            {
                if (_canRestoreBackups != value)
                {
                    _canRestoreBackups = value;
                    OnPropertyChanged();
                }
            }
        }

        private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        public MainWindow(bool selfTestMode = false, bool publicPreviewsMode = false)
        {
            _selfTestMode = selfTestMode || publicPreviewsMode;
            _publicPreviewsMode = publicPreviewsMode;
            InitializeComponent();

            _manager = new ServerManager(skipConfigSave: _selfTestMode);
            _manager.StatusMessage += msg => Dispatcher.BeginInvoke(() => ShowToast(msg));
            _manager.GaleProfileChanged += () => Dispatcher.BeginInvoke(async () => await HandleGaleProfileChangedAsync());

            _notifier = new WebhookNotificationService();
            _scheduler = new SchedulerService(_manager.ToolsRoot, _notifier);
            _webCompanion = new WebCompanionServerManager(_manager.ToolsRoot);
            if (!selfTestMode)
            {
                _notifier.StatusMessage += msg => Dispatcher.BeginInvoke(() => ShowToast(msg));
                _scheduler.StatusMessage += msg => Dispatcher.BeginInvoke(() => ShowToast(msg));
            }
            ViewAutomation.Initialize(_manager.ToolsRoot, _scheduler, _notifier);
            ViewAutomation.AttachV21Services(_webCompanion, _manager.HostFortress, _zeroTierShield);
            _discordBot.AttachHostCallbacks(
                getBridgeClient: () => _manager.Bridge,
                getLatestStatus: () => _lastBridgeStatus,
                getServerConfig: () => _manager.Config,
                getNetworkDiag: () => _lastNetDiag,
                isServerOnline: () => _manager.State == ServerStateKind.Online,
                toolsRoot: _manager.ToolsRoot,
                persistConfigMutation: mutate =>
                {
                    try
                    {
                        var fullCfg = _scheduler.Config;
                        fullCfg.DiscordBot ??= new DiscordBotConfig();
                        mutate(fullCfg.DiscordBot);
                        _scheduler.SaveConfig(fullCfg);
                    }
                    catch (Exception ex)
                    {
                        PanelDiagLog.Warn("MainWindow", ex, "PersistDiscordConfigMutation");
                    }
                },
                getWebCompanionUrl: () => _webCompanion.IsRunning ? _webCompanion.UrlForFriends : null);
            ViewAutomation.AttachDiscordBot(_discordBot, () =>
            {
                _ = RefreshNetworkDiagnosticsAsync();
                _ = RefreshHostAndZeroTierShieldAsync();
            });
            ViewAutomation.AttachHostCallbacks(new AutomationHostCallbacks
            {
                IsServerOnline = () => _manager.State == ServerStateKind.Online,
                IsServerRunning = () => _manager.CurrentPid > 0 || _lastProcessSnap.IsRunning,
                GetOnlinePlayerCount = () => _lastBridgeStatus?.PlayerCount ?? 0,
                GetServerStartTimeLocal = () => _manager.ProcessStartTime,
                GetServerName = () => _manager.Config.ServerName,
                GetWorldName = () => _manager.Config.WorldName,
                GetPort = () => _manager.Config.Port,
                GetServerConfig = () => _manager.Config,
                GetWorldsLocalDir = () => _manager.WorldsLocalDir,
                GetBackupsDir = () => _manager.BackupsDir,
                SendChatAnnouncementAsync = async msg => (await _manager.Bridge.SendCommandAsync($"say {msg}")).Ok,
                SaveWorldAsync = async () => (await _manager.SaveWorldTrackedAsync()).Ok,
                CreateBackupAsync = async tag => (await _manager.RunBackupScriptAsync("Backup", tag)).Ok,
                RestartServerAsync = async _ => (await _manager.RestartServerAsync()).Ok,
                StopServerAsync = async _ => (await _manager.StopServerAsync()).Ok,
                OpenShareServerDialog = OpenShareServerDialog
            });
            if (!selfTestMode)
            {
                _scheduler.Start();
            }

            _tray = new TrayService(visibleInitially: !selfTestMode);
            _tray.OpenRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
            _tray.StopServerRequested += () => Dispatcher.BeginInvoke(async () => await StopFromTrayAsync());
            _tray.ExitRequested += () => Dispatcher.BeginInvoke(async () => await RequestExitFromTrayAsync());

            LstLogs.ItemsSource = _visibleLogs;

            // Инициализация словарей модификаторов мира Valheim 1.0
            CmbWorldPreset.ItemsSource = PresetOptions;
            CmbModCombat.ItemsSource = CombatOptions;
            CmbModDeathPenalty.ItemsSource = DeathPenaltyOptions;
            CmbModResources.ItemsSource = ResourcesOptions;
            CmbModRaids.ItemsSource = RaidsOptions;
            CmbModPortals.ItemsSource = PortalsOptions;

            SldCpuThreads.Maximum = Math.Max(2, Environment.ProcessorCount);
            TxtCpuTotalHint.Text = $"Всего логических потоков на ПК: {Environment.ProcessorCount}";
            TxtSystemRamHint.Text = $"Всего ОЗУ на этом компьютере: {ServerManager.GetTotalSystemRamGb():0.0} ГБ";

            SourceInitialized += (_, _) =>
            {
                NativeInterop.ApplyObsidianWindowChrome(this, applyRoundedCorners: true);
                NativeInterop.AttachMaximizeWorkAreaFix(this);
            };
            StateChanged += MainWindow_StateChanged;
            Loaded += MainWindow_Loaded;
            Closing += MainWindow_Closing;
            PreviewKeyDown += MainWindow_PreviewKeyDown;

            _pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
            _pollTimer.Tick += async (_, _) => await PollTickAsync();

            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3600) };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer.Stop();
                ToastBanner.Visibility = Visibility.Collapsed;
            };

            _copiedBadgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _copiedBadgeTimer.Tick += (_, _) =>
            {
                _copiedBadgeTimer.Stop();
                TxtCopiedBadge.Visibility = Visibility.Collapsed;
            };
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        // =========================================================================
        // ИНИЦИАЛИЗАЦИЯ ОКНА И WINDOW CHROME
        // =========================================================================
        private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            ApplyConfigToUi();
            ApplyInspectorCollapsedState(_manager.Config.InspectorCollapsed, persist: false);
            SwitchLogSourceByIndex(0);
            RefreshModsTab();
            RefreshBackupsTab();
            RefreshAccessLists();
            RefreshPlayersJournal();
            RefreshProblemsCounter();
            RunDiagnosticsCheck();

            _manager.ConfigureGaleWatcher();

            if (_publicPreviewsMode)
            {
                await RunPublicPreviewsAsync();
                return;
            }

            await RefreshNetworkDiagnosticsAsync();
            await PollTickAsync();

            _pollTimer.Start();

            // Если включена автосинхронизация с Gale и сервер остановлен, а профиль изменился - синхронизируем тихо при старте
            if (!_selfTestMode && _manager.Config.AutoSyncGale && !_manager.RefreshProcessSnapshot().IsRunning &&
                _lastDiagnostics.Issues.Any(i => i.Action == DiagnosticActionKind.SyncMods))
            {
                _ = SilentAutoSyncGaleAsync();
            }

            if (!_selfTestMode)
            {
                _ = RefreshHostAndZeroTierShieldAsync();
                if (_webCompanion.CurrentConfig.Enabled && !_webCompanion.IsRunning)
                {
                    _ = StartWebCompanionQuietlyAsync();
                }

                var botCfg = _scheduler.Config.DiscordBot;
                if (botCfg != null && botCfg.DiscordBotEnabled && !string.IsNullOrWhiteSpace(botCfg.DiscordBotTokenProtected) &&
                    (!botCfg.DiscordAutoStartWithServer || _manager.RefreshProcessSnapshot().IsRunning))
                {
                    _ = _discordBot.StartAsync(botCfg);
                }

                if (_onboardingService.ShouldShowOnStartup(_selfTestMode))
                {
                    OnboardingOverlayControl.StartTour(_onboardingService, forceShow: false, isSelfTestMode: _selfTestMode);
                }

                _autoUpdateService.UpdateStatusChanged += result =>
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (result.HasUpdate)
                        {
                            BtnUpdateAvailable.Content = $"Обновление v{result.LatestVersion}";
                            BtnUpdateAvailable.Visibility = Visibility.Visible;
                        }
                        else
                        {
                            BtnUpdateAvailable.Visibility = Visibility.Collapsed;
                        }
                    });
                };
                _ = _autoUpdateService.CheckForUpdatesAsync(forceRefresh: false);
            }

            if (_selfTestMode)
            {
                await RunSelfTestAsync();
            }
        }

        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            bool isMax = WindowState == WindowState.Maximized;
            RootWindowBorder.BorderThickness = isMax ? new Thickness(0) : new Thickness(1);
            PathWinMaxIcon.Data = (Geometry)FindResource(isMax ? "IconWinRestore" : "IconWinMaximize");
        }

        private void BtnWinMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void BtnWinMaximize_Click(object sender, RoutedEventArgs e) =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        private void BtnWinClose_Click(object sender, RoutedEventArgs e) => Close();

        private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && ViewConsole.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                OpenLogSearch();
            }
        }

        // =========================================================================
        // СВОРАЧИВАНИЕ ПРАВОГО ИНСПЕКТОРА (290 px <-> 46 px)
        // =========================================================================
        private void BtnToggleInspector_Click(object sender, RoutedEventArgs e)
        {
            ApplyInspectorCollapsedState(!_inspectorCollapsed, persist: true);
        }

        private void ApplyInspectorCollapsedState(bool collapsed, bool persist)
        {
            _inspectorCollapsed = collapsed;
            if (collapsed)
            {
                ColInspector.Width = new GridLength(46);
                PanelInspectorExpanded.Visibility = Visibility.Collapsed;
                PanelInspectorCollapsed.Visibility = Visibility.Visible;
                BtnHeaderInviteCollapsed.Visibility = Visibility.Visible;
            }
            else
            {
                ColInspector.Width = new GridLength(290);
                PanelInspectorExpanded.Visibility = Visibility.Visible;
                PanelInspectorCollapsed.Visibility = Visibility.Collapsed;
                BtnHeaderInviteCollapsed.Visibility = Visibility.Collapsed;
            }

            if (persist && !_selfTestMode)
            {
                _manager.Config.InspectorCollapsed = collapsed;
                _manager.SaveConfig(_manager.Config);
            }
        }

        private async void BtnCollapsedPower_Click(object sender, RoutedEventArgs e)
        {
            var snap = _manager.RefreshProcessSnapshot();
            if (snap.IsRunning)
                await StopServerWithConfirmAsync();
            else
                await StartServerActionAsync();
        }

        private void BtnCollapsedPlayers_Click(object sender, RoutedEventArgs e)
        {
            NavPlayers.IsChecked = true;
        }

        // =========================================================================
        // СИСТЕМНЫЙ ТРЕЙ, ЗАЩИТА ОТ ЗАКРЫТИЯ И БЕЗОПАСНЫЙ ВЫХОД
        // =========================================================================
        public void RestoreFromTray()
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        }

        private void HideToTray(bool showBalloon)
        {
            Hide();
            if (!showBalloon || _selfTestMode) return;

            bool serverActive = _manager.RefreshProcessSnapshot().IsRunning || _manager.State != ServerStateKind.Stopped;
            string msg = serverActive
                ? "Панель свёрнута в трей. Сервер продолжает работу в фоне."
                : "Панель свёрнута в трей. Для полного выхода нажмите правой кнопкой по иконке.";
            _tray.ShowBalloon("Панель сервера Valheim", msg);
        }

        private void MainWindow_Closing(object? sender, CancelEventArgs e)
        {
            if (_isExplicitExit)
            {
                CleanupAndDispose();
                return;
            }

            e.Cancel = true;
            HideToTray(showBalloon: true);
        }

        private async Task StopFromTrayAsync()
        {
            RestoreFromTray();
            await StopServerWithConfirmAsync();
        }

        private async Task RequestExitFromTrayAsync()
        {
            if (_exitFlowInProgress) return;
            _exitFlowInProgress = true;
            try
            {
                _manager.RefreshProcessSnapshot();
                if (_manager.EvaluateCanExitNow(_lastBridgeStatus, out string reason))
                {
                    PerformCleanExit(0);
                    return;
                }

                _tray.ShowBalloon("Выход заблокирован", "Нельзя закрыть панель, пока сервер запущен или мир не сохранён.", isWarning: true);
                RestoreFromTray();

                var dlg = new ConfirmDialog(
                    "Нельзя закрыть панель",
                    $"Нельзя закрыть панель, пока сервер запущен или мир не сохранён.\n\nПричина: {reason}",
                    "Сохранить, остановить и выйти",
                    isDanger: true,
                    secondaryText: null,
                    cancelText: "Оставить в фоне")
                { Owner = this };

                dlg.ShowDialog();
                if (dlg.Choice != ConfirmChoice.Primary) return;

                ShowToast("Остановка сервера с сохранением мира перед выходом...", ToastGold);
                for (int i = 0; i < 60 && (_manager.IsBackupRunning || _manager.IsManualSaveRunning); i++)
                {
                    await Task.Delay(500);
                }

                var (stopOk, stopMsg) = await _manager.StopServerAsync(skipPostStopBackup: false);
                RefreshBackupsTab();

                bool canExitAfterStop = _manager.EvaluateCanExitNow(_lastBridgeStatus, out string remainReason);
                if (!stopOk || !canExitAfterStop)
                {
                    ShowToast($"Выход отменён: {stopMsg} {remainReason}".Trim(), ToastRed);
                    return;
                }

                PerformCleanExit(0);
            }
            finally
            {
                _exitFlowInProgress = false;
            }
        }

        private void PerformCleanExit(int exitCode)
        {
            _isExplicitExit = true;
            CleanupAndDispose();
            try { Close(); } catch { }
            Application.Current.Shutdown(exitCode);
        }

        private void CleanupAndDispose()
        {
            _pollTimer.Stop();
            _toastTimer.Stop();
            _copiedBadgeTimer.Stop();
            try { _aiAssistantWindow?.Close(); } catch (Exception ex) { PanelDiagLog.Warn("MainWindow", ex, "CloseAiAssistant"); }
            try { Task.Run(() => _discordBot.StopAsync()).Wait(3000); } catch (Exception ex) { PanelDiagLog.Warn("MainWindow", ex, "StopDiscordBot"); }
            _discordBot.Dispose();
            try { Task.Run(() => _webCompanion.StopAsync()).Wait(3000); } catch (Exception ex) { PanelDiagLog.Warn("MainWindow", ex, "StopWebCompanion"); }
            _webCompanion.Dispose();
            _scheduler.Dispose();
            _notifier.Dispose();
            _aiAssistantService.Dispose();
            _autoUpdateService.Dispose();
            _tray.Dispose();
            _manager.Dispose();
        }

        // =========================================================================
        // АВТОСИНХРОНИЗАЦИЯ С GALE
        // =========================================================================
        private async Task HandleGaleProfileChangedAsync()
        {
            if (_selfTestMode) return;
            bool running = _manager.RefreshProcessSnapshot().IsRunning;
            if (!running && _manager.Config.AutoSyncGale && !_manager.IsBusyTransition)
            {
                await SilentAutoSyncGaleAsync();
            }
            else
            {
                RunDiagnosticsCheck();
                if (running)
                {
                    ShowToast("Моды в профиле Gale изменились: они обновятся при следующем запуске сервера.", ToastGold);
                }
            }
        }

        private async Task SilentAutoSyncGaleAsync()
        {
            var (ok, _) = await _manager.SyncModsNowAsync();
            RefreshModsTab();
            if (_activeLogSourceIndex == 2) SwitchLogSourceByIndex(2);
            RefreshProblemsCounter();
            RunDiagnosticsCheck();
            if (ok) ShowToast("Моды автоматически синхронизированы с Gale.", ToastGreen);
        }

        // =========================================================================
        // САМОДИАГНОСТИКА И ЕДИНАЯ ПЛАШКА УВЕДОМЛЕНИЙ
        // =========================================================================
        private void RunDiagnosticsCheck()
        {
            _lastDiagnosticsUtc = DateTime.UtcNow;
            var rep = _manager.LoadModSyncReport();
            bool running = _manager.RefreshProcessSnapshot().IsRunning;
            _lastDiagnostics = DiagnosticsService.RunFullCheck(
                _manager.Config,
                _manager.ServerBepInExDir,
                _manager.WorldsLocalDir,
                rep,
                running,
                _manager.PendingGaleSync,
                _lastHostReadiness,
                _lastZtAudit);

            _currentPrimaryIssue = _lastDiagnostics.PrimaryIssue;

            // Обновляем тихие точки-индикаторы на разделах сайдбара
            void SetNavDot(RadioButton nav, string sectionName)
            {
                var secIssues = _lastDiagnostics.Issues.Where(i => i.TargetSection == sectionName).ToList();
                if (secIssues.Count == 0)
                {
                    NavBadge.SetHasAlert(nav, false);
                }
                else
                {
                    bool hasBlocker = secIssues.Any(i => i.Severity == DiagnosticSeverity.Blocker);
                    NavBadge.SetAlertBrush(nav, hasBlocker ? MetricCrit : MetricWarn);
                    NavBadge.SetHasAlert(nav, true);
                }
            }
            SetNavDot(NavConsole, "Console");
            SetNavDot(NavMods, "Mods");
            SetNavDot(NavSettings, "Settings");

            // Единая верхняя плашка
            if (_currentPrimaryIssue == null)
            {
                DiagnosticBanner.Visibility = Visibility.Collapsed;
            }
            else
            {
                bool isBlocker = _currentPrimaryIssue.Severity == DiagnosticSeverity.Blocker;
                DiagnosticBanner.Background = isBlocker ? BannerBlockerBg : PillAmberBg;
                DiagnosticBanner.BorderBrush = isBlocker ? BannerBlockerBorder : PillAmberBorder;
                DiagBannerBar.Background = isBlocker ? MetricCrit : MetricWarn;
                TxtDiagTitle.Foreground = isBlocker ? BannerBlockerFg : PillAmberFg;
                TxtDiagTitle.Text = _currentPrimaryIssue.Title;
                TxtDiagMessage.Text = _currentPrimaryIssue.Message;

                if (_currentPrimaryIssue.Action != DiagnosticActionKind.None && !string.IsNullOrWhiteSpace(_currentPrimaryIssue.ActionLabel))
                {
                    BtnDiagAction.Content = _currentPrimaryIssue.ActionLabel;
                    BtnDiagAction.Visibility = Visibility.Visible;
                }
                else
                {
                    BtnDiagAction.Visibility = Visibility.Collapsed;
                }

                DiagnosticBanner.Visibility = Visibility.Visible;
            }

            // Если сервер остановлен, честно показываем состояние файлов мира под названием
            if (!running)
            {
                TxtWorldMeta.Text = _lastDiagnostics.WorldSave.Summary;
            }
        }

        private async void BtnDiagAction_Click(object sender, RoutedEventArgs e)
        {
            if (_currentPrimaryIssue == null) return;
            switch (_currentPrimaryIssue.Action)
            {
                case DiagnosticActionKind.SyncMods:
                    await RunManualSyncModsAsync();
                    break;
                case DiagnosticActionKind.OpenSettings:
                    NavSettings.IsChecked = true;
                    TabSettingsGeneral.IsChecked = true;
                    break;
                case DiagnosticActionKind.ShowProblemsTab:
                    NavConsole.IsChecked = true;
                    TabLogProblems.IsChecked = true;
                    SwitchLogSourceByIndex(3);
                    break;
                case DiagnosticActionKind.ShowModsProblems:
                    NavMods.IsChecked = true;
                    TabModsWarn.IsChecked = true;
                    _activeModsFilter = "Issues";
                    ApplyModsFilter();
                    break;
                case DiagnosticActionKind.OpenDoctor:
                    NavAutomation.IsChecked = true;
                    ViewAutomation.SelectTab(2);
                    break;
                case DiagnosticActionKind.FixZeroTierPrivate:
                    if (_lastZtAudit is { InterfaceIndex: > 0 })
                    {
                        var res = await _zeroTierShield.FixZeroTierToPrivateUacAsync(_lastZtAudit.InterfaceIndex);
                        ShowToast(res.Message, res.Ok ? ToastGreen : ToastRed);
                        await RefreshHostAndZeroTierShieldAsync();
                    }
                    else
                    {
                        NavAutomation.IsChecked = true;
                        ViewAutomation.SelectTab(2);
                    }
                    break;
            }
        }

        private async Task StartWebCompanionQuietlyAsync()
        {
            var (ok, msg) = await _webCompanion.StartFromConfigAsync();
            _ = Dispatcher.BeginInvoke(() =>
            {
                ViewAutomation.RefreshWebCompanionUi();
                if (!ok) ShowToast("Веб-пульт: " + msg, ToastRed);
            });
        }

        private async Task RefreshHostAndZeroTierShieldAsync()
        {
            if (_hostCheckInProgress) return;
            _hostCheckInProgress = true;
            _lastHostCheckUtc = DateTime.UtcNow;
            try
            {
                int port = _manager.Config.Port > 0 ? _manager.Config.Port : 2456;
                var ztTask = _zeroTierShield.AuditZeroTierAdapterAsync(port);
                var hostTask = _manager.HostFortress.CheckHostReadinessAsync(_manager.WorldsLocalDir, _manager.ServerBepInExDir);
                await Task.WhenAll(ztTask, hostTask);
                _lastZtAudit = ztTask.Result;
                _lastHostReadiness = hostTask.Result;
                RunDiagnosticsCheck();
            }
            catch { }
            finally
            {
                _hostCheckInProgress = false;
            }
        }

        private async Task RefreshPeerRadarAsync(BridgeStatusResponse status)
        {
            if (_peerRadarInProgress || status.Players.Count == 0) return;
            _peerRadarInProgress = true;
            _lastPeerRadarUtc = DateTime.UtcNow;
            try
            {
                var endpoints = status.Players.Select(p => p.Endpoint).Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
                if (endpoints.Count > 0)
                {
                    _lastPeerRadar = await _zeroTierShield.GetPeerRoutesAsync(endpoints);
                    foreach (var p in status.Players)
                    {
                        string route = ServerManager.ResolvePlayerRouteMode(p.Endpoint, _lastPeerRadar);
                        if (!string.IsNullOrEmpty(route)) p.RouteMode = route;
                    }
                }
            }
            catch { }
            finally
            {
                _peerRadarInProgress = false;
            }
        }

        // =========================================================================
        // РАСШИРЕННЫЙ --self-test (18 ПРЕВЬЮ PNG + v2.3 + .CFG + DISCORD + BINDINGS)
        // =========================================================================
        private async Task RunSelfTestAsync()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] === ValheimServerPanel v2.3.1 --self-test ===");
            bool savedCollapsed = _manager.Config.InspectorCollapsed;
            string previewsDir = Path.Combine(_manager.LogsDir, "release_previews");
            Directory.CreateDirectory(previewsDir);

            try
            {
                // 0. Проверяем, что парсер .cfg работает и находит реальные конфиги
                var parsedCfgs = BepInExConfigParser.LoadAllConfigs(_manager.ServerConfigDir, includeSystem: false);
                bool cfgParserOk = parsedCfgs.Count > 0;

                // 1. 01_console_online.png - главный экран онлайн
                _pollTimer.Stop();
                ApplyInspectorCollapsedState(false, persist: false);
                NavConsole.IsChecked = true;
                TabLogServer.IsChecked = true;
                SwitchLogSourceByIndex(0);

                var realSnap = _manager.RefreshProcessSnapshot();
                _lastProcessSnap = realSnap;
                if (!realSnap.IsRunning)
                {
                    ApplyPreviewOnlineInspectorState();
                }
                UpdateLayout();
                await Task.Delay(250);
                bool p01 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "01_console_online.png"));

                // 2. 02_inspector_collapsed.png - свёрнутый правый инспектор (46 px)
                ApplyInspectorCollapsedState(true, persist: false);
                UpdateLayout();
                await Task.Delay(200);
                bool p02 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "02_inspector_collapsed.png"));

                // Возвращаем развёрнутый инспектор для остальных скриншотов
                ApplyInspectorCollapsedState(false, persist: false);

                // 3. 03_players.png - раздел Игроки
                NavPlayers.IsChecked = true;
                TabPlayersJournal.IsChecked = true;
                UpdateLayout();
                await Task.Delay(220);
                bool p03 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "03_players.png"));

                // 4. 04_mods.png - раздел Моды
                NavMods.IsChecked = true;
                TabModsAll.IsChecked = true;
                _activeModsFilter = "All";
                ApplyModsFilter();
                UpdateLayout();
                await Task.Delay(220);
                bool p04 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "04_mods.png"));

                // 5. 05_mod_cfg_pinned_ru.png - русский редактор .cfg модов (закреп + рекомендации)
                bool p05 = false;
                bool modCatalogLoaded = false;
                bool cfgEditorRequired = parsedCfgs.Count > 0;
                if (cfgEditorRequired)
                {
                    var cfgWin = new ModConfigEditorWindow(_manager.ServerConfigDir, null)
                    {
                        Owner = this
                    };
                    modCatalogLoaded = cfgWin.CatalogLoaded;
                    cfgWin.Show();
                    cfgWin.SelectPinnedOverviewForSelfTest();
                    cfgWin.UpdateLayout();
                    await Task.Delay(260);
                    p05 = cfgWin.RenderPreviewToPng(Path.Combine(previewsDir, "05_mod_cfg_pinned_ru.png"));
                    cfgWin.ForceCloseForSelfTest();
                }
                else
                {
                    // На чистой установке до первого синка модов проверяем загрузку каталога напрямую
                    modCatalogLoaded = ModConfigCatalogService.Load(_manager.ToolsRoot).IsLoaded;
                }

                // 6. 06_automation_and_doctor.png - Автоматизация: Расписание и автостоп (без скролла)
                NavAutomation.IsChecked = true;
                ViewAutomation.SelectTab(0);
                UpdateLayout();
                await Task.Delay(240);
                bool scheduleNoScrollOk = ViewAutomation.IsScheduleWithoutScrollbar;
                bool p06 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "06_automation_and_doctor.png"));

                // 7-8. 07_settings_compact.png и 08_settings_world_rules.png
                NavSettings.IsChecked = true;

                TabSettingsGeneral.IsChecked = true;
                UpdateLayout();
                await Task.Delay(220);
                bool noScrollGeneral = ScrollSettings.ComputedVerticalScrollBarVisibility == Visibility.Collapsed;
                string galeComboText = (CmbCfgGaleProfile.SelectedItem as GaleProfileInfo)?.ToString() ?? "";
                bool galeLabelOk = !galeComboText.Contains("ValheimServerPanel.Models", StringComparison.Ordinal);
                bool p07 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "07_settings_compact.png"));

                TabSettingsWorld.IsChecked = true;
                UpdateLayout();
                await Task.Delay(220);
                bool noScrollWorld = ScrollSettings.ComputedVerticalScrollBarVisibility == Visibility.Collapsed;
                bool p08 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "08_settings_world_rules.png"));

                TabSettingsPerf.IsChecked = true;
                UpdateLayout();
                await Task.Delay(200);
                bool noScrollPerf = ScrollSettings.ComputedVerticalScrollBarVisibility == Visibility.Collapsed;

                bool settingsNoScrollOk = noScrollGeneral && noScrollWorld && noScrollPerf;

                // 9. 09_ai_assistant.png - окно ИИ-помощника
                _aiAssistantService.UpdateContext(BuildAiContextSnapshot());
                var aiWin = new AiAssistantWindow(_aiAssistantService, BuildAiContextSnapshot) { Owner = this };
                aiWin.Show();
                aiWin.UpdateLayout();
                await Task.Delay(260);
                bool p09 = RenderWindowToPng(aiWin, Path.Combine(previewsDir, "09_ai_assistant.png"));
                aiWin.Close();

                // 10. 10_help_and_mod_catalog.png - Справочник и каталог модов
                string addr = !string.IsNullOrWhiteSpace(_lastNetDiag.ZeroTierIp)
                    ? $"{_lastNetDiag.ZeroTierIp}:{_manager.Config.Port}"
                    : $"IP_ZEROTIER:{_manager.Config.Port}";
                var helpWin = new HelpCenterWindow(_manager.ToolsRoot, _manager.Config.ServerName, addr, initialSection: "catalog") { Owner = this };
                int curatedCount = helpWin.CatalogModsCount;
                bool curatedCatalogOk = curatedCount >= 160;
                helpWin.Show();
                helpWin.SelectSectionForSelfTest("catalog");
                helpWin.UpdateLayout();
                await Task.Delay(300);
                bool p10 = RenderWindowToPng(helpWin, Path.Combine(previewsDir, "10_help_and_mod_catalog.png"));
                helpWin.Close();

                // 11. 11_share_friends_dialog.png - диалог Пригласить друзей
                var shareDlg = new ShareServerDialog(_manager.ToolsRoot, _manager.Config, _lastNetDiag) { Owner = this };
                shareDlg.Show();
                shareDlg.UpdateLayout();
                await Task.Delay(240);
                bool p11 = RenderWindowToPng(shareDlg, Path.Combine(previewsDir, "11_share_friends_dialog.png"));
                shareDlg.Close();

                // 12. 12_onboarding_tour.png - карточка интерактивного обучения
                NavConsole.IsChecked = true;
                TabLogServer.IsChecked = true;
                SwitchLogSourceByIndex(0);
                OnboardingOverlayControl.StartTour(_onboardingService, forceShow: true, isSelfTestMode: false);
                UpdateLayout();
                await Task.Delay(240);
                bool p12 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "12_onboarding_tour.png"));
                OnboardingOverlayControl.HideOverlay();

                // 13. 13_backups_pinned.png - Бэкапы с поддержкой закрепления
                NavBackups.IsChecked = true;
                RefreshBackupsTab();
                UpdateLayout();
                await Task.Delay(220);
                bool p13 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "13_backups_pinned.png"));

                // 14. 14_web_companion.png - Вкладка Веб-пульт для друзей
                NavAutomation.IsChecked = true;
                ViewAutomation.SelectTab(3);
                UpdateLayout();
                await Task.Delay(220);
                bool p14 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "14_web_companion.png"));

                // 15. 15_mod_diff_window.png - Окно Что изменилось (Gale Diff + ServerSync)
                bool p15 = false;
                try
                {
                    var diffWin = new ModDiffWindow(_manager.ToolsRoot, _manager.ServerBepInExDir, _manager.Config.GaleProfileDir)
                    {
                        Owner = this
                    };
                    diffWin.Show();
                    diffWin.UpdateLayout();
                    await Task.Delay(280);
                    string diffPng = Path.Combine(previewsDir, "15_mod_diff_window.png");
                    diffWin.RenderPreviewToPng(diffPng);
                    p15 = File.Exists(diffPng) && new FileInfo(diffPng).Length > 1024;
                    diffWin.Close();
                }
                catch { p15 = false; }

                // 16. 16_players_rescue.png - Игроки -> Карточки спасения
                NavPlayers.IsChecked = true;
                TabPlayersRescue.IsChecked = true;
                await RefreshRescueCardsAsync();
                UpdateLayout();
                await Task.Delay(220);
                bool p16 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "16_players_rescue.png"));

                // 17. 17_doctor_diagnostics.png - Автоматизация -> Проверка и диагностика
                NavAutomation.IsChecked = true;
                ViewAutomation.SelectTab(2);
                await Task.Delay(80);
                await ViewAutomation.WaitForDoctorIdleAsync();
                await ViewAutomation.RunDoctorCheckAsync();
                UpdateLayout();
                await Task.Delay(260);
                bool p17 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "17_doctor_diagnostics.png"));

                // 18. 18_discord_bot.png - Автоматизация -> Уведомления и Discord (пульт и летопись)
                NavAutomation.IsChecked = true;
                ViewAutomation.SelectTab(1);
                UpdateLayout();
                await Task.Delay(240);
                bool notificationsNoScrollOk = ViewAutomation.IsNotificationsScrollFree();
                bool p18 = RenderVisualToPng(RootWindowBorder, Path.Combine(previewsDir, "18_discord_bot.png"));

                // Юнит-проверки v2.3: форматтер диска/архивов, slash-команды, карточка пульта, ephemeral и летопись
                string diskFmt = WorldAndNetworkDoctorService.FormatDiskSpaceSummary(325.5, 930.9, "C:\\");
                string archFmt = WorldAndNetworkDoctorService.FormatArchiveSizeMb(5, 12.4);
                bool diskFormatOk = !diskFmt.Contains("3261", StringComparison.Ordinal)
                    && (diskFmt.Contains("325,5", StringComparison.Ordinal) || diskFmt.Contains("325.5", StringComparison.Ordinal))
                    && !archFmt.Contains("121", StringComparison.Ordinal)
                    && (archFmt.Contains("12,4", StringComparison.Ordinal) || archFmt.Contains("12.4", StringComparison.Ordinal));

                bool discordSlashOk = false;
                try
                {
                    using var slashRuDoc = System.Text.Json.JsonDocument.Parse(DiscordBotService.BuildSlashCommandsPayloadJson(false));
                    using var slashEnDoc = System.Text.Json.JsonDocument.Parse(DiscordBotService.BuildSlashCommandsPayloadJson(true));
                    discordSlashOk = slashRuDoc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                        && slashRuDoc.RootElement.GetArrayLength() == 5
                        && slashEnDoc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                        && slashEnDoc.RootElement.GetArrayLength() == 5
                        && DiscordBotService.ResolveInteractionAction("онлайн") == "online"
                        && DiscordBotService.ResolveInteractionAction("online") == "online"
                        && DiscordBotService.ResolveInteractionAction("vh_online") == "online"
                        && DiscordBotService.ResolveInteractionAction("статус") == "status"
                        && DiscordBotService.ResolveInteractionAction("vh_status") == "status"
                        && DiscordBotService.ResolveInteractionAction("день") == "day"
                        && DiscordBotService.ResolveInteractionAction("vh_day") == "day"
                        && DiscordBotService.ResolveInteractionAction("итоги") == "summary"
                        && DiscordBotService.ResolveInteractionAction("vh_summary") == "summary"
                        && DiscordBotService.ResolveInteractionAction("вход") == "connect"
                        && DiscordBotService.ResolveInteractionAction("vh_connect") == "connect"
                        && DiscordBotService.ResolveInteractionAction("привет") == null;
                }
                catch { discordSlashOk = false; }

                bool discordPanelOk = false;
                try
                {
                    string panelJson = DiscordBotService.BuildControlPanelPayloadJson();
                    using var panelDoc = System.Text.Json.JsonDocument.Parse(panelJson);
                    var rows = panelDoc.RootElement.GetProperty("components");
                    var buttonIds = new List<string>();
                    foreach (var row in rows.EnumerateArray())
                    {
                        foreach (var btn in row.GetProperty("components").EnumerateArray())
                            buttonIds.Add(btn.GetProperty("custom_id").GetString() ?? "");
                    }
                    discordPanelOk = rows.GetArrayLength() == 2
                        && buttonIds.Count == 5
                        && buttonIds.Contains("vh_online")
                        && buttonIds.Contains("vh_status")
                        && buttonIds.Contains("vh_day")
                        && buttonIds.Contains("vh_summary")
                        && buttonIds.Contains("vh_connect");
                }
                catch { discordPanelOk = false; }

                bool discordEphemeralOk = false;
                try
                {
                    string ephJson = DiscordBotService.BuildEphemeralInteractionCallbackJson(new { title = "Тест", description = "OK" });
                    using var ephDoc = System.Text.Json.JsonDocument.Parse(ephJson);
                    discordEphemeralOk = ephDoc.RootElement.GetProperty("type").GetInt32() == 4
                        && ephDoc.RootElement.GetProperty("data").GetProperty("flags").GetInt32() == 64;
                }
                catch { discordEphemeralOk = false; }

                bool discordChronicleOk = false;
                try
                {
                    var sampleSnap = new ChronicleSnapshot
                    {
                        Ok = true,
                        LocalDate = "2026-12-23",
                        GameDayStart = 10,
                        GameDayCurrent = 14,
                        GameDaysPassed = 4,
                        PeakOnlineCount = 3,
                        PeakOnlineLocalTime = "21:40",
                        MaxPlayers = 10,
                        Players = new List<ChroniclePlayerEntry>
                        {
                            new() { Name = "Рагнар", TotalOnlineSeconds = 12000, SessionsCount = 2 }
                        },
                        Deltas = new ChronicleDeltas
                        {
                            BuiltPiecesDelta = 42,
                            ContainersDelta = 3,
                            PortalsDelta = 0,
                            ShipsDelta = 0,
                            PlantsDelta = 0
                        },
                        RaidsCount = 2,
                        RaidsList = new List<string> { "Земля трясётся (тролли)", "Земля трясётся (тролли)" },
                        TotalDeaths = 1,
                        DeathsByPlayer = new Dictionary<string, int> { ["Рагнар"] = 1 }
                    };
                    string chronJson = DiscordBotService.BuildDailyChronicleMessageJson(sampleSnap, isPreview: false);
                    using var chronDoc = System.Text.Json.JsonDocument.Parse(chronJson);
                    var embedEl = chronDoc.RootElement.GetProperty("embeds")[0];
                    var renderedParts = new List<string>
                    {
                        embedEl.GetProperty("title").GetString() ?? ""
                    };
                    foreach (var fld in embedEl.GetProperty("fields").EnumerateArray())
                    {
                        renderedParts.Add(fld.GetProperty("name").GetString() ?? "");
                        renderedParts.Add(fld.GetProperty("value").GetString() ?? "");
                    }
                    string renderedText = string.Join("\n", renderedParts);
                    bool dateOk = renderedText.Contains("23.12.2026", StringComparison.Ordinal);
                    bool durOk = renderedText.Contains("3 ч 20 мин", StringComparison.Ordinal);
                    bool noZeroLinesOk = !renderedText.Contains("кораблей", StringComparison.OrdinalIgnoreCase)
                        && !renderedText.Contains("порталов", StringComparison.OrdinalIgnoreCase);
                    bool triggerOk = !DiscordBotService.ShouldTriggerDailySummary(new DateTime(2026, 12, 23, 4, 59, 0), "05:00", "", true)
                        && DiscordBotService.ShouldTriggerDailySummary(new DateTime(2026, 12, 23, 5, 0, 0), "05:00", "", true)
                        && !DiscordBotService.ShouldTriggerDailySummary(new DateTime(2026, 12, 23, 5, 1, 0), "05:00", "2026-12-23", true);
                    discordChronicleOk = chronDoc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                        && dateOk && durOk && noZeroLinesOk && triggerOk
                        && !DiscordBotService.IsChronicleEmpty(sampleSnap)
                        && DiscordBotService.IsChronicleEmpty(new ChronicleSnapshot());
                }
                catch { discordChronicleOk = false; }

                bool discordCmdOk = discordSlashOk && discordPanelOk && discordEphemeralOk && discordChronicleOk;

                // Юнит-проверки v2.3: детектор ошибочной вставки Public Key / Application ID и invite URL
                string fakePubKey = new string('a', 32) + new string('9', 32);
                var pubKeyCheck = DiscordBotService.ValidateTokenFormat($"  \"{fakePubKey}\"  ");
                var appIdCheck = DiscordBotService.ValidateTokenFormat("Bot 123456789012345678");
                string fakeBotId = "123456789012345678";
                string fakeBotIdB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(fakeBotId)).TrimEnd('=');
                string fakeTokenWithPrefix = $"\"Bot {fakeBotIdB64}.dummy.sig\"";
                var cleanCheck = DiscordBotService.ValidateTokenFormat(fakeTokenWithPrefix);
                string? extractedBotId = DiscordBotService.ExtractBotIdFromToken(fakeTokenWithPrefix);
                string inviteUrl = extractedBotId != null ? DiscordBotService.BuildBotInviteUrl(extractedBotId) : "";
                bool discordTokenGuardOk = !pubKeyCheck.IsValid
                    && (pubKeyCheck.ErrorMessage?.Contains("Public Key", StringComparison.OrdinalIgnoreCase) == true)
                    && !appIdCheck.IsValid
                    && (appIdCheck.ErrorMessage?.Contains("ID приложения", StringComparison.OrdinalIgnoreCase) == true)
                    && cleanCheck.IsValid
                    && cleanCheck.CleanToken == $"{fakeBotIdB64}.dummy.sig"
                    && extractedBotId == fakeBotId
                    && inviteUrl == $"https://discord.com/oauth2/authorize?client_id={fakeBotId}&scope=bot%20applications.commands&permissions=84992";

                bool noDefenderCardOk = !ViewAutomation.LastDoctorHasDefenderCard;

                // Изолированная живая проверка встроенного Веб-Пульта на порту 18088 (без правки web_companion_config.json)
                bool webCompanionOk = false;
                string webCompanionInfo = "not run";
                try
                {
                    var testOpts = WebCompanionOptions.CreateDefault(_manager.ToolsRoot);
                    testOpts.Port = 18088;
                    testOpts.BindMode = "127.0.0.1";
                    testOpts.AdminPinHash = WebCompanionServerManager.HashPinForConfig("123456");
                    using var testHost = new WebCompanionHost(testOpts);
                    testHost.Start();
                    try
                    {
                        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
                        string healthBody = await http.GetStringAsync("http://127.0.0.1:18088/api/health");
                        string statusBody = await http.GetStringAsync("http://127.0.0.1:18088/api/public/status");
                        webCompanionOk = healthBody.Contains("\"ok\":true", StringComparison.OrdinalIgnoreCase)
                                      && statusBody.Contains("\"ok\":true", StringComparison.OrdinalIgnoreCase);
                        webCompanionInfo = webCompanionOk ? "HTTP 200 (/api/health + /api/public/status)" : "unexpected JSON";
                    }
                    finally
                    {
                        await testHost.StopAsync();
                    }
                }
                catch (Exception wex)
                {
                    webCompanionOk = false;
                    webCompanionInfo = wex.Message;
                }

                // Восстанавливаем исходный флаг свёрнутости инспектора
                ApplyInspectorCollapsedState(savedCollapsed, persist: false);

                // Проверка логики гарда закрытия (CanExitSafely)
                bool guardWhenRunning = !ServerManager.CanExitSafely(true, ServerStateKind.Online, false, false);
                bool guardWhenSaving = !ServerManager.CanExitSafely(false, ServerStateKind.Stopped, true, false);
                bool guardWhenBackup = !ServerManager.CanExitSafely(false, ServerStateKind.Stopped, false, true);
                bool guardWhenStopping = !ServerManager.CanExitSafely(true, ServerStateKind.Stopping, false, false);
                bool allowWhenStopped = ServerManager.CanExitSafely(false, ServerStateKind.Stopped, false, false);
                bool exitGuardOk = guardWhenRunning && guardWhenSaving && guardWhenBackup && guardWhenStopping && allowWhenStopped;

                bool bridgeDllExists = File.Exists(Path.Combine(_manager.ServerBepInExDir, @"plugins\_ValheimPanelBridge\ValheimPanelBridge.dll"));
                bool bridgeHiddenInMods = !_allModsCache.Any(m => m.IsInternalBridge || string.Equals(m.PackageId, "_ValheimPanelBridge", StringComparison.OrdinalIgnoreCase));
                int problemsCount = _manager.CollectAllProblems().Count;
                int bindingErrCount = App.BindingErrors.Count;
                bool p05CheckOk = !cfgEditorRequired || p05;
                bool previewsOk = p01 && p02 && p03 && p04 && p05CheckOk && p06 && p07 && p08 && p09 && p10 && p11 && p12 && p13 && p14 && p15 && p16 && p17 && p18;

                sb.AppendLine($"ToolsRoot      : {_manager.ToolsRoot}");
                sb.AppendLine($"Config         : ServerName={_manager.Config.ServerName}, World={_manager.Config.WorldName}, Port={_manager.Config.Port}");
                sb.AppendLine($"BridgeDll      : Present={bridgeDllExists}");
                sb.AppendLine($"ZeroTier       : Connected={_lastNetDiag.ZeroTierConnected}, Addr={_lastNetDiag.FriendAddress}, LAN={_lastNetDiag.LanIp}");
                sb.AppendLine($"Firewall       : {_lastNetDiag.FirewallStatusText} (Private={_lastNetDiag.FirewallPrivateOk}, Public={_lastNetDiag.FirewallPublicOk})");
                sb.AppendLine($"ServerProcess  : Running={realSnap.IsRunning}, PID={realSnap.Pid}, RAM={realSnap.RamGb:0.00} GB, CPU={realSnap.CpuPercent:0.0}%");
                sb.AppendLine($"BridgeOnline   : {_lastBridgeStatus?.Ok == true} (State={_lastBridgeStatus?.State ?? "n/a"}, TickRate={_lastBridgeStatus?.TickRate ?? 0:0.0})");
                sb.AppendLine($"Diagnostics    : ServerExe={_lastDiagnostics.ServerExeOk}, Doorstop={_lastDiagnostics.DoorstopOk}, Gale={_lastDiagnostics.GaleProfileOk}, Bridge={_lastDiagnostics.BridgeOk}, Issues={_lastDiagnostics.Issues.Count}");
                sb.AppendLine($"ProblemsCount  : {problemsCount}");
                sb.AppendLine($"WorldSaveFact  : {_lastDiagnostics.WorldSave.Summary}");
                sb.AppendLine($"CfgEditorFiles : {parsedCfgs.Count} (ParserOk={(cfgEditorRequired ? cfgParserOk.ToString() : "SKIP_CLEAN")}, ModCatalogLoaded={modCatalogLoaded})");
                sb.AppendLine($"CuratedCatalog : {curatedCount} (Ok={curatedCatalogOk})");
                sb.AppendLine($"GaleLabelCheck : {(galeLabelOk ? "PASS" : "FAIL")} ({galeComboText})");
                sb.AppendLine($"SettingsNoScrl : {(settingsNoScrollOk ? "PASS" : "FAIL")} (General={noScrollGeneral}, World={noScrollWorld}, Perf={noScrollPerf})");
                sb.AppendLine($"ScheduleNoScrl : {(scheduleNoScrollOk ? "PASS" : "FAIL")}");
                sb.AppendLine($"NotificationsNoScrl : {(notificationsNoScrollOk ? "PASS" : "FAIL")}");
                sb.AppendLine($"DiskFormatCheck : {(diskFormatOk ? "PASS" : "FAIL")} ({diskFmt} | {archFmt})");
                sb.AppendLine($"DiscordSlashCheck : {(discordSlashOk ? "PASS" : "FAIL")}");
                sb.AppendLine($"DiscordPanelCheck : {(discordPanelOk ? "PASS" : "FAIL")}");
                sb.AppendLine($"DiscordEphemeralCheck : {(discordEphemeralOk ? "PASS" : "FAIL")}");
                sb.AppendLine($"DiscordChronicleCheck : {(discordChronicleOk ? "PASS" : "FAIL")}");
                sb.AppendLine($"DiscordCmdCheck : {(discordCmdOk ? "PASS" : "FAIL")}");
                sb.AppendLine($"DiscordTokGuard : {(discordTokenGuardOk ? "PASS" : "FAIL")}");
                sb.AppendLine($"NoDefenderCard  : {(noDefenderCardOk ? "PASS" : "FAIL")}");
                sb.AppendLine($"ModsCached     : {_allModsCache.Count} (BridgeHidden={bridgeHiddenInMods})");
                sb.AppendLine($"BackupsCount   : {GridBackups.Items.Count}");
                sb.AppendLine($"TrayIconLoaded : {_tray.IsIconLoaded}");
                sb.AppendLine($"ExitGuardCheck : {(exitGuardOk ? "PASS" : "FAIL")}");
                sb.AppendLine($"WebCompanionCheck : {(webCompanionOk ? "PASS" : "FAIL")} ({webCompanionInfo})");
                sb.AppendLine($"Previews       : p01={p01}, p02={p02}, p03={p03}, p04={p04}, p05={p05}, p06={p06}, p07={p07}, p08={p08}, p09={p09}, p10={p10}, p11={p11}, p12={p12}, p13={p13}, p14={p14}, p15={p15}, p16={p16}, p17={p17}, p18={p18}");
                sb.AppendLine($"BindingErrors  : {bindingErrCount}");
                if (bindingErrCount > 0)
                {
                    foreach (string err in App.BindingErrors)
                        sb.AppendLine($"  [BINDING] {err}");
                }
                sb.AppendLine($"UnhandledError : {App.HadUnhandledError}");

                bool cfgCheckOk = !cfgEditorRequired || cfgParserOk;
                bool allPassed = !App.HadUnhandledError && bindingErrCount == 0 && bridgeDllExists && _lastDiagnostics.BridgeOk && exitGuardOk && webCompanionOk && previewsOk && cfgCheckOk && bridgeHiddenInMods && _tray.IsIconLoaded && settingsNoScrollOk && scheduleNoScrollOk && notificationsNoScrollOk && diskFormatOk && discordSlashOk && discordPanelOk && discordEphemeralOk && discordChronicleOk && discordCmdOk && discordTokenGuardOk && noDefenderCardOk && modCatalogLoaded && curatedCatalogOk && galeLabelOk;
                sb.AppendLine($"RESULT         : {(allPassed ? "PASS" : "FAIL")}");

                File.WriteAllText(Path.Combine(_manager.LogsDir, "panel_selftest.log"), sb.ToString(), new UTF8Encoding(false));
                PerformCleanExit(allPassed ? 0 : 1);
            }
            catch (Exception ex)
            {
                sb.AppendLine("RESULT         : FAIL");
                sb.AppendLine(ex.ToString());
                try { File.WriteAllText(Path.Combine(_manager.LogsDir, "panel_selftest.log"), sb.ToString(), new UTF8Encoding(false)); } catch { }
                PerformCleanExit(1);
            }
        }

        private async Task RunPublicPreviewsAsync()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] === ValheimServerPanel v2.3.1 --public-previews ===");
            string outputDir = Path.Combine(_manager.ToolsRoot, "docs", "images");
            Directory.CreateDirectory(outputDir);
            bool savedCollapsed = _manager.Config.InspectorCollapsed;

            try
            {
                _pollTimer.Stop();
                ApplyInspectorCollapsedState(false, persist: false);
                ApplyPublicPreviewDemoState();

                // 1. 01_console.png - вкладка Консоль со стерильным демо-логом и инспектором
                NavConsole.IsChecked = true;
                TabLogServer.IsChecked = true;
                SwitchLogSourceByIndex(0);
                ApplyPublicPreviewDemoLog();
                UpdateLayout();
                await Task.Delay(250);
                bool p01 = RenderVisualToPng(RootWindowBorder, Path.Combine(outputDir, "01_console.png"));

                // 2. 02_mod_config_ru.png - русский редактор .cfg модов
                bool p02 = false;
                var parsedCfgs = BepInExConfigParser.LoadAllConfigs(_manager.ServerConfigDir, includeSystem: false);
                if (parsedCfgs.Count > 0)
                {
                    var cfgWin = new ModConfigEditorWindow(_manager.ServerConfigDir, null)
                    {
                        Owner = this
                    };
                    cfgWin.Show();
                    cfgWin.SelectPinnedOverviewForSelfTest();
                    cfgWin.UpdateLayout();
                    await Task.Delay(260);
                    p02 = cfgWin.RenderPreviewToPng(Path.Combine(outputDir, "02_mod_config_ru.png"));
                    cfgWin.ForceCloseForSelfTest();
                }

                // 3. 03_discord_bot.png - вкладка Уведомления и Discord (стерильные канал и токен)
                NavAutomation.IsChecked = true;
                ViewAutomation.SelectTab(1);
                ViewAutomation.ApplyPublicPreviewDiscordDemoState();
                UpdateLayout();
                await Task.Delay(240);
                bool p03 = RenderVisualToPng(RootWindowBorder, Path.Combine(outputDir, "03_discord_bot.png"));

                // 4. 04_doctor_diagnostics.png - вкладка Проверка и диагностика (стерильный отчёт)
                ViewAutomation.ApplyPublicPreviewDoctorDemoState();
                ViewAutomation.SelectTab(2);
                ViewAutomation.ApplyPublicPreviewDoctorDemoState();
                UpdateLayout();
                await Task.Delay(240);
                bool p04 = RenderVisualToPng(RootWindowBorder, Path.Combine(outputDir, "04_doctor_diagnostics.png"));

                // 5. 05_mod_diff.png - окно изменений модов
                bool p05 = false;
                try
                {
                    var diffWin = new ModDiffWindow(_manager.ToolsRoot, _manager.ServerBepInExDir, _manager.Config.GaleProfileDir)
                    {
                        Owner = this
                    };
                    diffWin.Show();
                    diffWin.UpdateLayout();
                    await Task.Delay(280);
                    string diffPng = Path.Combine(outputDir, "05_mod_diff.png");
                    diffWin.RenderPreviewToPng(diffPng);
                    p05 = File.Exists(diffPng) && new FileInfo(diffPng).Length > 1024;
                    diffWin.Close();
                }
                catch { p05 = false; }

                // 6. 06_web_companion.png - вкладка Веб-пульт для друзей (стерильные адреса)
                NavAutomation.IsChecked = true;
                ViewAutomation.SelectTab(3);
                ViewAutomation.ApplyPublicPreviewWebCompanionDemoState();
                UpdateLayout();
                await Task.Delay(240);
                bool p06 = RenderVisualToPng(RootWindowBorder, Path.Combine(outputDir, "06_web_companion.png"));

                ApplyInspectorCollapsedState(savedCollapsed, persist: false);

                bool allOk = p01 && p02 && p03 && p04 && p05 && p06;
                sb.AppendLine($"OutputDir : {outputDir}");
                sb.AppendLine($"Previews  : 01_console={p01}, 02_mod_config_ru={p02}, 03_discord_bot={p03}, 04_doctor_diagnostics={p04}, 05_mod_diff={p05}, 06_web_companion={p06}");
                sb.AppendLine($"RESULT    : {(allOk ? "PASS" : "FAIL")}");
                File.WriteAllText(Path.Combine(_manager.LogsDir, "public_previews.log"), sb.ToString(), new UTF8Encoding(false));
                PerformCleanExit(allOk ? 0 : 1);
            }
            catch (Exception ex)
            {
                sb.AppendLine("RESULT    : FAIL");
                sb.AppendLine(ex.ToString());
                try { File.WriteAllText(Path.Combine(_manager.LogsDir, "public_previews.log"), sb.ToString(), new UTF8Encoding(false)); } catch { }
                PerformCleanExit(1);
            }
        }

        private void ApplyPublicPreviewDemoState()
        {
            TxtSidebarServerName.Text = "MyValheimServer";
            TxtWorldTitle.Text = "Midgard";
            ApplyWorldBadge("В сети", PillOnlineBg, PillOnlineBorder, MetricOk, MetricOk);
            DotInspectorState.Fill = MetricOk;
            DotCollapsedState.Fill = MetricOk;
            DotCollapsedState.ToolTip = "В сети";
            TxtInspectorState.Text = "В сети";
            TxtInspectorUptime.Text = "02:41:18";
            TxtInspectorUptime.Visibility = Visibility.Visible;
            PanelCtrlStopped.Visibility = Visibility.Collapsed;
            PanelCtrlRunning.Visibility = Visibility.Visible;
            PanelCtrlBusy.Visibility = Visibility.Collapsed;
            BtnSaveWorld.IsEnabled = true;
            PathCollapsedPower.Data = GeoPowerStop;
            PathCollapsedPower.Fill = MetricWarn;

            double budget = Math.Max(2.0, _manager.Config.RamBudgetGb);
            double sampleRam = Math.Min(budget * 0.29, 1.72);
            UpdateMetricsCard(cpuPercent: 14.2, allocatedThreads: _manager.GetConfiguredCpuThreads(), ramGb: sampleRam, ramBudgetGb: budget, tickRate: 49.8, tickTimeMs: 1.4);
            TxtWorldMeta.Text = "День 18 - Утро - Valheim 1.0.32";
            TxtCommandInput.IsEnabled = true;
            BtnSendCommand.IsEnabled = true;
            PanelQuickChips.IsEnabled = true;
            TxtCommandPlaceholder.Text = "Введите команду или / для подсказок...";

            _lastNetDiag = new NetworkDiagnosticResult
            {
                ZeroTierConnected = true,
                ZeroTierIp = "10.147.20.15",
                ZeroTierAdapter = "ZeroTier One",
                LanIp = "192.168.1.50",
                Port = 2456,
                FirewallPrivateEnabled = true,
                FirewallPublicEnabled = true,
                FirewallPrivateOk = true,
                FirewallPublicOk = true,
                FirewallStatusText = "Порты 2456-2458 открыты",
                FirewallDetails = "Входящие правила UDP 2456-2458 активны (Private + Public)"
            };

            TxtZeroTierAddr.Text = "10.147.20.15:2456";
            TxtZeroTierAddr.Foreground = (Brush)FindResource("TextPrimaryBrush");
            TxtZeroTierHint.Visibility = Visibility.Collapsed;
            BadgeFirewallOpen.Visibility = Visibility.Visible;
            TxtFirewallOpenLabel.Text = "Порты 2456-2458 открыты";
            BadgeFirewallOpen.ToolTip = "Порты UDP 2456-2458 открыты в брандмауэре Windows";
            BtnFirewallClosed.Visibility = Visibility.Collapsed;
        }

        private void ApplyPublicPreviewDemoLog()
        {
            Brush tagInfo = Freeze(new SolidColorBrush(Color.FromRgb(0x6C, 0x76, 0x89)));
            Brush tagOk = Freeze(new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99)));
            Brush tagGold = Freeze(new SolidColorBrush(Color.FromRgb(0xC9, 0x9A, 0x49)));
            Brush msgMain = Freeze(new SolidColorBrush(Color.FromRgb(0xD8, 0xDE, 0xE9)));
            Brush msgOk = Freeze(new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC)));

            _visibleLogs.Clear();
            TxtLogEmptyHint.Visibility = Visibility.Collapsed;
            void Add(string time, string tag, string msg, Brush tb, Brush mb)
            {
                _visibleLogs.Add(new LogLineItem
                {
                    Level = "Info",
                    Source = "Server",
                    Timestamp = time + "  ",
                    Tag = $"[{tag}]  ",
                    Message = msg,
                    Text = $"{time} [{tag}] {msg}",
                    TagBrush = tb,
                    MessageBrush = mb
                });
            }

            Add("18:02:11", "SYNC", "Профиль Gale проверен: 42 мода Vanilla+ синхронизированы с server_bepinex", tagGold, msgMain);
            Add("18:02:14", "INFO", "Valheim Dedicated Server 1.0.32 (network version 42)", tagInfo, msgMain);
            Add("18:02:15", "INFO", "Мир: Midgard | Сервер: MyValheimServer | Порт: UDP 2456 | Режим: ZeroTier + LAN", tagInfo, msgMain);
            Add("18:02:17", "INFO", "BepInEx 5.4.2360 загружен, активен ValheimPanelBridge 1.4.0 (127.0.0.1:24590)", tagInfo, msgMain);
            Add("18:02:23", "OK",   "Opened Steam server: мир Midgard готов к подключениям", tagOk, msgOk);
            Add("18:02:24", "OK",   "Prefab Wipe Guard: эталон префабов проверен, пропавших объектов нет", tagOk, msgOk);
            Add("18:04:12", "INFO", "Подключение игрока: Ragnar (ZeroTier, ping 18 мс)", tagInfo, msgMain);
            Add("18:06:45", "INFO", "Подключение игрока: Lagertha (ZeroTier, ping 24 мс)", tagInfo, msgMain);
            Add("18:32:00", "OK",   "Автосохранение мира Midgard завершено за 184 мс (свободно 612,0 ГБ)", tagOk, msgOk);
            Add("18:41:18", "INFO", "Тикрейт стабилен: 49.8 / 50 т/с (ср. шаг 1.4 мс, ОЗУ 1.72 / 6.0 ГБ)", tagInfo, msgMain);
        }

        private void ApplyPreviewOnlineInspectorState()
        {
            ApplyWorldBadge("В сети", PillOnlineBg, PillOnlineBorder, MetricOk, MetricOk);
            DotInspectorState.Fill = MetricOk;
            DotCollapsedState.Fill = MetricOk;
            DotCollapsedState.ToolTip = "В сети";
            TxtInspectorState.Text = "В сети";
            TxtInspectorUptime.Text = "00:14:27";
            TxtInspectorUptime.Visibility = Visibility.Visible;
            PanelCtrlStopped.Visibility = Visibility.Collapsed;
            PanelCtrlRunning.Visibility = Visibility.Visible;
            PanelCtrlBusy.Visibility = Visibility.Collapsed;
            BtnSaveWorld.IsEnabled = true;
            PathCollapsedPower.Data = GeoPowerStop;
            PathCollapsedPower.Fill = MetricWarn;

            double budget = Math.Max(2.0, _manager.Config.RamBudgetGb);
            double sampleRam = Math.Min(budget * 0.29, 1.72);
            UpdateMetricsCard(cpuPercent: 14.2, allocatedThreads: _manager.GetConfiguredCpuThreads(), ramGb: sampleRam, ramBudgetGb: budget, tickRate: 49.8, tickTimeMs: 1.4);
            TxtWorldMeta.Text = "День 12 - Утро - Valheim 1.0.32";
            TxtCommandInput.IsEnabled = true;
            BtnSendCommand.IsEnabled = true;
            PanelQuickChips.IsEnabled = true;
            TxtCommandPlaceholder.Text = "Введите команду или / для подсказок...";
        }

        private bool RenderVisualToPng(FrameworkElement visual, string outputPath)
        {
            try
            {
                UpdateLayout();
                var dpi = VisualTreeHelper.GetDpi(this);
                int w = Math.Max(1, (int)Math.Round(ActualWidth * dpi.DpiScaleX));
                int h = Math.Max(1, (int)Math.Round(ActualHeight * dpi.DpiScaleY));

                var rtb = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                rtb.Render(visual);

                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
                encoder.Save(fs);
                return File.Exists(outputPath) && new FileInfo(outputPath).Length > 1024;
            }
            catch
            {
                return false;
            }
        }

        private bool RenderWindowToPng(Window win, string outputPath)
        {
            try
            {
                if (win.Content is FrameworkElement fe)
                {
                    win.UpdateLayout();
                    var dpi = VisualTreeHelper.GetDpi(win);
                    double wDip = fe.ActualWidth > 10 ? fe.ActualWidth : win.ActualWidth;
                    double hDip = fe.ActualHeight > 10 ? fe.ActualHeight : win.ActualHeight;
                    int w = Math.Max(1, (int)Math.Round(wDip * dpi.DpiScaleX));
                    int h = Math.Max(1, (int)Math.Round(hDip * dpi.DpiScaleY));
                    var rtb = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                    rtb.Render(fe);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(rtb));
                    Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                    using var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    encoder.Save(fs);
                    return File.Exists(outputPath) && new FileInfo(outputPath).Length > 1024;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        // =========================================================================
        // НАВИГАЦИЯ ПО 6 РАЗДЕЛАМ
        // =========================================================================
        private void NavSection_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized) return;
            ViewConsole.Visibility = NavConsole.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ViewPlayers.Visibility = NavPlayers.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ViewMods.Visibility = NavMods.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ViewBackups.Visibility = NavBackups.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ViewAutomation.Visibility = NavAutomation.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ViewSettings.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

            if (NavPlayers.IsChecked == true) RefreshPlayersJournal();
            if (NavSettings.IsChecked == true) RefreshPathsIndicators();
        }

        // =========================================================================
        // ГЛАВНЫЙ ТАЙМЕР ОПРОСА (1 Гц)
        // =========================================================================
        private async Task PollTickAsync()
        {
            if (_pollInProgress) return;
            _pollInProgress = true;
            try
            {
                var snap = _manager.RefreshProcessSnapshot();
                _lastProcessSnap = snap;

                BridgeStatusResponse? status = null;
                if (snap.IsRunning)
                {
                    status = await _manager.Bridge.GetStatusAsync();
                }
                _lastBridgeStatus = status;
                _manager.UpdateStateFromBridge(status, snap.IsRunning);

                // Prefab Wipe Guard [A-01]: автозакрепление 3 здоровых бэкапов и красный баннер
                if (snap.IsRunning && status?.Ok == true && status.PrefabGuardTripped)
                {
                    TxtPrefabGuardTitle.Text = $"Защита мира: пропало {status.MissingPrefabsCount} префабов модов!";
                    TxtPrefabGuardMessage.Text = "Автосохранение заблокировано, 3 последних здоровых бэкапа закреплены от ротации. Проверьте подробности или верните удалённый мод.";
                    PrefabGuardBanner.Visibility = Visibility.Visible;

                    if (!_selfTestMode && !_prefabGuardAutoPinnedThisSession)
                    {
                        _prefabGuardAutoPinnedThisSession = true;
                        _ = Task.Run(async () =>
                        {
                            var pinRes = await _manager.RunBackupPinAsync(pinLatest: 3, reason: "PrefabGuard");
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                RefreshBackupsTab();
                                ShowToast(pinRes.Ok
                                    ? "Prefab Guard: 3 последних здоровых бэкапа закреплены."
                                    : "Не удалось закрепить бэкапы: " + pinRes.Output, pinRes.Ok ? ToastGold : ToastRed);
                            });
                        });
                    }
                }
                else
                {
                    PrefabGuardBanner.Visibility = Visibility.Collapsed;
                    if (!snap.IsRunning) _prefabGuardAutoPinnedThisSession = false;
                }

                // Радар маршрутов ZeroTier DIRECT/RELAY [B-01]
                if (!_selfTestMode && snap.IsRunning && status?.Ok == true && status.Players.Count > 0)
                {
                    if ((DateTime.UtcNow - _lastPeerRadarUtc).TotalSeconds >= 15)
                        _ = RefreshPeerRadarAsync(status);
                    else if (_lastPeerRadar != null)
                    {
                        foreach (var p in status.Players)
                        {
                            string r = ServerManager.ResolvePlayerRouteMode(p.Endpoint, _lastPeerRadar);
                            if (!string.IsNullOrEmpty(r)) p.RouteMode = r;
                        }
                    }
                }

                UpdateLiveUi(snap, status);

                if (_aiAssistantWindow != null && _aiAssistantWindow.IsLoaded)
                {
                    _aiAssistantService.UpdateContext(BuildAiContextSnapshot());
                }

                if (!_selfTestMode)
                {
                    ProcessWebhookTelemetry(snap, status);
                }

                if (_activeLogSourceIndex != 3 && _logReader.Poll(out bool resetOccurred))
                {
                    RebuildVisibleLogs(scrollToEnd: TglAutoScroll.IsChecked == true, fullReset: resetOccurred);
                }

                if ((DateTime.UtcNow - _lastNetCheckUtc).TotalSeconds >= 15)
                {
                    await RefreshNetworkDiagnosticsAsync();
                }
                if ((DateTime.UtcNow - _lastPlayersRefreshUtc).TotalSeconds >= 10)
                {
                    RefreshPlayersJournal();
                    RefreshProblemsCounter();
                }
                if ((DateTime.UtcNow - _lastDiagnosticsUtc).TotalSeconds >= 20)
                {
                    RunDiagnosticsCheck();
                }
                if (!_selfTestMode && (DateTime.UtcNow - _lastHostCheckUtc).TotalSeconds >= 60)
                {
                    _ = RefreshHostAndZeroTierShieldAsync();
                }

                // Умная защита от утечек памяти
                if (!_selfTestMode && _manager.Config.SmartMemoryProtection &&
                    snap.IsRunning && status?.Ok == true && status.WorldOpen && !_smartRestartInProgress)
                {
                    await EvaluateSmartMemoryProtectionAsync(snap, status);
                }
                else
                {
                    _ramOverBudgetSinceUtc = DateTime.MinValue;
                }

                if (snap.UnexpectedCrash && !_selfTestMode)
                {
                    ShowToast("Обнаружен сбой сервера: автоперезапуск через 5 с...", ToastRed);
                    await Task.Delay(5000);
                    if (!_manager.UserRequestedStop)
                    {
                        var r = await _manager.StartServerAsync(skipPreStartBackup: true);
                        ShowToast(r.Message, r.Ok ? ToastGreen : ToastRed);
                    }
                }

                UpdateAutoBackupSchedule(snap.IsRunning && status?.Ok == true && status.WorldOpen);
            }
            catch (Exception ex)
            {
                ShowToast("Ошибка обновления показателей: " + ex.Message, ToastRed);
            }
            finally
            {
                _pollInProgress = false;
            }
        }

        private async Task EvaluateSmartMemoryProtectionAsync(ProcessSnapshot snap, BridgeStatusResponse status)
        {
            double budgetGb = Math.Max(2.0, _manager.Config.RamBudgetGb);
            double ratio = snap.RamGb / budgetGb;

            if (ratio >= 0.90 && (DateTime.UtcNow - _lastAutoGcUtc).TotalMinutes >= 10)
            {
                _lastAutoGcUtc = DateTime.UtcNow;
                var gcRes = await _manager.Bridge.RunGcAsync();
                if (gcRes.Ok)
                {
                    ShowToast($"Автоочистка памяти ({snap.RamGb:0.00} / {budgetGb:0.0} ГБ): {gcRes.DurationMs} мс.", ToastGold);
                }
            }

            if (ratio >= 1.0 && status.PlayerCount == 0)
            {
                if (_ramOverBudgetSinceUtc == DateTime.MinValue)
                {
                    _ramOverBudgetSinceUtc = DateTime.UtcNow;
                }
                else if ((DateTime.UtcNow - _ramOverBudgetSinceUtc).TotalSeconds >= 60)
                {
                    _smartRestartInProgress = true;
                    _ramOverBudgetSinceUtc = DateTime.MinValue;
                    try
                    {
                        ShowToast("Превышен бюджет ОЗУ при 0 игроках: плановое сохранение и перезапуск сервера...", ToastGold);
                        var res = await _manager.RestartServerAsync();
                        ShowToast(res.Message, res.Ok ? ToastGreen : ToastRed);
                    }
                    finally
                    {
                        _smartRestartInProgress = false;
                    }
                }
            }
            else
            {
                _ramOverBudgetSinceUtc = DateTime.MinValue;
            }
        }

        private void UpdateLiveUi(ProcessSnapshot snap, BridgeStatusResponse? status)
        {
            TxtSidebarServerName.Text = _manager.Config.ServerName;
            TxtWorldTitle.Text = _manager.Config.WorldName;

            string gameVer = !string.IsNullOrWhiteSpace(status?.ValheimVersion)
                ? status.ValheimVersion.TrimStart('v', 'V')
                : "1.0.32";
            TxtSidebarVersion.Text = $"Игра {gameVer} · Панель 2.3.1";

            bool running = snap.IsRunning;
            bool bridgeOnline = running && status?.Ok == true;
            bool isBusy = _manager.IsBusyTransition || _manager.State == ServerStateKind.Starting;

            CanRestoreBackups = !running && !isBusy && !_manager.IsBackupRunning;
            BtnSyncModsNow.IsEnabled = !running && !isBusy;

            // Доступность поля ввода команд
            bool canSendCommands = bridgeOnline && status!.WorldOpen;
            TxtCommandInput.IsEnabled = canSendCommands;
            BtnSendCommand.IsEnabled = canSendCommands;
            PanelQuickChips.IsEnabled = canSendCommands;
            TxtCommandPlaceholder.Text = canSendCommands
                ? "Введите команду или / для подсказок..."
                : "Запустите сервер для отправки команд";

            string uptimeStr = $"{(int)snap.Uptime.TotalHours:00}:{snap.Uptime.Minutes:00}:{snap.Uptime.Seconds:00}";

            switch (_manager.State)
            {
                case ServerStateKind.Online:
                    bool savingNow = status?.IsSaving == true || _manager.IsManualSaveRunning;
                    string stateLabel = savingNow ? "Сохранение..." : "В сети";
                    Brush stBrush = savingNow ? MetricWarn : MetricOk;
                    ApplyWorldBadge(stateLabel, savingNow ? PillAmberBg : PillOnlineBg, savingNow ? PillAmberBorder : PillOnlineBorder, stBrush, stBrush);
                    DotInspectorState.Fill = stBrush;
                    DotCollapsedState.Fill = stBrush;
                    DotCollapsedState.ToolTip = stateLabel;
                    TxtInspectorState.Text = stateLabel;
                    TxtInspectorUptime.Text = uptimeStr;
                    TxtInspectorUptime.Visibility = Visibility.Visible;
                    PanelCtrlStopped.Visibility = Visibility.Collapsed;
                    PanelCtrlRunning.Visibility = Visibility.Visible;
                    PanelCtrlBusy.Visibility = Visibility.Collapsed;
                    BtnSaveWorld.IsEnabled = bridgeOnline && status!.WorldOpen && !_manager.IsManualSaveRunning;
                    PathCollapsedPower.Data = GeoPowerStop;
                    PathCollapsedPower.Fill = MetricWarn;
                    BtnCollapsedPower.ToolTip = "Сохранить и остановить сервер";
                    break;

                case ServerStateKind.SyncingMods:
                    ShowTransitionState("Синхронизация...");
                    break;

                case ServerStateKind.BackingUp:
                    ShowTransitionState("Резервная копия...");
                    break;

                case ServerStateKind.Starting:
                    ShowTransitionState("Запуск...");
                    break;

                case ServerStateKind.Stopping:
                    ShowTransitionState("Сохранение...");
                    break;

                default:
                    ApplyWorldBadge("Остановлен", PillStoppedBg, PillStoppedBorder, DotStopped, PillStoppedFg);
                    DotInspectorState.Fill = DotStopped;
                    DotCollapsedState.Fill = DotStopped;
                    DotCollapsedState.ToolTip = "Остановлен";
                    TxtInspectorState.Text = "Остановлен";
                    TxtInspectorUptime.Visibility = Visibility.Collapsed;
                    PanelCtrlStopped.Visibility = Visibility.Visible;
                    PanelCtrlRunning.Visibility = Visibility.Collapsed;
                    PanelCtrlBusy.Visibility = Visibility.Collapsed;
                    PathCollapsedPower.Data = GeoPowerPlay;
                    PathCollapsedPower.Fill = (Brush)FindResource("AccentGoldBrush");
                    BtnCollapsedPower.ToolTip = "Запустить сервер";
                    break;
            }

            // Живые метрики строго процесса valheim_server.exe
            if (running)
            {
                double budgetGb = Math.Max(2.0, _manager.Config.RamBudgetGb);
                double tickRate = bridgeOnline ? status!.TickRate : 0.0;
                double tickMs = bridgeOnline ? status!.TickTimeMs : 0.0;
                UpdateMetricsCard(snap.CpuPercent, snap.AllocatedThreads, snap.RamGb, budgetGb, tickRate, tickMs);
            }
            else
            {
                PanelMetricsLive.Visibility = Visibility.Collapsed;
                TxtMetricsOffline.Visibility = Visibility.Visible;
            }

            if (bridgeOnline && status != null)
            {
                string timeOfDay = FormatTimeOfDay(status.DayFraction, status.IsNight);
                string versionClean = string.IsNullOrWhiteSpace(status.ValheimVersion) ? "1.0.32" : status.ValheimVersion;
                string meta = $"День {status.Day} - {timeOfDay} - Valheim {versionClean}";
                if (!string.IsNullOrWhiteSpace(status.ActiveEvent))
                    meta += $" - Рейд: {status.ActiveEvent}";
                if (status.IsSaving)
                    meta += " - Сохранение...";
                TxtWorldMeta.Text = meta;

                TxtInspectorPlayerCount.Text = $"{status.PlayerCount} / {status.MaxPlayers}";
                TxtCollapsedPlayerCount.Text = status.PlayerCount.ToString();
                LstInspectorPlayers.ItemsSource = status.Players;
                TxtInspectorNoPlayers.Visibility = status.Players.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

                _tray.UpdateStatus($"Сервер: В сети ({status.PlayerCount}/{status.MaxPlayers})", serverRunning: true, canStopNow: !_manager.IsBusyTransition);
            }
            else
            {
                TxtWorldMeta.Text = running
                    ? "Идёт загрузка мира: ожидание ответа моста..."
                    : _lastDiagnostics.WorldSave.Summary;

                TxtInspectorPlayerCount.Text = "0 / 10";
                TxtCollapsedPlayerCount.Text = "0";
                LstInspectorPlayers.ItemsSource = null;
                TxtInspectorNoPlayers.Visibility = Visibility.Visible;

                string trayLabel = running ? "Сервер: Запуск..." : "Сервер: Остановлен";
                _tray.UpdateStatus(trayLabel, serverRunning: running, canStopNow: running && !_manager.IsBusyTransition);
            }
        }

        private void UpdateMetricsCard(double cpuPercent, int allocatedThreads, double ramGb, double ramBudgetGb, double tickRate, double tickTimeMs)
        {
            PanelMetricsLive.Visibility = Visibility.Visible;
            TxtMetricsOffline.Visibility = Visibility.Collapsed;

            const double fullBarWidth = 228.0;

            // ЦП сервера
            Brush cpuBrush = cpuPercent < 65.0 ? MetricOk : (cpuPercent <= 85.0 ? MetricWarn : MetricCrit);
            TxtMetricCpuValue.Text = $"{cpuPercent:0.0}%";
            TxtMetricCpuValue.Foreground = cpuBrush;
            BarMetricCpu.Background = cpuBrush;
            BarMetricCpu.Width = Math.Clamp(cpuPercent / 100.0, 0.0, 1.0) * fullBarWidth;
            RowMetricCpu.ToolTip = $"Загрузка процесса valheim_server.exe (выделено потоков ЦП: {allocatedThreads} из {Environment.ProcessorCount})";

            // Память ОЗУ процесса
            double ramRatio = ramBudgetGb > 0.1 ? (ramGb / ramBudgetGb) : 0.0;
            Brush ramBrush = ramRatio < 0.75 ? MetricOk : (ramRatio <= 0.90 ? MetricWarn : MetricCrit);
            TxtMetricRamValue.Text = $"{ramGb:0.00} / {ramBudgetGb:0.0} ГБ";
            TxtMetricRamValue.Foreground = ramBrush;
            BarMetricRam.Background = ramBrush;
            BarMetricRam.Width = Math.Clamp(ramRatio, 0.0, 1.0) * fullBarWidth;
            RowMetricRam.ToolTip = $"Фактический объём памяти WorkingSet64 процесса valheim_server.exe ({Math.Round(ramGb * 1024)} МБ)";

            // Тикрейт сервера
            if (tickRate > 0.1)
            {
                Brush tickBrush = tickRate >= 27.0 ? MetricOk : (tickRate >= 18.0 ? MetricWarn : MetricCrit);
                TxtMetricTickValue.Text = $"{tickRate:0.0} т/с";
                TxtMetricTickValue.Foreground = tickBrush;
                TxtMetricTickMs.Text = $"{tickTimeMs:0.0} мс";
                BarMetricTick.Background = tickBrush;
                BarMetricTick.Width = Math.Clamp(tickRate / 50.0, 0.0, 1.0) * fullBarWidth;
            }
            else
            {
                TxtMetricTickValue.Text = "замер...";
                TxtMetricTickValue.Foreground = PillStoppedFg;
                TxtMetricTickMs.Text = "";
                BarMetricTick.Width = 0;
            }
            RowMetricTick.ToolTip = "Фактический серверный тикрейт за скользящее окно 1.8 с и среднее время тика";
        }

        private void ShowTransitionState(string label)
        {
            ApplyWorldBadge(label, PillAmberBg, PillAmberBorder, MetricWarn, PillAmberFg);
            DotInspectorState.Fill = MetricWarn;
            DotCollapsedState.Fill = MetricWarn;
            DotCollapsedState.ToolTip = label;
            TxtInspectorState.Text = label;
            TxtInspectorUptime.Visibility = Visibility.Collapsed;
            PanelCtrlStopped.Visibility = Visibility.Collapsed;
            PanelCtrlRunning.Visibility = Visibility.Collapsed;
            PanelCtrlBusy.Visibility = Visibility.Visible;
            BtnBusyState.Content = label;
        }

        private void ApplyWorldBadge(string text, Brush bg, Brush border, Brush dotFill, Brush fg)
        {
            BadgeWorldStatus.Background = bg;
            BadgeWorldStatus.BorderBrush = border;
            DotWorldStatus.Fill = dotFill;
            TxtWorldStatus.Text = text;
            TxtWorldStatus.Foreground = fg;
        }

        private static string FormatTimeOfDay(float dayFraction, bool isNight)
        {
            if (dayFraction > 0.001f)
            {
                if (dayFraction >= 0.22f && dayFraction < 0.38f) return "Утро";
                if (dayFraction >= 0.38f && dayFraction < 0.72f) return "День";
                if (dayFraction >= 0.72f && dayFraction < 0.86f) return "Вечер";
                return "Ночь";
            }
            return isNight ? "Ночь" : "День";
        }

        private async void UpdateAutoBackupSchedule(bool serverOnline)
        {
            int intervalMin = _manager.Config.BackupIntervalMinutes;
            if (!serverOnline || intervalMin <= 0)
            {
                TxtNextAutoBackup.Text = intervalMin <= 0
                    ? "Автобэкап отключён - формат мира Valheim 1.0 (.fwl2, .db2, .chunk)"
                    : "Автобэкап работает при запущенном сервере - формат Valheim 1.0";
                _lastAutoBackupUtc = DateTime.UtcNow;
                return;
            }

            TimeSpan elapsed = DateTime.UtcNow - _lastAutoBackupUtc;
            TimeSpan remaining = TimeSpan.FromMinutes(intervalMin) - elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                _lastAutoBackupUtc = DateTime.UtcNow;
                ShowToast("Создание планового автобэкапа мира...", ToastGold);
                var res = await _manager.RunBackupScriptAsync("Backup", tag: "auto", skipLiveSave: false);
                RefreshBackupsTab();
                if (res.Ok && !_selfTestMode)
                {
                    var latest = _manager.LoadBackups().FirstOrDefault();
                    double sizeMb = latest != null ? latest.SizeBytes / (1024.0 * 1024.0) : 0;
                    _notifier.NotifyBackupCreated(_manager.Config.WorldName, latest?.FileName ?? "auto.zip", sizeMb);
                }
                ShowToast(res.Ok ? "Плановый автобэкап мира создан." : $"Ошибка автобэкапа: {res.Output}", res.Ok ? ToastGreen : ToastRed);
            }
            else
            {
                TxtNextAutoBackup.Text = $"Следующий автобэкап через {(int)remaining.TotalMinutes} мин {remaining.Seconds:00} с";
            }
        }

        // =========================================================================
        // СЕТЬ: ZEROTIER И WINDOWS FIREWALL
        // =========================================================================
        private async Task RefreshNetworkDiagnosticsAsync()
        {
            _lastNetCheckUtc = DateTime.UtcNow;
            int port = _manager.Config.Port;
            var diag = await Task.Run(() => _manager.Network.Inspect(port));
            _lastNetDiag = diag;

            if (diag.ZeroTierConnected)
            {
                TxtZeroTierAddr.Text = $"{diag.ZeroTierIp}:{port}";
                TxtZeroTierAddr.Foreground = (Brush)FindResource("TextPrimaryBrush");
                TxtZeroTierHint.Visibility = Visibility.Collapsed;
            }
            else if (!string.IsNullOrEmpty(diag.LanIp))
            {
                TxtZeroTierAddr.Text = $"{diag.LanIp}:{port}";
                TxtZeroTierAddr.Foreground = (Brush)FindResource("TextSecondaryBrush");
                TxtZeroTierHint.Text = "ZeroTier не найден: показан локальный IP";
                TxtZeroTierHint.Visibility = Visibility.Visible;
            }
            else
            {
                TxtZeroTierAddr.Text = "ZeroTier не найден";
                TxtZeroTierAddr.Foreground = (Brush)FindResource("TextMutedBrush");
                TxtZeroTierHint.Text = "Подключитесь к сети ZeroTier One";
                TxtZeroTierHint.Visibility = Visibility.Visible;
            }

            if (diag.FirewallDisabledOnActiveProfiles)
            {
                BadgeFirewallOpen.Visibility = Visibility.Visible;
                TxtFirewallOpenLabel.Text = "Брандмауэр выключен";
                BadgeFirewallOpen.ToolTip = "Брандмауэр Windows выключен - порты сервера не блокируются";
                BtnFirewallClosed.Visibility = Visibility.Collapsed;
            }
            else if (diag.FirewallAllOk)
            {
                BadgeFirewallOpen.Visibility = Visibility.Visible;
                TxtFirewallOpenLabel.Text = "Порты открыты";
                BadgeFirewallOpen.ToolTip = diag.FirewallDetails;
                BtnFirewallClosed.Visibility = Visibility.Collapsed;
            }
            else
            {
                BadgeFirewallOpen.Visibility = Visibility.Collapsed;
                BtnFirewallClosed.Visibility = Visibility.Visible;
                BtnFirewallClosed.ToolTip = diag.FirewallDetails;
                TxtFirewallClosedLabel.Text = "Порты закрыты: открыть";
            }
        }

        private void BtnCopyZeroTier_Click(object sender, RoutedEventArgs e)
        {
            string addr = _lastNetDiag.ZeroTierConnected
                ? $"{_lastNetDiag.ZeroTierIp}:{_manager.Config.Port}"
                : (!string.IsNullOrEmpty(_lastNetDiag.LanIp) ? $"{_lastNetDiag.LanIp}:{_manager.Config.Port}" : "");

            if (string.IsNullOrEmpty(addr))
            {
                ShowToast("Адрес для копирования не найден. Проверьте ZeroTier.", ToastRed);
                return;
            }

            try { Clipboard.SetText(addr); } catch { }
            TxtCopiedBadge.Visibility = Visibility.Visible;
            _copiedBadgeTimer.Stop();
            _copiedBadgeTimer.Start();
        }

        private async void BtnFixFirewall_Click(object sender, RoutedEventArgs e)
        {
            BtnFirewallClosed.IsEnabled = false;
            try
            {
                ShowToast($"Открытие UDP {_manager.Config.Port}-{_manager.Config.Port + 2} в брандмауэре...", ToastGold);
                var (ok, msg) = await _manager.Network.OpenFirewallPortsElevatedAsync(_manager.Config.Port);
                ShowToast(msg, ok ? ToastGreen : ToastRed);
                await RefreshNetworkDiagnosticsAsync();
            }
            finally
            {
                BtnFirewallClosed.IsEnabled = true;
            }
        }

        // =========================================================================
        // УПРАВЛЕНИЕ ЖИЗНЕННЫМ ЦИКЛОМ СЕРВЕРА (С ПОДТВЕРЖДЕНИЯМИ)
        // =========================================================================
        private async void BtnStart_Click(object sender, RoutedEventArgs e) => await StartServerActionAsync();

        private async Task StartServerActionAsync()
        {
            var (ok, msg) = await _manager.StartServerAsync();
            ShowToast(msg, ok ? ToastGreen : ToastRed);
            RefreshModsTab();
            RefreshBackupsTab();
            RunDiagnosticsCheck();
            if (ok)
            {
                _lastAutoBackupUtc = DateTime.UtcNow;
                TabLogServer.IsChecked = true;
                SwitchLogSourceByIndex(0);
                if (_webCompanion.CurrentConfig.AutoStartWithServer && !_webCompanion.IsRunning)
                {
                    _ = StartWebCompanionQuietlyAsync();
                }
                var botCfg = _scheduler.Config.DiscordBot;
                if (botCfg != null && botCfg.DiscordBotEnabled && botCfg.DiscordAutoStartWithServer && !_discordBot.IsRunning &&
                    !string.IsNullOrWhiteSpace(botCfg.DiscordBotTokenProtected))
                {
                    _ = _discordBot.StartAsync(botCfg);
                }
            }
        }

        private async void BtnStop_Click(object sender, RoutedEventArgs e) => await StopServerWithConfirmAsync();

        private async Task StopServerWithConfirmAsync()
        {
            var dlg = new ConfirmDialog(
                "Сохранить и остановить сервер",
                "Сервер сначала сохранит текущий прогресс мира, затем штатно завершит работу и создаст резервную копию (если включено). Остановить сервер?",
                "Сохранить и остановить",
                isDanger: false,
                cancelText: "Отмена")
            { Owner = this };

            if (dlg.ShowDialog() != true || dlg.Choice != ConfirmChoice.Primary) return;

            var (ok, msg) = await _manager.StopServerAsync();
            ShowToast(msg, ok ? ToastGreen : ToastRed);
            RefreshBackupsTab();
            RunDiagnosticsCheck();
        }

        private async void BtnRestart_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new ConfirmDialog(
                "Перезапуск сервера",
                "Сервер сохранит мир, штатно остановится и сразу запустится снова (с обновлением модов из Gale). Выполнить перезапуск?",
                "Перезапустить",
                isDanger: false,
                cancelText: "Отмена")
            { Owner = this };

            if (dlg.ShowDialog() != true || dlg.Choice != ConfirmChoice.Primary) return;

            var (ok, msg) = await _manager.RestartServerAsync();
            ShowToast(msg, ok ? ToastGreen : ToastRed);
            RefreshModsTab();
            RefreshBackupsTab();
            RunDiagnosticsCheck();
        }

        private async void BtnForceKill_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new ConfirmDialog(
                "Принудительное завершение",
                "Процесс valheim_server.exe будет завершён НЕМЕДЛЕННО без сохранения мира.\n\nВесь игровой прогресс с момента последнего автосохранения будет потерян. Продолжить?",
                "Завершить без сохранения",
                isDanger: true,
                cancelText: "Отмена")
            { Owner = this };

            if (dlg.ShowDialog() != true || dlg.Choice != ConfirmChoice.Primary) return;

            var (ok, msg) = await _manager.ForceKillServerAsync();
            ShowToast(msg, ok ? ToastGold : ToastRed);
            RunDiagnosticsCheck();
        }

        private async void BtnSaveWorld_Click(object sender, RoutedEventArgs e)
        {
            ShowToast("Сохранение мира...", ToastGold);
            var res = await _manager.SaveWorldTrackedAsync();
            if (res.Ok)
            {
                ShowToast(res.Message, ToastGreen);
                AppendBridgeOutput("save", new List<string> { res.Message }, isError: false);
            }
            else
            {
                ShowToast("Ошибка сохранения: " + res.Error, ToastRed);
                AppendBridgeOutput("save", new List<string> { res.Error ?? "Неизвестная ошибка" }, isError: true);
            }
        }

        // =========================================================================
        // РАЗДЕЛ 1: КОНСОЛЬ (4 вкладки + сводка проблем)
        // =========================================================================
        private void LogSourceTab_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized) return;
            int idx = TabLogBepInEx.IsChecked == true ? 1
                    : TabLogSync.IsChecked == true ? 2
                    : TabLogProblems.IsChecked == true ? 3
                    : 0;
            SwitchLogSourceByIndex(idx);
        }

        private void SwitchLogSourceByIndex(int index)
        {
            _activeLogSourceIndex = index;
            CommandBarBorder.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (index == 3)
            {
                RefreshProblemsTabContent();
                return;
            }
            CrashDetectiveCard.Visibility = Visibility.Collapsed;

            string path = index switch
            {
                1 => _manager.BepInExLogPath,
                2 => _manager.LastSyncLogPath,
                _ => _manager.ServerLogPath
            };
            _logReader.SwitchSource(path);
            RebuildVisibleLogs(scrollToEnd: TglAutoScroll.IsChecked == true, fullReset: true);
        }

        private void RefreshProblemsCounter()
        {
            var problems = _manager.CollectAllProblems();
            TabLogProblems.Content = $"Проблемы и ошибки ({problems.Count})";
            if (_activeLogSourceIndex == 3)
            {
                PopulateProblemsView(problems);
            }
        }

        private void RefreshProblemsTabContent()
        {
            var problems = _manager.CollectAllProblems();
            TabLogProblems.Content = $"Проблемы и ошибки ({problems.Count})";
            PopulateProblemsView(problems);
        }

        private void PopulateProblemsView(List<LogLineItem> problems)
        {
            string query = (TxtLogSearch.Text ?? "").Trim();
            _visibleLogs.Clear();
            foreach (var p in problems)
            {
                if (query.Length > 0 && !p.Text.Contains(query, StringComparison.OrdinalIgnoreCase))
                    continue;
                _visibleLogs.Add(p);
            }
            TxtLogEmptyHint.Text = _visibleLogs.Count == 0
                ? "Ошибок и критических предупреждений нет"
                : "";
            TxtLogEmptyHint.Visibility = _visibleLogs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // C# Детектив падений (скрыт при 0 реальных проблем)
            if (problems.Count == 0)
            {
                CrashDetectiveCard.Visibility = Visibility.Collapsed;
            }
            else
            {
                try
                {
                    var summary = CrashDetectiveService.AnalyzeServerLogs(_manager.ToolsRoot);
                    var top = summary.Cards.FirstOrDefault(c => c.IsActionable);
                    if (top == null)
                    {
                        CrashDetectiveCard.Visibility = Visibility.Collapsed;
                    }
                    else
                    {
                        TxtCrashTitle.Text = top.TitleRu;
                        TxtCrashSuspect.Text = !string.IsNullOrWhiteSpace(top.SuspectModName)
                            ? $"Виновник: {top.SuspectModName}"
                            : (!string.IsNullOrWhiteSpace(top.SuspectDll) ? $"DLL: {top.SuspectDll}" : top.Category);
                        TxtCrashExplanation.Text = top.PlainExplanationRu;
                        PanelCrashSteps.Children.Clear();
                        for (int i = 0; i < top.ActionStepsRu.Length; i++)
                        {
                            PanelCrashSteps.Children.Add(new TextBlock
                            {
                                Text = $"{i + 1}. {top.ActionStepsRu[i]}",
                                FontSize = 11.5,
                                Foreground = (Brush)FindResource("TextSecondaryBrush"),
                                TextWrapping = TextWrapping.Wrap,
                                Margin = new Thickness(0, 1.5, 0, 0)
                            });
                        }
                        CrashDetectiveCard.Visibility = Visibility.Visible;
                    }
                }
                catch
                {
                    CrashDetectiveCard.Visibility = Visibility.Collapsed;
                }
            }
        }

        private void OpenLogSearch()
        {
            PanelLogSearch.Visibility = Visibility.Visible;
            TxtLogSearch.Focus();
            TxtLogSearch.SelectAll();
        }

        private void BtnToggleLogSearch_Click(object sender, RoutedEventArgs e)
        {
            if (PanelLogSearch.Visibility == Visibility.Visible)
            {
                if (string.IsNullOrEmpty(TxtLogSearch.Text)) PanelLogSearch.Visibility = Visibility.Collapsed;
                else { TxtLogSearch.Focus(); TxtLogSearch.SelectAll(); }
            }
            else OpenLogSearch();
        }

        private void BtnClearLogSearch_Click(object sender, RoutedEventArgs e)
        {
            TxtLogSearch.Text = "";
            PanelLogSearch.Visibility = Visibility.Collapsed;
            if (_activeLogSourceIndex == 3) RefreshProblemsTabContent();
            else RebuildVisibleLogs(scrollToEnd: TglAutoScroll.IsChecked == true, fullReset: true);
        }

        private void TxtLogSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded) return;
            TxtLogSearchPlaceholder.Visibility = string.IsNullOrEmpty(TxtLogSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
            BtnToggleLogSearch.Foreground = string.IsNullOrEmpty(TxtLogSearch.Text)
                ? (Brush)FindResource("TextSecondaryBrush")
                : (Brush)FindResource("AccentGoldHoverBrush");

            if (_activeLogSourceIndex == 3) RefreshProblemsTabContent();
            else RebuildVisibleLogs(scrollToEnd: false, fullReset: true);
        }

        private void TxtLogSearch_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { e.Handled = true; BtnClearLogSearch_Click(sender, e); }
        }

        private void BtnLogLevelFilter_Click(object sender, RoutedEventArgs e) => PopupLogLevel.IsOpen = !PopupLogLevel.IsOpen;

        private void LogLevelOption_Click(object sender, RoutedEventArgs e)
        {
            PopupLogLevel.IsOpen = false;
            if (sender is not Button { Tag: string raw } || !int.TryParse(raw, out int mode)) return;
            _activeLogLevelMode = mode;

            if (mode == 0)
            {
                TxtLevelFilterBadge.Visibility = Visibility.Collapsed;
                PathLevelFilterIcon.Stroke = (Brush)FindResource("TextSecondaryBrush");
            }
            else if (mode == 1)
            {
                TxtLevelFilterBadge.Text = "Предупр.";
                TxtLevelFilterBadge.Foreground = (Brush)FindResource("WarnAmberTextBrush");
                TxtLevelFilterBadge.Visibility = Visibility.Visible;
                PathLevelFilterIcon.Stroke = (Brush)FindResource("WarnAmberBrush");
            }
            else
            {
                TxtLevelFilterBadge.Text = "Ошибки";
                TxtLevelFilterBadge.Foreground = (Brush)FindResource("DangerRedTextBrush");
                TxtLevelFilterBadge.Visibility = Visibility.Visible;
                PathLevelFilterIcon.Stroke = (Brush)FindResource("DangerRedBrush");
            }

            if (_activeLogSourceIndex == 3) RefreshProblemsTabContent();
            else RebuildVisibleLogs(scrollToEnd: false, fullReset: true);
        }

        private void TglAutoScroll_Click(object sender, RoutedEventArgs e)
        {
            if (TglAutoScroll.IsChecked == true && _visibleLogs.Count > 0)
                LstLogs.ScrollIntoView(_visibleLogs[^1]);
        }

        private void ChkShowUnityTechLog_Click(object sender, RoutedEventArgs e)
        {
            RebuildVisibleLogs(scrollToEnd: false, fullReset: true);
        }

        private void RebuildVisibleLogs(bool scrollToEnd, bool fullReset)
        {
            if (_activeLogSourceIndex == 3)
            {
                RefreshProblemsTabContent();
                return;
            }

            string query = (TxtLogSearch.Text ?? "").Trim();
            bool hideTechNoise = _activeLogSourceIndex == 0 && ChkShowUnityTechLog.IsChecked != true;
            _visibleLogs.Clear();
            foreach (var item in _logReader.AllLines)
            {
                if (hideTechNoise && item.IsTechnicalNoise) continue;
                bool lvlOk = _activeLogLevelMode switch
                {
                    1 => item.Level is "Error" or "Warning",
                    2 => item.Level == "Error",
                    _ => true
                };
                if (!lvlOk) continue;
                if (query.Length > 0 && !item.Text.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                _visibleLogs.Add(item);
            }

            TxtLogEmptyHint.Text = "Событий пока нет: запустите сервер для просмотра журнала";
            TxtLogEmptyHint.Visibility = _visibleLogs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (scrollToEnd && _visibleLogs.Count > 0)
                LstLogs.ScrollIntoView(_visibleLogs[^1]);
        }

        private void BtnClearLogView_Click(object sender, RoutedEventArgs e)
        {
            _logReader.ClearView();
            _visibleLogs.Clear();
            TxtLogEmptyHint.Visibility = Visibility.Visible;
        }

        private void BtnOpenLogFile_Click(object sender, RoutedEventArgs e)
        {
            string path = _activeLogSourceIndex switch
            {
                1 => _manager.BepInExLogPath,
                2 => _manager.LastSyncLogPath,
                _ => _manager.ServerLogPath
            };
            if (File.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            else ShowToast("Файл журнала ещё не создан.", ToastRed);
        }

        private void LstLogs_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.C && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true;
                CopySelectedLogs();
            }
        }

        private void MenuCopySelectedLogs_Click(object sender, RoutedEventArgs e) => CopySelectedLogs();

        private void MenuCopyAllLogs_Click(object sender, RoutedEventArgs e)
        {
            if (_visibleLogs.Count == 0) return;
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, _visibleLogs.Select(x => x.Text)));
                ShowToast("Видимый журнал скопирован.", ToastGreen);
            }
            catch { }
        }

        private void CopySelectedLogs()
        {
            var lines = LstLogs.SelectedItems.OfType<LogLineItem>().Select(x => x.Text).ToList();
            if (lines.Count == 0) return;
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, lines));
                ShowToast($"Скопировано строк: {lines.Count}", ToastGreen);
            }
            catch { }
        }

        private void TxtCommandInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            string txt = TxtCommandInput.Text ?? "";
            TxtCommandPlaceholder.Visibility = string.IsNullOrEmpty(txt) ? Visibility.Visible : Visibility.Collapsed;

            if (txt.StartsWith('/'))
            {
                string filter = txt[1..].Trim();
                var matches = AllSlashCommands
                    .Where(c => string.IsNullOrEmpty(filter) || c.Command.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matches.Count > 0)
                {
                    LstSlashCommands.ItemsSource = matches;
                    LstSlashCommands.SelectedIndex = 0;
                    PopupSlashCommands.IsOpen = true;
                }
                else PopupSlashCommands.IsOpen = false;
            }
            else PopupSlashCommands.IsOpen = false;
        }

        private void LstSlashCommands_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (LstSlashCommands.SelectedItem is SlashCommandSuggestion sug) ApplySlashSuggestion(sug);
        }

        private void ApplySlashSuggestion(SlashCommandSuggestion sug)
        {
            PopupSlashCommands.IsOpen = false;
            TxtCommandInput.Text = sug.Command == "skiptime" ? "skiptime 600" : sug.Command;
            TxtCommandInput.Focus();
            TxtCommandInput.CaretIndex = TxtCommandInput.Text.Length;
        }

        private async void BtnSendCommand_Click(object sender, RoutedEventArgs e) => await SendConsoleCommandAsync(TxtCommandInput.Text);

        private async void QuickCommandChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: string cmd }) await SendConsoleCommandAsync(cmd);
        }

        private async void TxtCommandInput_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (PopupSlashCommands.IsOpen)
            {
                if (e.Key == Key.Escape) { e.Handled = true; PopupSlashCommands.IsOpen = false; return; }
                if (e.Key == Key.Down && LstSlashCommands.Items.Count > 0)
                {
                    e.Handled = true;
                    LstSlashCommands.SelectedIndex = (LstSlashCommands.SelectedIndex + 1) % LstSlashCommands.Items.Count;
                    return;
                }
                if (e.Key == Key.Up && LstSlashCommands.Items.Count > 0)
                {
                    e.Handled = true;
                    int next = LstSlashCommands.SelectedIndex - 1;
                    LstSlashCommands.SelectedIndex = next < 0 ? LstSlashCommands.Items.Count - 1 : next;
                    return;
                }
                if ((e.Key == Key.Tab || e.Key == Key.Enter) && LstSlashCommands.SelectedItem is SlashCommandSuggestion sug)
                {
                    e.Handled = true;
                    if (e.Key == Key.Tab || sug.Command == "skiptime") ApplySlashSuggestion(sug);
                    else { PopupSlashCommands.IsOpen = false; await SendConsoleCommandAsync(sug.Command); }
                    return;
                }
            }

            if (e.Key == Key.Enter) { e.Handled = true; await SendConsoleCommandAsync(TxtCommandInput.Text); }
            else if (e.Key == Key.Up && _cmdHistory.Count > 0)
            {
                e.Handled = true;
                _cmdHistoryIdx = _cmdHistoryIdx < 0 ? _cmdHistory.Count - 1 : Math.Max(0, _cmdHistoryIdx - 1);
                TxtCommandInput.Text = _cmdHistory[_cmdHistoryIdx];
                TxtCommandInput.CaretIndex = TxtCommandInput.Text.Length;
            }
            else if (e.Key == Key.Down && _cmdHistory.Count > 0)
            {
                e.Handled = true;
                if (_cmdHistoryIdx >= 0 && _cmdHistoryIdx < _cmdHistory.Count - 1)
                {
                    _cmdHistoryIdx++;
                    TxtCommandInput.Text = _cmdHistory[_cmdHistoryIdx];
                }
                else { _cmdHistoryIdx = -1; TxtCommandInput.Text = ""; }
                TxtCommandInput.CaretIndex = TxtCommandInput.Text.Length;
            }
        }

        private async Task SendConsoleCommandAsync(string? rawCmd)
        {
            string cmd = (rawCmd ?? "").Trim().TrimStart('/');
            if (string.IsNullOrEmpty(cmd)) return;

            PopupSlashCommands.IsOpen = false;
            if (_cmdHistory.Count == 0 || !string.Equals(_cmdHistory[^1], cmd, StringComparison.Ordinal))
                _cmdHistory.Add(cmd);
            _cmdHistoryIdx = -1;
            TxtCommandInput.Text = "";

            var resp = await _manager.Bridge.SendCommandAsync(cmd);
            if (resp.Ok)
            {
                AppendBridgeOutput(cmd, resp.Output, isError: false);
                ShowToast($"Команда \"{cmd}\" выполнена.", ToastGreen);
            }
            else
            {
                var errs = new List<string>(resp.Output);
                if (!string.IsNullOrEmpty(resp.Error)) errs.Add(resp.Error);
                AppendBridgeOutput(cmd, errs, isError: true);
                ShowToast($"Ошибка команды \"{cmd}\": {resp.Error}", ToastRed);
            }
        }

        private void AppendBridgeOutput(string cmd, List<string> lines, bool isError)
        {
            string stamp = DateTime.Now.ToString("HH:mm:ss");
            _logReader.AppendConsoleEntry($"[{stamp}] > {cmd}", isError: false);
            foreach (string ln in lines)
                _logReader.AppendConsoleEntry($"[{stamp}]   {ln}", isError: isError);
            RebuildVisibleLogs(scrollToEnd: TglAutoScroll.IsChecked == true, fullReset: false);
        }

        // =========================================================================
        // РАЗДЕЛ 2: ИГРОКИ (2 вкладки: Журнал подключений + Списки доступа)
        // =========================================================================
        private async void PlayersMainTab_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized) return;
            bool journal = TabPlayersJournal.IsChecked == true;
            bool access = TabPlayersAccess.IsChecked == true;
            bool rescue = TabPlayersRescue.IsChecked == true;

            PanelPlayersJournal.Visibility = journal ? Visibility.Visible : Visibility.Collapsed;
            PanelPlayersAccess.Visibility = access ? Visibility.Visible : Visibility.Collapsed;
            PanelPlayersRescue.Visibility = rescue ? Visibility.Visible : Visibility.Collapsed;

            if (journal) RefreshPlayersJournal();
            else if (access) RefreshAccessLists();
            else if (rescue) await RefreshRescueCardsAsync();
        }

        private void RefreshPlayersJournal()
        {
            _lastPlayersRefreshUtc = DateTime.UtcNow;
            var entries = _manager.LoadUnifiedPlayers(_lastBridgeStatus, _lastPeerRadar);
            GridPlayersJournal.ItemsSource = entries;
            TxtEmptyJournalGrid.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            _recentPickerItems = _manager.LoadRecentPlayers()
                .Where(r => !string.IsNullOrWhiteSpace(r.SteamId))
                .ToList();
            CmbRecentPlayersPicker.ItemsSource = _recentPickerItems;
        }

        private async Task RefreshRescueCardsAsync()
        {
            List<BridgeRescueCard> cards;
            if (_manager.RefreshProcessSnapshot().IsRunning && _lastBridgeStatus?.Ok == true)
            {
                var resp = await _manager.Bridge.GetRescueCardsAsync();
                cards = resp.Ok && resp.Cards.Count > 0 ? resp.Cards : _manager.LoadRescueCardsFromDisk();
            }
            else
            {
                cards = _manager.LoadRescueCardsFromDisk();
            }

            GridRescueCards.ItemsSource = cards;
            TxtEmptyRescueGrid.Visibility = cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void BtnRefreshRecentPlayers_Click(object sender, RoutedEventArgs e)
        {
            RefreshPlayersJournal();
            RefreshAccessLists();
            await RefreshRescueCardsAsync();
            ShowToast("Список игроков и карточки спасения обновлены.");
        }

        private void BtnCopyJournalSteamId_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: PlayerJournalEntry p } || !p.HasSteamId) return;
            try { Clipboard.SetText(p.SteamId); } catch { }
            ShowToast($"SteamID64 {p.SteamId} скопирован.", ToastGreen);
        }

        private async void BtnInspectorKick_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: BridgePlayerInfo p }) return;
            string target = !string.IsNullOrEmpty(p.HostName) ? p.HostName : p.Name;
            await KickWithConfirmAsync(p.Name, target);
        }

        private async void BtnJournalKick_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: PlayerJournalEntry p }) return;
            string target = p.HasSteamId ? p.SteamId : p.Name;
            await KickWithConfirmAsync(p.Name, target);
        }

        private async Task KickWithConfirmAsync(string displayName, string target)
        {
            var dlg = new ConfirmDialog("Отключить игрока", $"Кикнуть игрока {displayName} ({target}) с сервера?", "Кикнуть", isDanger: true) { Owner = this };
            if (dlg.ShowDialog() != true || dlg.Choice != ConfirmChoice.Primary) return;

            var res = await _manager.Bridge.ModerationAsync("kick", target);
            ShowToast(res.Ok ? $"Игрок {displayName} отключён." : $"Ошибка: {res.Error}", res.Ok ? ToastGreen : ToastRed);
        }

        private async void BtnJournalBan_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: PlayerJournalEntry p } || !p.HasSteamId) return;
            var dlg = new ConfirmDialog("Добавить в чёрный список", $"Забанить игрока {p.Name} ({p.SteamId})?", "Забанить", isDanger: true) { Owner = this };
            if (dlg.ShowDialog() != true || dlg.Choice != ConfirmChoice.Primary) return;

            var list = _manager.ReadAccessList("bannedlist.txt");
            list.Add(p.SteamId);
            await _manager.SaveAccessListAsync("bannedlist.txt", list);
            if (p.IsOnline) await _manager.Bridge.ModerationAsync("ban", p.SteamId);

            RefreshPlayersJournal();
            RefreshAccessLists();
            ShowToast($"{p.Name} добавлен в чёрный список.", ToastGreen);
        }

        private async void BtnJournalAdmin_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: PlayerJournalEntry p } || !p.HasSteamId) return;
            var list = _manager.ReadAccessList("adminlist.txt");
            list.Add(p.SteamId);
            await _manager.SaveAccessListAsync("adminlist.txt", list);
            RefreshPlayersJournal();
            RefreshAccessLists();
            ShowToast($"{p.Name} назначен администратором.", ToastGreen);
        }

        private async void BtnJournalWhitelist_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: PlayerJournalEntry p } || !p.HasSteamId) return;
            var list = _manager.ReadAccessList("permittedlist.txt");
            list.Add(p.SteamId);
            await _manager.SaveAccessListAsync("permittedlist.txt", list);
            RefreshPlayersJournal();
            RefreshAccessLists();
            ShowToast($"{p.Name} добавлен в белый список.", ToastGreen);
        }

        private void AccessListTab_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized) return;
            _activeAccessFile = TabAccessBanned.IsChecked == true ? "bannedlist.txt"
                              : TabAccessPermitted.IsChecked == true ? "permittedlist.txt"
                              : "adminlist.txt";

            TxtAccessFileLabel.Text = _activeAccessFile;
            UpdateAccessListDescription();
            RefreshAccessLists();
        }

        private void UpdateAccessListDescription()
        {
            if (_activeAccessFile == "permittedlist.txt")
            {
                BannerAccessDescription.Background = PillAmberBg;
                BannerAccessDescription.BorderBrush = PillAmberBorder;
                TxtAccessDescription.Foreground = PillAmberFg;
                TxtAccessDescription.Text = "Внимание: если Белый список не пуст, доступ на сервер блокируется всем остальным игрокам, которых нет в этом списке.";
            }
            else if (_activeAccessFile == "bannedlist.txt")
            {
                BannerAccessDescription.Background = PillStoppedBg;
                BannerAccessDescription.BorderBrush = PillStoppedBorder;
                TxtAccessDescription.Foreground = (Brush)FindResource("TextSecondaryBrush");
                TxtAccessDescription.Text = "Чёрный список: игроки с этими SteamID64 не смогут подключиться к серверу.";
            }
            else
            {
                BannerAccessDescription.Background = PillStoppedBg;
                BannerAccessDescription.BorderBrush = PillStoppedBorder;
                TxtAccessDescription.Foreground = (Brush)FindResource("TextSecondaryBrush");
                TxtAccessDescription.Text = "Администраторы могут выполнять консольные команды, кикать и банить игроков прямо из игры.";
            }
        }

        private void RefreshAccessLists()
        {
            var admins = _manager.ReadAccessList("adminlist.txt");
            var banned = _manager.ReadAccessList("bannedlist.txt");
            var permitted = _manager.ReadAccessList("permittedlist.txt");

            TabAccessAdmins.Content = $"Администраторы ({admins.Count})";
            TabAccessBanned.Content = $"Чёрный список ({banned.Count})";
            TabAccessPermitted.Content = $"Белый список ({permitted.Count})";

            var current = _activeAccessFile switch
            {
                "bannedlist.txt" => banned,
                "permittedlist.txt" => permitted,
                _ => admins
            };

            LstActiveAccess.ItemsSource = current;
            TxtAccessEmptyHint.Visibility = current.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CmbRecentPlayersPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Ничего не перезаписываем автоматически в поле ввода, добавление идёт кнопкой
        }

        private async void BtnAddSelectedRecentToAccess_Click(object sender, RoutedEventArgs e)
        {
            if (CmbRecentPlayersPicker.SelectedItem is not RecentPlayerEntry entry || string.IsNullOrWhiteSpace(entry.SteamId))
            {
                ShowToast("Выберите игрока с известным SteamID64.", ToastRed);
                return;
            }
            await AddAccessIdValueAsync(entry.SteamId);
        }

        private void TxtAddAccessId_TextChanged(object sender, TextChangedEventArgs e) =>
            TxtAddAccessPlaceholder.Visibility = string.IsNullOrEmpty(TxtAddAccessId.Text) ? Visibility.Visible : Visibility.Collapsed;

        private async void TxtAddAccessId_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { e.Handled = true; await AddAccessIdValueAsync(TxtAddAccessId.Text); }
        }

        private async void BtnAddAccessId_Click(object sender, RoutedEventArgs e) => await AddAccessIdValueAsync(TxtAddAccessId.Text);

        private async Task AddAccessIdValueAsync(string? rawId)
        {
            string id = (rawId ?? "").Trim();
            if (string.IsNullOrEmpty(id)) return;

            var list = _manager.ReadAccessList(_activeAccessFile);
            list.Add(id);
            await _manager.SaveAccessListAsync(_activeAccessFile, list);
            if (_activeAccessFile == "bannedlist.txt")
                await _manager.Bridge.ModerationAsync("ban", id);

            TxtAddAccessId.Text = "";
            RefreshAccessLists();
            RefreshPlayersJournal();
            ShowToast($"ID {id} добавлен в {_activeAccessFile}.", ToastGreen);
        }

        private async void BtnRemoveAccessId_Click(object sender, RoutedEventArgs e)
        {
            if (LstActiveAccess.SelectedItem is not string id) return;
            var list = _manager.ReadAccessList(_activeAccessFile);
            list.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            await _manager.SaveAccessListAsync(_activeAccessFile, list);
            if (_activeAccessFile == "bannedlist.txt")
                await _manager.Bridge.ModerationAsync("unban", id);

            RefreshAccessLists();
            RefreshPlayersJournal();
            ShowToast($"ID {id} удалён из {_activeAccessFile}.", ToastGreen);
        }

        // =========================================================================
        // РАЗДЕЛ 3: МОДЫ + АВТОСИНК + РЕДАКТОР .CFG
        // =========================================================================
        private void RefreshModsTab()
        {
            var rep = _manager.LoadModSyncReport();
            if (rep == null) return;

            _allModsCache.Clear();
            foreach (var m in rep.Mods)
            {
                if (m.IsInternalBridge || string.Equals(m.PackageId, "_ValheimPanelBridge", StringComparison.OrdinalIgnoreCase))
                    continue;
                _allModsCache.Add(m);
            }

            int allCount = _allModsCache.Count;
            int serverCount = _allModsCache.Count(m => m.IsInstalledOnServer);
            int clientCount = _allModsCache.Count(m => m.IsClientOnly);
            int issueCount = _allModsCache.Count(m => m.HasIssue);

            TabModsAll.Content = $"Все ({allCount})";
            TabModsServer.Content = $"На сервере ({serverCount})";
            TabModsClient.Content = $"Только для клиента ({clientCount})";
            TabModsWarn.Content = $"Проблемы ({issueCount})";

            TxtModsTimestamp.Text = $"Последняя синхронизация: {rep.TimestampLocal}";
            ChkAutoSyncGale.IsChecked = _manager.Config.AutoSyncGale;

            ApplyModsFilter();
        }

        private void ModsFilter_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized) return;
            _activeModsFilter = TabModsServer.IsChecked == true ? "Server"
                              : TabModsClient.IsChecked == true ? "Client"
                              : TabModsWarn.IsChecked == true ? "Issues"
                              : "All";
            ApplyModsFilter();
        }

        private void ApplyModsFilter()
        {
            List<ModSyncItem> filtered = _activeModsFilter switch
            {
                "Server" => _allModsCache.Where(m => m.IsInstalledOnServer).ToList(),
                "Client" => _allModsCache.Where(m => m.IsClientOnly).ToList(),
                "Issues" => _allModsCache.Where(m => m.HasIssue).ToList(),
                _ => _allModsCache.ToList()
            };

            GridMods.ItemsSource = filtered;
            TxtEmptyModsGrid.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void BtnSyncModsNow_Click(object sender, RoutedEventArgs e) => await RunManualSyncModsAsync();

        private async Task RunManualSyncModsAsync()
        {
            BtnSyncModsNow.IsEnabled = false;
            try
            {
                var (ok, output) = await _manager.SyncModsNowAsync();
                RefreshModsTab();
                if (_activeLogSourceIndex == 2) SwitchLogSourceByIndex(2);
                RefreshProblemsCounter();
                RunDiagnosticsCheck();
                ShowToast(ok ? "Синхронизация модов с Gale завершена." : "Ошибка синхронизации: " + output, ok ? ToastGreen : ToastRed);
            }
            finally
            {
                BtnSyncModsNow.IsEnabled = !_manager.RefreshProcessSnapshot().IsRunning;
            }
        }

        private void ChkAutoSyncGale_Click(object sender, RoutedEventArgs e)
        {
            _manager.Config.AutoSyncGale = ChkAutoSyncGale.IsChecked == true;
            _manager.SaveConfig(_manager.Config);
            ShowToast(_manager.Config.AutoSyncGale
                ? "Автосинхронизация с Gale включена."
                : "Автосинхронизация с Gale отключена.", ToastGold);
        }

        private void BtnOpenModConfigEditor_Click(object sender, RoutedEventArgs e) => OpenModConfigEditor(null);

        private void BtnEditSingleModCfg_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: ModSyncItem item } && !string.IsNullOrWhiteSpace(item.ConfigFileName))
                OpenModConfigEditor(item.ConfigFileName);
        }

        private void OpenModConfigEditor(string? initialFileName)
        {
            var win = new ModConfigEditorWindow(_manager.ServerConfigDir, initialFileName) { Owner = this };
            win.ShowDialog();
            if (win.AnySaved)
            {
                ShowToast("Настройки модов сохранены. Они применятся при следующем запуске сервера.", ToastGreen);
            }
        }

        private void BtnOpenServerBepDir_Click(object sender, RoutedEventArgs e) => OpenFolderSafe(_manager.ServerBepInExDir);

        // =========================================================================
        // РАЗДЕЛ 4: БЭКАПЫ МИРА
        // =========================================================================
        private void RefreshBackupsTab()
        {
            var backups = _manager.LoadBackups();
            GridBackups.ItemsSource = backups;
            TxtEmptyBackupsGrid.Visibility = backups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            TxtLastBackupInfo.Text = ServerManager.FormatLastBackupLabel(backups);

            TxtBackupInterval.Text = _manager.Config.BackupIntervalMinutes.ToString();
            TxtBackupMaxKeep.Text = _manager.Config.BackupMaxKeep.ToString();
            ChkBackupOnStart.IsChecked = _manager.Config.BackupOnStart;
            ChkBackupOnStop.IsChecked = _manager.Config.BackupOnStop;
        }

        private async void BtnQuickBackup_Click(object sender, RoutedEventArgs e)
        {
            BtnInspectorBackup.IsEnabled = false;
            BtnCollapsedBackup.IsEnabled = false;
            try
            {
                ShowToast("Создание резервной копии мира...", ToastGold);
                var (ok, output) = await _manager.RunBackupScriptAsync("Backup", tag: "manual", skipLiveSave: false);
                RefreshBackupsTab();
                if (ok && !_selfTestMode)
                {
                    var latest = _manager.LoadBackups().FirstOrDefault();
                    double sizeMb = latest != null ? latest.SizeBytes / (1024.0 * 1024.0) : 0;
                    _notifier.NotifyBackupCreated(_manager.Config.WorldName, latest?.FileName ?? "manual.zip", sizeMb);
                }
                ShowToast(ok ? "Резервная копия мира создана." : "Ошибка бэкапа: " + output, ok ? ToastGreen : ToastRed);
            }
            finally
            {
                BtnInspectorBackup.IsEnabled = true;
                BtnCollapsedBackup.IsEnabled = true;
            }
        }

        private async void BtnRestoreBackupRow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: BackupEntry selected }) return;
            if (_manager.RefreshProcessSnapshot().IsRunning)
            {
                ShowToast("Восстановление заблокировано: сначала остановите сервер.", ToastRed);
                return;
            }

            var dlg1 = new ConfirmDialog(
                "Восстановление мира (шаг 1 из 2)",
                $"Откатить мир \"{selected.WorldName}\" к архиву:\n{selected.FileName}\n\nТекущее состояние предварительно сохранится в страховочный архив.",
                "Продолжить",
                isDanger: true) { Owner = this };
            if (dlg1.ShowDialog() != true || dlg1.Choice != ConfirmChoice.Primary) return;

            var dlg2 = new ConfirmDialog(
                "Подтвердите перезапись мира (шаг 2 из 2)",
                $"Файлы мира \"{selected.WorldName}\" будут заменены содержимым {selected.FileName}. Выполнить восстановление?",
                "Восстановить мир",
                isDanger: true) { Owner = this };
            if (dlg2.ShowDialog() != true || dlg2.Choice != ConfirmChoice.Primary) return;

            ShowToast($"Восстановление мира из {selected.FileName}...", ToastGold);
            var (ok, output) = await _manager.RunBackupScriptAsync("Restore", backupFile: selected.FullPath);
            RefreshBackupsTab();
            RunDiagnosticsCheck();
            ShowToast(ok ? $"Мир \"{selected.WorldName}\" восстановлен." : "Ошибка восстановления: " + output, ok ? ToastGreen : ToastRed);
        }

        private async void BtnDeleteBackupRow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: BackupEntry selected }) return;
            string extra = selected.IsPinned
                ? "\n\nВнимание: этот архив ЗАКРЕПЛЁН и защищён от автоудаления ротацией."
                : "";
            var dlg = new ConfirmDialog("Удаление архива", $"Удалить архив резервной копии?\n{selected.FileName}{extra}", "Удалить", isDanger: true) { Owner = this };
            if (dlg.ShowDialog() != true || dlg.Choice != ConfirmChoice.Primary) return;

            try
            {
                File.Delete(selected.FullPath);
                if (selected.IsPinned)
                    await _manager.RunBackupPinAsync(unpinArchive: selected.FileName);
                RefreshBackupsTab();
                ShowToast($"Архив {selected.FileName} удалён.", ToastGreen);
            }
            catch (Exception ex)
            {
                ShowToast("Не удалось удалить архив: " + ex.Message, ToastRed);
            }
        }

        private async void BtnTogglePinBackupRow_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: BackupEntry selected }) return;
            var res = selected.IsPinned
                ? await _manager.RunBackupPinAsync(unpinArchive: selected.FileName)
                : await _manager.RunBackupPinAsync(pinArchive: selected.FileName, reason: "Manual");
            RefreshBackupsTab();
            ShowToast(res.Ok
                ? (selected.IsPinned ? $"Архив {selected.FileName} откреплён." : $"Архив {selected.FileName} закреплён от ротации.")
                : "Ошибка изменения закрепления: " + res.Output, res.Ok ? ToastGreen : ToastRed);
        }

        private void BtnOpenModDiff_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var win = new ModDiffWindow(_manager.ToolsRoot, _manager.ServerBepInExDir, _manager.Config.GaleProfileDir)
                {
                    Owner = this
                };
                win.ShowDialog();
            }
            catch (Exception ex)
            {
                ShowToast("Не удалось открыть сравнение модов: " + ex.Message, ToastRed);
            }
        }

        private async void BtnPrefabGuardDetails_Click(object sender, RoutedEventArgs e)
        {
            var audit = await _manager.Bridge.GetPrefabAuditAsync();
            var sb = new StringBuilder();
            if (!audit.Ok)
            {
                sb.AppendLine("Не удалось получить детали от моста: " + (audit.Error ?? "неизвестная ошибка"));
            }
            else
            {
                sb.AppendLine($"Статус замка: {audit.GuardStatus}");
                sb.AppendLine($"Мир: {audit.WorldName} | Префабов сейчас: {audit.TotalPrefabs} / эталон: {audit.BaselinePrefabs}");
                sb.AppendLine($"Пропало префабов: {audit.MissingPrefabsCount} | Пропало плагинов: {audit.MissingPluginsCount}");
                if (audit.MissingPlugins.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("Пропавшие плагины:");
                    foreach (var pl in audit.MissingPlugins.Take(10))
                        sb.AppendLine($"- {pl.Name} ({pl.Guid} v{pl.Version})");
                }
                if (audit.MissingPrefabSamples.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("Примеры пропавших префабов:");
                    sb.AppendLine(string.Join(", ", audit.MissingPrefabSamples.Take(15)));
                }
                if (!string.IsNullOrWhiteSpace(audit.LockFilePath))
                {
                    sb.AppendLine();
                    sb.AppendLine($"Эталон: {audit.LockFilePath}");
                }
            }

            var dlg = new ConfirmDialog("Детали Prefab Wipe Guard", sb.ToString().Trim(), "Понятно", isDanger: false, secondaryText: null, cancelText: "Закрыть")
            {
                Owner = this
            };
            dlg.ShowDialog();
        }

        private async void BtnPrefabGuardAccept_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new ConfirmDialog(
                "Подтверждение нового эталона префабов",
                "Внимание: используйте это действие ТОЛЬКО если вы намеренно удалили мод!\n\nПосле подтверждения автосохранение мира разблокируется, а пропавшие объекты/постройки удалённого мода могут исчезнуть из мира навсегда.",
                "Да, подтвердить новый эталон",
                isDanger: true,
                cancelText: "Отмена")
            {
                Owner = this
            };
            if (dlg.ShowDialog() != true || dlg.Choice != ConfirmChoice.Primary) return;

            var res = await _manager.Bridge.AcceptPrefabBaselineAsync();
            if (res.Ok)
            {
                PrefabGuardBanner.Visibility = Visibility.Collapsed;
                _prefabGuardAutoPinnedThisSession = false;
                ShowToast("Новый эталон префабов подтверждён. Автосохранение разблокировано.", ToastGreen);
            }
            else
            {
                ShowToast("Не удалось подтвердить эталон: " + (res.Error ?? "ошибка моста"), ToastRed);
            }
        }

        private void BtnOpenBackupsDir_Click(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(_manager.BackupsDir);
            OpenFolderSafe(_manager.BackupsDir);
        }

        private void BtnSaveBackupSettings_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(TxtBackupInterval.Text.Trim(), out int interval) || interval < 0 || interval > 10080)
            {
                ShowToast("Интервал автобэкапа должен быть от 0 до 10080 минут.", ToastRed);
                return;
            }
            if (!int.TryParse(TxtBackupMaxKeep.Text.Trim(), out int maxKeep) || maxKeep < 1 || maxKeep > 500)
            {
                ShowToast("Максимум архивов должен быть от 1 до 500.", ToastRed);
                return;
            }

            _manager.Config.BackupIntervalMinutes = interval;
            _manager.Config.BackupMaxKeep = maxKeep;
            _manager.Config.BackupOnStart = ChkBackupOnStart.IsChecked == true;
            _manager.Config.BackupOnStop = ChkBackupOnStop.IsChecked == true;
            _manager.SaveConfig(_manager.Config);
            _lastAutoBackupUtc = DateTime.UtcNow;
            ShowToast("Настройки автобэкапа сохранены.", ToastGreen);
        }

        // =========================================================================
        // РАЗДЕЛ 5: НАСТРОЙКИ (3 подраздела)
        // =========================================================================
        private void SettingsTab_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsInitialized) return;
            PanelSettingsGeneral.Visibility = TabSettingsGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelSettingsPerf.Visibility = TabSettingsPerf.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PanelSettingsWorld.Visibility = TabSettingsWorld.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ApplyConfigToUi()
        {
            var c = _manager.Config;
            TxtSidebarServerName.Text = c.ServerName;
            TxtWorldTitle.Text = c.WorldName;

            // Основные
            TxtCfgServerName.Text = c.ServerName;
            var worlds = _manager.DiscoverLocalWorlds();
            if (!string.IsNullOrWhiteSpace(c.WorldName) && !worlds.Contains(c.WorldName, StringComparer.OrdinalIgnoreCase))
                worlds.Insert(0, c.WorldName);
            CmbCfgWorldName.ItemsSource = worlds;
            CmbCfgWorldName.Text = c.WorldName;

            TxtCfgPort.Text = c.Port.ToString();
            TxtCfgPortHint.Text = $"Диапазон UDP {c.Port}-{c.Port + 2}";
            PwdCfgPassword.Password = c.Password;
            TxtCfgPasswordPlain.Text = c.Password;
            UpdatePasswordValidationHint();

            CmbCfgPublic.SelectedIndex = c.Public == 1 ? 1 : 0;
            ChkCfgAutoRestart.IsChecked = c.AutoRestart;
            TxtCfgServerDir.Text = c.ServerDir;

            ReloadGaleProfilesDropdown(c.GaleProfileDir);
            RefreshPathsIndicators();

            // Производительность
            SelectComboByTag(CmbCpuMode, string.IsNullOrWhiteSpace(c.CpuThreadMode) ? "auto" : c.CpuThreadMode);
            int sliderThreads = c.CpuThreads >= 2 ? Math.Clamp(c.CpuThreads, 2, Math.Max(2, Environment.ProcessorCount)) : Math.Max(2, Environment.ProcessorCount - 2);
            SldCpuThreads.Value = sliderThreads;
            TxtCpuSliderValue.Text = $"{sliderThreads} потоков";
            PanelCustomCpuSlider.Visibility = string.Equals(c.CpuThreadMode, "custom", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;

            SelectComboByTag(CmbProcessPriority, string.IsNullOrWhiteSpace(c.ProcessPriority) ? "AboveNormal" : c.ProcessPriority);
            SldRamBudget.Value = Math.Clamp(c.RamBudgetGb, 3.0, 16.0);
            TxtRamBudgetValue.Text = $"{SldRamBudget.Value:0.0} ГБ";
            ChkSmartMemoryProtection.IsChecked = c.SmartMemoryProtection;
            SelectComboByTag(CmbSaveInterval, c.SaveIntervalMinutes.ToString());
            TxtCfgExtraArgs.Text = c.ExtraArgs;

            // Модификаторы мира
            SelectModifierOption(CmbWorldPreset, c.WorldPreset);
            SelectModifierOption(CmbModCombat, c.ModifierCombat);
            SelectModifierOption(CmbModDeathPenalty, c.ModifierDeathPenalty);
            SelectModifierOption(CmbModResources, c.ModifierResources);
            SelectModifierOption(CmbModRaids, c.ModifierRaids);
            SelectModifierOption(CmbModPortals, c.ModifierPortals);
        }

        private void ReloadGaleProfilesDropdown(string selectedPath)
        {
            _suppressGaleComboEvent = true;
            try
            {
                _galeProfiles = GaleProfileService.DiscoverProfiles(selectedPath);
                CmbCfgGaleProfile.ItemsSource = _galeProfiles;
                var match = _galeProfiles.FirstOrDefault(p =>
                    !string.IsNullOrWhiteSpace(selectedPath) &&
                    string.Equals(p.Path.TrimEnd('\\'), selectedPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
                if (match != null) CmbCfgGaleProfile.SelectedItem = match;
                else if (_galeProfiles.Count > 0) CmbCfgGaleProfile.SelectedIndex = 0;

                TxtCfgGalePathPreview.Text = (CmbCfgGaleProfile.SelectedItem as GaleProfileInfo)?.Path ?? selectedPath;
            }
            finally
            {
                _suppressGaleComboEvent = false;
            }
        }

        private void RefreshPathsIndicators()
        {
            string sDir = (TxtCfgServerDir.Text ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(sDir) && File.Exists(Path.Combine(sDir, "valheim_server.exe")))
            {
                DotServerDirCheck.Fill = MetricOk;
                TxtServerDirCheck.Foreground = MetricOk;
                TxtServerDirCheck.Text = "Найден valheim_server.exe";
            }
            else
            {
                DotServerDirCheck.Fill = MetricCrit;
                TxtServerDirCheck.Foreground = MetricCrit;
                TxtServerDirCheck.Text = "Файл valheim_server.exe не найден по указанному пути";
            }

            string gDir = (CmbCfgGaleProfile.SelectedItem as GaleProfileInfo)?.Path ?? (TxtCfgGalePathPreview.Text ?? "").Trim();
            TxtCfgGalePathPreview.Text = gDir;
            if (!string.IsNullOrWhiteSpace(gDir) && File.Exists(Path.Combine(gDir, @"BepInEx\core\BepInEx.Preloader.dll")))
            {
                string profName = (CmbCfgGaleProfile.SelectedItem as GaleProfileInfo)?.Name ?? Path.GetFileName(gDir);
                DotGaleDirCheck.Fill = MetricOk;
                TxtGaleDirCheck.Foreground = MetricOk;
                TxtGaleDirCheck.Text = $"Профиль {profName}: активен";
            }
            else
            {
                DotGaleDirCheck.Fill = MetricCrit;
                TxtGaleDirCheck.Foreground = MetricCrit;
                TxtGaleDirCheck.Text = "В выбранной папке не найден BepInExPack_Valheim";
            }
        }

        private void TxtCfgPath_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded) return;
            RefreshPathsIndicators();
        }

        private void CmbCfgGaleProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressGaleComboEvent || !IsLoaded) return;
            RefreshPathsIndicators();
        }

        private void PwdCfgPassword_PasswordChanged(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            UpdatePasswordValidationHint();
        }

        private void TxtCfgPasswordPlain_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded) return;
            UpdatePasswordValidationHint();
        }

        private void UpdatePasswordValidationHint()
        {
            string pwd = _passwordVisible ? TxtCfgPasswordPlain.Text : PwdCfgPassword.Password;
            string world = (CmbCfgWorldName.Text ?? "").Trim();
            if (pwd.Length > 0 && pwd.Length < 5)
            {
                TxtCfgPasswordHint.Foreground = MetricCrit;
                TxtCfgPasswordHint.Text = "Слишком короткий: требуется минимум 5 символов";
            }
            else if (pwd.Length >= 5 && !string.IsNullOrEmpty(world) && world.Contains(pwd, StringComparison.OrdinalIgnoreCase))
            {
                TxtCfgPasswordHint.Foreground = MetricCrit;
                TxtCfgPasswordHint.Text = "Пароль не должен входить в название мира";
            }
            else
            {
                TxtCfgPasswordHint.Foreground = (Brush)FindResource("TextMutedBrush");
                TxtCfgPasswordHint.Text = "Минимум 5 символов, не входит в название мира";
            }
        }

        private void CmbCpuMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsInitialized) return;
            string mode = (CmbCpuMode.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
            PanelCustomCpuSlider.Visibility = mode == "custom" ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SldCpuThreads_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtCpuSliderValue != null)
                TxtCpuSliderValue.Text = $"{(int)Math.Round(SldCpuThreads.Value)} потоков";
        }

        private void SldRamBudget_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtRamBudgetValue != null)
                TxtRamBudgetValue.Text = $"{SldRamBudget.Value:0.0} ГБ";
        }

        private static void SelectComboByTag(ComboBox cmb, string tag)
        {
            foreach (var item in cmb.Items)
            {
                if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    cmb.SelectedItem = cbi;
                    return;
                }
            }
            if (cmb.Items.Count > 0) cmb.SelectedIndex = 0;
        }

        private static void SelectModifierOption(ComboBox cmb, string? val)
        {
            string target = val ?? "";
            if (cmb.ItemsSource is IEnumerable<ModifierOptionItem> items)
            {
                var found = items.FirstOrDefault(x => string.Equals(x.Value, target, StringComparison.OrdinalIgnoreCase));
                if (found != null) { cmb.SelectedItem = found; return; }
            }
            if (cmb.Items.Count > 0) cmb.SelectedIndex = 0;
        }

        private void BtnTogglePassword_Click(object sender, RoutedEventArgs e)
        {
            _passwordVisible = !_passwordVisible;
            if (_passwordVisible)
            {
                TxtCfgPasswordPlain.Text = PwdCfgPassword.Password;
                TxtCfgPasswordPlain.Visibility = Visibility.Visible;
                PwdCfgPassword.Visibility = Visibility.Collapsed;
                BtnTogglePassword.Foreground = (Brush)FindResource("AccentGoldHoverBrush");
            }
            else
            {
                PwdCfgPassword.Password = TxtCfgPasswordPlain.Text;
                PwdCfgPassword.Visibility = Visibility.Visible;
                TxtCfgPasswordPlain.Visibility = Visibility.Collapsed;
                BtnTogglePassword.Foreground = (Brush)FindResource("TextSecondaryBrush");
            }
        }

        private void BtnAutoFindServerDir_Click(object sender, RoutedEventArgs e)
        {
            string? found = _manager.DetectSteamServerDir(ignoreConfigured: true);
            if (!string.IsNullOrEmpty(found))
            {
                TxtCfgServerDir.Text = found;
                RefreshPathsIndicators();
                ShowToast("Найден выделенный сервер Valheim.", ToastGreen);
            }
            else
            {
                ShowToast("Автопоиск не нашёл сервер Valheim на дисках Steam.", ToastRed);
            }
        }

        private void BtnBrowseServerDir_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Выберите папку Valheim dedicated server" };
            if (Directory.Exists(TxtCfgServerDir.Text)) dlg.InitialDirectory = TxtCfgServerDir.Text;
            if (dlg.ShowDialog() == true)
            {
                TxtCfgServerDir.Text = dlg.FolderName;
                RefreshPathsIndicators();
            }
        }

        private void BtnBrowseGaleDir_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Выберите папку профиля Gale" };
            string curr = (CmbCfgGaleProfile.SelectedItem as GaleProfileInfo)?.Path ?? _manager.Config.GaleProfileDir;
            if (Directory.Exists(curr)) dlg.InitialDirectory = curr;
            if (dlg.ShowDialog() == true)
            {
                ReloadGaleProfilesDropdown(dlg.FolderName);
                RefreshPathsIndicators();
            }
        }

        private async void BtnSaveServerConfig_Click(object sender, RoutedEventArgs e)
        {
            string srvName = (TxtCfgServerName.Text ?? "").Trim();
            string worldName = (CmbCfgWorldName.Text ?? "").Trim();
            string password = _passwordVisible ? TxtCfgPasswordPlain.Text : PwdCfgPassword.Password;

            if (string.IsNullOrEmpty(srvName) || string.IsNullOrEmpty(worldName))
            {
                TxtConfigSaveHint.Foreground = MetricCrit;
                TxtConfigSaveHint.Text = "Название сервера и игрового мира не могут быть пустыми.";
                return;
            }
            if (!int.TryParse(TxtCfgPort.Text.Trim(), out int port) || port < 1024 || port > 65533)
            {
                TxtConfigSaveHint.Foreground = MetricCrit;
                TxtConfigSaveHint.Text = "Сетевой порт должен быть в диапазоне 1024-65533.";
                return;
            }
            if (password.Length > 0 && password.Length < 5)
            {
                TxtConfigSaveHint.Foreground = MetricCrit;
                TxtConfigSaveHint.Text = "Пароль должен содержать минимум 5 символов.";
                return;
            }
            if (password.Length >= 5 && worldName.Contains(password, StringComparison.OrdinalIgnoreCase))
            {
                TxtConfigSaveHint.Foreground = MetricCrit;
                TxtConfigSaveHint.Text = "Пароль не должен входить в название мира.";
                return;
            }

            var c = _manager.Config;
            c.ServerName = srvName;
            c.WorldName = worldName;
            c.Port = port;
            c.Password = password;
            c.Public = CmbCfgPublic.SelectedIndex == 1 ? 1 : 0;
            c.AutoRestart = ChkCfgAutoRestart.IsChecked == true;
            c.ServerDir = (TxtCfgServerDir.Text ?? "").Trim();
            c.GaleProfileDir = (CmbCfgGaleProfile.SelectedItem as GaleProfileInfo)?.Path ?? (TxtCfgGalePathPreview.Text ?? "").Trim();

            c.CpuThreadMode = (CmbCpuMode.SelectedItem as ComboBoxItem)?.Tag as string ?? "auto";
            c.CpuThreads = (int)Math.Round(SldCpuThreads.Value);
            c.ProcessPriority = (CmbProcessPriority.SelectedItem as ComboBoxItem)?.Tag as string ?? "AboveNormal";
            c.RamBudgetGb = Math.Round(SldRamBudget.Value, 1);
            c.SmartMemoryProtection = ChkSmartMemoryProtection.IsChecked == true;
            c.SaveIntervalMinutes = int.TryParse((CmbSaveInterval.SelectedItem as ComboBoxItem)?.Tag as string, out int si) ? si : 30;
            c.ExtraArgs = (TxtCfgExtraArgs.Text ?? "").Trim();

            c.WorldPreset = (CmbWorldPreset.SelectedItem as ModifierOptionItem)?.Value ?? "";
            c.ModifierCombat = (CmbModCombat.SelectedItem as ModifierOptionItem)?.Value ?? "";
            c.ModifierDeathPenalty = (CmbModDeathPenalty.SelectedItem as ModifierOptionItem)?.Value ?? "";
            c.ModifierResources = (CmbModResources.SelectedItem as ModifierOptionItem)?.Value ?? "";
            c.ModifierRaids = (CmbModRaids.SelectedItem as ModifierOptionItem)?.Value ?? "";
            c.ModifierPortals = (CmbModPortals.SelectedItem as ModifierOptionItem)?.Value ?? "";

            _manager.SaveConfig(c);
            _manager.ConfigureGaleWatcher();

            TxtSidebarServerName.Text = srvName;
            TxtWorldTitle.Text = worldName;
            TxtCfgPortHint.Text = $"Диапазон UDP {port}-{port + 2}";

            RunDiagnosticsCheck();
            await RefreshNetworkDiagnosticsAsync();

            TxtConfigSaveHint.Foreground = MetricOk;
            TxtConfigSaveHint.Text = "Настройки сохранены (применятся при следующем запуске сервера).";
            ShowToast("Настройки сервера сохранены.", ToastGreen);
        }

        // =========================================================================
        // ПОТОКИ 2 И 3: ИИ-ПОМОЩНИК, СПРАВКА, ОБНОВЛЕНИЕ, ПРИГЛАШЕНИЕ, ВЕБХУКИ
        // =========================================================================
        private void ProcessWebhookTelemetry(ProcessSnapshot snap, BridgeStatusResponse? status)
        {
            var curState = _manager.State;
            if (curState != _prevNotifiedState)
            {
                if (curState == ServerStateKind.Online &&
                    (_prevNotifiedState is ServerStateKind.Starting or ServerStateKind.Stopped or ServerStateKind.SyncingMods or ServerStateKind.BackingUp))
                {
                    string addr = !string.IsNullOrWhiteSpace(_lastNetDiag.ZeroTierIp)
                        ? $"{_lastNetDiag.ZeroTierIp}:{_manager.Config.Port}"
                        : _lastNetDiag.FriendAddress;
                    _notifier.NotifyServerStarted(_manager.Config.ServerName, _manager.Config.WorldName, addr);
                    _discordBot.NotifyLifecycleEvent("server_started", $"Сервер {_manager.Config.ServerName} (мир {_manager.Config.WorldName}) запущен. Адрес: {addr}");
                }
                else if (curState == ServerStateKind.Stopped &&
                         (_prevNotifiedState is ServerStateKind.Online or ServerStateKind.Stopping) &&
                         !snap.UnexpectedCrash)
                {
                    _notifier.NotifyServerStopped(_manager.Config.ServerName, "Штатная остановка");
                    _discordBot.NotifyLifecycleEvent("server_stopped", $"Сервер {_manager.Config.ServerName} штатно остановлен.");
                    _prevOnlinePlayerKeys.Clear();
                }
                _prevNotifiedState = curState;
            }

            if (snap.UnexpectedCrash)
            {
                _notifier.NotifyServerCrashed(_manager.Config.ServerName, "Неожиданное завершение valheim_server.exe, запущен автоперезапуск");
                _prevOnlinePlayerKeys.Clear();
            }

            if (status?.Ok == true && status.Players != null)
            {
                var currentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var keyToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in status.Players)
                {
                    string key = p.Uid != 0 ? p.Uid.ToString() : p.Name;
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    currentKeys.Add(key);
                    keyToName[key] = string.IsNullOrWhiteSpace(p.Name) ? key : p.Name;
                }

                if (_prevOnlinePlayerKeys.Count > 0 || currentKeys.Count > 0)
                {
                    foreach (string joined in currentKeys.Except(_prevOnlinePlayerKeys, StringComparer.OrdinalIgnoreCase))
                    {
                        _notifier.NotifyPlayerJoined(keyToName[joined], currentKeys.Count, status.MaxPlayers);
                    }
                    foreach (string left in _prevOnlinePlayerKeys.Except(currentKeys, StringComparer.OrdinalIgnoreCase))
                    {
                        _notifier.NotifyPlayerLeft(left, currentKeys.Count, status.MaxPlayers);
                    }
                }
                _prevOnlinePlayerKeys = currentKeys;

                if (status.WorldOpen && (DateTime.UtcNow - _lastHealthAlertUtc).TotalMinutes >= 15)
                {
                    double budgetGb = Math.Max(2.0, _manager.Config.RamBudgetGb);
                    if (status.TickRate > 0.1 && status.TickRate < 20.0)
                    {
                        _lastHealthAlertUtc = DateTime.UtcNow;
                        _notifier.NotifyHealthAlert("Тикрейт сервера", $"Низкий тикрейт: {status.TickRate:0.0} т/с ({status.TickTimeMs:0.0} мс)");
                    }
                    else if (snap.RamGb >= budgetGb * 0.95)
                    {
                        _lastHealthAlertUtc = DateTime.UtcNow;
                        _notifier.NotifyHealthAlert("Память ОЗУ", $"Высокое потребление ОЗУ: {snap.RamGb:0.00} / {budgetGb:0.0} ГБ");
                    }
                }
            }
        }

        private AiServerContextSnapshot BuildAiContextSnapshot()
        {
            int serverMods = _allModsCache.Count(m => !m.IsInternalBridge && string.Equals(m.ServerAction, "Installed", StringComparison.OrdinalIgnoreCase));
            int clientMods = _allModsCache.Count(m => !m.IsInternalBridge && !string.Equals(m.ServerAction, "Installed", StringComparison.OrdinalIgnoreCase));
            int warnMods = _allModsCache.Count(m => !m.IsInternalBridge && !string.IsNullOrWhiteSpace(m.IssueMessage));
            var problems = _manager.CollectAllProblems();

            return new AiServerContextSnapshot
            {
                ServerStatus = _manager.State.ToString(),
                IsServerRunning = _lastProcessSnap.IsRunning,
                ServerName = _manager.Config.ServerName,
                WorldName = _manager.Config.WorldName,
                UptimeText = TxtInspectorUptime.Text,
                TickRate = _lastBridgeStatus?.TickRate ?? 0,
                TickTimeMs = _lastBridgeStatus?.TickTimeMs ?? 0,
                MaxTickTimeMs = _lastBridgeStatus?.MaxTickTimeMs ?? 0,
                CpuPercent = _lastProcessSnap.CpuPercent,
                RamGb = _lastProcessSnap.RamGb,
                RamBudgetGb = _manager.Config.RamBudgetGb,
                PlayerCount = _lastBridgeStatus?.PlayerCount ?? 0,
                MaxPlayers = _lastBridgeStatus?.MaxPlayers ?? 10,
                OnlinePlayerNames = _lastBridgeStatus?.Players?.Select(p => p.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList() ?? new List<string>(),
                ZeroTierIp = _lastNetDiag.ZeroTierIp ?? "",
                Port = _manager.Config.Port,
                FirewallOk = _lastNetDiag.FirewallPrivateOk && _lastNetDiag.FirewallPublicOk,
                FirewallSummary = _lastNetDiag.FirewallStatusText ?? "",
                ServerModsCount = serverMods,
                ClientModsCount = clientMods,
                WarningModsCount = warnMods,
                RecentEventsAndErrors = problems.Take(15).Select(p => p.Message).ToList(),
                KeySettingsSummary = $"Preset={_manager.Config.WorldPreset}, Public={_manager.Config.Public}, CpuMode={_manager.Config.CpuThreadMode}, AutoSync={_manager.Config.AutoSyncGale}"
            };
        }

        private void BtnOpenAiAssistant_Click(object sender, RoutedEventArgs e)
        {
            _aiAssistantService.UpdateContext(BuildAiContextSnapshot());

            if (_aiAssistantWindow != null && _aiAssistantWindow.IsLoaded)
            {
                _aiAssistantWindow.Activate();
                return;
            }

            _aiAssistantWindow = new AiAssistantWindow(
                _aiAssistantService,
                contextProvider: BuildAiContextSnapshot,
                sendToConsoleCallback: cmd =>
                {
                    NavConsole.IsChecked = true;
                    TabLogServer.IsChecked = true;
                    TxtCommandInput.Text = cmd;
                    TxtCommandInput.Focus();
                    TxtCommandInput.CaretIndex = cmd.Length;
                })
            {
                Owner = this
            };
            _aiAssistantWindow.Closed += (_, _) => _aiAssistantWindow = null;
            _aiAssistantWindow.Show();
        }

        private void BtnOpenHelpCenter_Click(object sender, RoutedEventArgs e)
        {
            string addr = !string.IsNullOrWhiteSpace(_lastNetDiag.ZeroTierIp)
                ? $"{_lastNetDiag.ZeroTierIp}:{_manager.Config.Port}"
                : $"IP_ZEROTIER:{_manager.Config.Port}";

            var helpWin = new HelpCenterWindow(
                toolsRoot: _manager.ToolsRoot,
                serverName: _manager.Config.ServerName,
                serverAddress: addr,
                sendCommandCallback: cmd =>
                {
                    NavConsole.IsChecked = true;
                    TabLogServer.IsChecked = true;
                    TxtCommandInput.Text = cmd;
                    TxtCommandInput.Focus();
                    TxtCommandInput.CaretIndex = cmd.Length;
                },
                requestStartTourCallback: () =>
                {
                    OnboardingOverlayControl.StartTour(_onboardingService, forceShow: true, isSelfTestMode: false);
                })
            {
                Owner = this
            };
            helpWin.Show();
        }

        private void BtnUpdateAvailable_Click(object sender, RoutedEventArgs e)
        {
            _autoUpdateService.ShowUpdateDialog(
                owner: this,
                toolsRoot: _manager.ToolsRoot,
                isServerRunningCheck: () => _lastProcessSnap.IsRunning || AutoUpdateService.IsGameServerRunning());
        }

        private void BtnOpenShareServer_Click(object sender, RoutedEventArgs e) => OpenShareServerDialog();

        private void OpenShareServerDialog()
        {
            var dlg = new ShareServerDialog(_manager.ToolsRoot, _manager.Config, _lastNetDiag)
            {
                Owner = this
            };
            dlg.ShowDialog();
        }

        // =========================================================================
        // ВСПОМОГАТЕЛЬНЫЕ МЕТОДЫ
        // =========================================================================
        private void OpenFolderSafe(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                ShowToast("Папка не найдена: " + path, ToastRed);
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }

        private void ShowToast(string message, Brush? accent = null)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            TxtToastMessage.Text = message;
            ToastAccentBar.Background = accent ?? ToastGold;
            ToastBanner.Visibility = Visibility.Visible;
            _toastTimer.Stop();
            _toastTimer.Start();
        }
    }
}
