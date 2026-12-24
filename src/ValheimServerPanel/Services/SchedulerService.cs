using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ValheimServerPanel.Services
{
    public sealed class ScheduledRestartConfig
    {
        public bool Enabled { get; set; }
        public string Mode { get; set; } = "DailyTime"; // DailyTime | IntervalHours
        public string DailyTime { get; set; } = "05:00";
        public int IntervalHours { get; set; } = 12;
        public bool WarnInChat { get; set; } = true;
        public bool BackupBeforeRestart { get; set; } = true;
        public bool OnlyWhenEmpty { get; set; }

        public ScheduledRestartConfig Clone() => new()
        {
            Enabled = Enabled,
            Mode = Mode,
            DailyTime = DailyTime,
            IntervalHours = IntervalHours,
            WarnInChat = WarnInChat,
            BackupBeforeRestart = BackupBeforeRestart,
            OnlyWhenEmpty = OnlyWhenEmpty
        };
    }

    public sealed class IdleAutoStopConfig
    {
        public bool Enabled { get; set; }
        public int IdleMinutes { get; set; } = 60;
        public int StartupGraceMinutes { get; set; } = 15;
        public bool SaveBeforeStop { get; set; } = true;

        public IdleAutoStopConfig Clone() => new()
        {
            Enabled = Enabled,
            IdleMinutes = IdleMinutes,
            StartupGraceMinutes = StartupGraceMinutes,
            SaveBeforeStop = SaveBeforeStop
        };
    }

    public sealed class PeriodicAnnouncementConfig
    {
        public bool Enabled { get; set; }
        public int IntervalMinutes { get; set; } = 45;
        public List<string> Messages { get; set; } = new()
        {
            "Напоминание: мир сохраняется автоматически, бэкапы по расписанию.",
            "Совет: проверь еду, стрелы и портал перед дальним походом.",
            "Подсказка: клавиши модов всегда можно глянуть в шпаргалке от хоста."
        };

        public PeriodicAnnouncementConfig Clone() => new()
        {
            Enabled = Enabled,
            IntervalMinutes = IntervalMinutes,
            Messages = new List<string>(Messages)
        };
    }

    public sealed class DiscordBotConfig
    {
        public bool DiscordBotEnabled { get; set; }
        public string DiscordBotTokenProtected { get; set; } = "";
        public string DiscordChannelId { get; set; } = "";
        public string DiscordGuildId { get; set; } = "";
        public string DiscordControlPanelMessageId { get; set; } = "";
        public string DiscordControlPanelChannelId { get; set; } = "";
        public string DiscordStatusMessageId { get; set; } = "";
        public string DiscordStatusChannelId { get; set; } = "";
        public bool DiscordAutoStartWithServer { get; set; } = true;
        public bool DiscordBridgeEvents { get; set; } = false;
        public bool DiscordDailySummaryEnabled { get; set; } = true;
        public string DiscordDailySummaryTime { get; set; } = "05:00";
        public bool DiscordSkipEmptyDailySummary { get; set; } = true;
        public string DiscordLastSummaryDate { get; set; } = "";

        public DiscordBotConfig Clone() => new()
        {
            DiscordBotEnabled = DiscordBotEnabled,
            DiscordBotTokenProtected = DiscordBotTokenProtected,
            DiscordChannelId = DiscordChannelId,
            DiscordGuildId = DiscordGuildId,
            DiscordControlPanelMessageId = DiscordControlPanelMessageId,
            DiscordControlPanelChannelId = DiscordControlPanelChannelId,
            DiscordStatusMessageId = DiscordStatusMessageId,
            DiscordStatusChannelId = DiscordStatusChannelId,
            DiscordAutoStartWithServer = DiscordAutoStartWithServer,
            DiscordBridgeEvents = DiscordBridgeEvents,
            DiscordDailySummaryEnabled = DiscordDailySummaryEnabled,
            DiscordDailySummaryTime = DiscordDailySummaryTime,
            DiscordSkipEmptyDailySummary = DiscordSkipEmptyDailySummary,
            DiscordLastSummaryDate = DiscordLastSummaryDate
        };
    }

    public sealed class AutomationConfig
    {
        public ScheduledRestartConfig ScheduledRestart { get; set; } = new();
        public IdleAutoStopConfig IdleAutoStop { get; set; } = new();
        public PeriodicAnnouncementConfig PeriodicAnnouncements { get; set; } = new();
        public NotificationConfig Notifications { get; set; } = new();
        public DiscordBotConfig DiscordBot { get; set; } = new();

        public AutomationConfig Clone() => new()
        {
            ScheduledRestart = ScheduledRestart.Clone(),
            IdleAutoStop = IdleAutoStop.Clone(),
            PeriodicAnnouncements = PeriodicAnnouncements.Clone(),
            Notifications = Notifications.Clone(),
            DiscordBot = DiscordBot.Clone()
        };
    }

    /// <summary>
    /// Делегаты привязки планировщика и экрана автоматизации к ServerManager и MainWindow.
    /// </summary>
    public sealed class AutomationHostCallbacks
    {
        public Func<bool>? IsServerOnline { get; set; }
        public Func<bool>? IsServerRunning { get; set; }
        public Func<int>? GetOnlinePlayerCount { get; set; }
        public Func<DateTime?>? GetServerStartTimeLocal { get; set; }
        public Func<string>? GetServerName { get; set; }
        public Func<string>? GetWorldName { get; set; }
        public Func<int>? GetPort { get; set; }
        public Func<ValheimServerPanel.Models.ServerConfig?>? GetServerConfig { get; set; }
        public Func<string>? GetWorldsLocalDir { get; set; }
        public Func<string>? GetBackupsDir { get; set; }
        public Func<string, Task<bool>>? SendChatAnnouncementAsync { get; set; }
        public Func<Task<bool>>? SaveWorldAsync { get; set; }
        public Func<string, Task<bool>>? CreateBackupAsync { get; set; }
        public Func<string, Task<bool>>? RestartServerAsync { get; set; }
        public Func<string, Task<bool>>? StopServerAsync { get; set; }
        public Action? OpenShareServerDialog { get; set; }
    }

    public sealed class SchedulerStatusSnapshot
    {
        public bool IsRunning { get; init; }
        public bool RestartEnabled { get; init; }
        public DateTime? NextRestartLocal { get; init; }
        public string NextRestartText { get; init; } = "Выключен";
        public bool IdleStopEnabled { get; init; }
        public double EmptyDurationMinutes { get; init; }
        public string IdleStatusText { get; init; } = "Выключен";
        public bool AnnouncementsEnabled { get; init; }
        public string LastActionText { get; init; } = "Ожидание";
    }

    public static class AutomationConfigStore
    {
        private static readonly JsonSerializerOptions ReadOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly JsonSerializerOptions WriteOpts = new()
        {
            WriteIndented = true
        };

        public static string GetConfigPath(string toolsRoot) =>
            Path.Combine(toolsRoot, "automation_config.json");

        public static AutomationConfig Load(string toolsRoot)
        {
            string path = GetConfigPath(toolsRoot);
            if (!File.Exists(path))
                return new AutomationConfig();

            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                var cfg = JsonSerializer.Deserialize<AutomationConfig>(json, ReadOpts) ?? new AutomationConfig();
                cfg.ScheduledRestart ??= new ScheduledRestartConfig();
                cfg.IdleAutoStop ??= new IdleAutoStopConfig();
                cfg.PeriodicAnnouncements ??= new PeriodicAnnouncementConfig();
                cfg.PeriodicAnnouncements.Messages ??= new List<string>();
                cfg.Notifications ??= new NotificationConfig();
                cfg.DiscordBot ??= new DiscordBotConfig();

                // Расшифровываем токены и URL в память при загрузке
                cfg.Notifications.DiscordWebhookUrl = DpapiSecretProtector.Unprotect(cfg.Notifications.DiscordWebhookUrl);
                cfg.Notifications.TelegramBotToken = DpapiSecretProtector.Unprotect(cfg.Notifications.TelegramBotToken);
                cfg.DiscordBot.DiscordBotTokenProtected = DpapiSecretProtector.Unprotect(cfg.DiscordBot.DiscordBotTokenProtected);
                return cfg;
            }
            catch
            {
                return new AutomationConfig();
            }
        }

        public static void Save(string toolsRoot, AutomationConfig config)
        {
            string path = GetConfigPath(toolsRoot);
            AutomationConfig toWrite = config.Clone();

            // Защита секретов через Windows DPAPI перед записью на диск
            toWrite.Notifications.DiscordWebhookUrl = DpapiSecretProtector.Protect(toWrite.Notifications.DiscordWebhookUrl);
            toWrite.Notifications.TelegramBotToken = DpapiSecretProtector.Protect(toWrite.Notifications.TelegramBotToken);
            toWrite.DiscordBot.DiscordBotTokenProtected = DpapiSecretProtector.Protect(toWrite.DiscordBot.DiscordBotTokenProtected);

            string json = JsonSerializer.Serialize(toWrite, WriteOpts);
            string tempPath = path + ".tmp";
            File.WriteAllText(tempPath, json, new UTF8Encoding(false));
            File.Move(tempPath, path, overwrite: true);
        }
    }

    /// <summary>
    /// Фоновый планировщик: плановый безопасный рестарт с предупреждениями в чат,
    /// автостоп пустого сервера (Eco / Idle) и периодические объявления.
    /// </summary>
    public sealed class SchedulerService : IDisposable
    {
        private static readonly (int SecondsBefore, string Key, string Label)[] RestartWarnings =
        {
            (600, "w600", "10 минут"),
            (300, "w300", "5 минут"),
            (60,  "w60",  "1 минуту"),
            (10,  "w10",  "10 секунд")
        };

        private readonly string _toolsRoot;
        private readonly WebhookNotificationService _notifier;
        private readonly object _stateLock = new();
        private readonly HashSet<string> _sentWarningsForCycle = new(StringComparer.Ordinal);

        private AutomationConfig _config;
        private AutomationHostCallbacks _callbacks = new();
        private CancellationTokenSource? _loopCts;
        private Task? _loopTask;

        private DateTime? _targetRestartLocal;
        private DateTime? _observedServerStartLocal;
        private DateTime? _emptySinceUtc;
        private DateTime _lastAnnouncementUtc = DateTime.UtcNow;
        private int _announcementIndex;
        private bool _restartInProgress;
        private bool _idleStopInProgress;
        private string _lastActionText = "Планировщик готов";
        private bool _disposed;

        public AutomationConfig Config
        {
            get
            {
                lock (_stateLock) return _config.Clone();
            }
        }

        public event Action<SchedulerStatusSnapshot>? StatusUpdated;
        public event Action<string>? StatusMessage;

        public SchedulerService(string toolsRoot, WebhookNotificationService notifier)
        {
            _toolsRoot = toolsRoot;
            _notifier = notifier;
            _config = AutomationConfigStore.Load(_toolsRoot);
            _notifier.UpdateConfig(_config.Notifications);
            RecomputeNextRestartLocked(DateTime.Now);
        }

        public void AttachHostCallbacks(AutomationHostCallbacks callbacks)
        {
            lock (_stateLock)
            {
                _callbacks = callbacks ?? new AutomationHostCallbacks();
                RecomputeNextRestartLocked(DateTime.Now);
            }
            PublishStatus();
        }

        public void ReloadConfig()
        {
            var loaded = AutomationConfigStore.Load(_toolsRoot);
            lock (_stateLock)
            {
                _config = loaded;
                _sentWarningsForCycle.Clear();
                _emptySinceUtc = null;
                RecomputeNextRestartLocked(DateTime.Now);
                _lastActionText = "Конфиг automation_config.json перечитан";
            }
            _notifier.UpdateConfig(loaded.Notifications);
            PublishStatus();
        }

        public void SaveConfig(AutomationConfig updated)
        {
            if (updated == null) return;
            AutomationConfigStore.Save(_toolsRoot, updated);
            lock (_stateLock)
            {
                _config = updated.Clone();
                _sentWarningsForCycle.Clear();
                _emptySinceUtc = null;
                RecomputeNextRestartLocked(DateTime.Now);
                _lastActionText = $"Настройки сохранены ({DateTime.Now:HH:mm:ss})";
            }
            _notifier.UpdateConfig(updated.Notifications);
            StatusMessage?.Invoke("Настройки автоматизации сохранены.");
            PublishStatus();
        }

        public void Start()
        {
            if (_disposed || _loopTask != null) return;
            _loopCts = new CancellationTokenSource();
            _loopTask = Task.Run(() => RunLoopAsync(_loopCts.Token));
            PublishStatus();
        }

        public void Stop()
        {
            if (_loopCts == null) return;
            try { _loopCts.Cancel(); } catch { }
            try { _loopTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _loopCts.Dispose();
            _loopCts = null;
            _loopTask = null;
            PublishStatus();
        }

        public SchedulerStatusSnapshot GetStatusSnapshot()
        {
            lock (_stateLock)
            {
                DateTime now = DateTime.Now;
                string nextText;
                if (!_config.ScheduledRestart.Enabled)
                {
                    nextText = "Выключен";
                }
                else if (_targetRestartLocal.HasValue)
                {
                    TimeSpan rem = _targetRestartLocal.Value - now;
                    if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
                    nextText = $"{_targetRestartLocal.Value:dd.MM HH:mm} (через {FormatDuration(rem)})";
                }
                else
                {
                    nextText = "Ожидает запуска сервера";
                }

                double emptyMin = _emptySinceUtc.HasValue
                    ? Math.Max(0, (DateTime.UtcNow - _emptySinceUtc.Value).TotalMinutes)
                    : 0;

                string idleText;
                if (!_config.IdleAutoStop.Enabled)
                {
                    idleText = "Выключен";
                }
                else if (!_emptySinceUtc.HasValue)
                {
                    idleText = $"Активен (порог {_config.IdleAutoStop.IdleMinutes} мин, льготное окно {_config.IdleAutoStop.StartupGraceMinutes} мин)";
                }
                else
                {
                    idleText = $"Сервер пуст {emptyMin:0.0} из {_config.IdleAutoStop.IdleMinutes} мин";
                }

                return new SchedulerStatusSnapshot
                {
                    IsRunning = _loopTask != null,
                    RestartEnabled = _config.ScheduledRestart.Enabled,
                    NextRestartLocal = _targetRestartLocal,
                    NextRestartText = nextText,
                    IdleStopEnabled = _config.IdleAutoStop.Enabled,
                    EmptyDurationMinutes = emptyMin,
                    IdleStatusText = idleText,
                    AnnouncementsEnabled = _config.PeriodicAnnouncements.Enabled,
                    LastActionText = _lastActionText
                };
            }
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                int delayMs = 10000;
                try
                {
                    delayMs = await TickAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    SetLastAction("Ошибка планировщика: " + ex.Message);
                }

                PublishStatus();

                try
                {
                    await Task.Delay(Math.Clamp(delayMs, 1000, 15000), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        private async Task<int> TickAsync(CancellationToken ct)
        {
            AutomationConfig cfg;
            AutomationHostCallbacks cb;
            DateTime? targetRestart;

            lock (_stateLock)
            {
                cfg = _config.Clone();
                cb = _callbacks;
                DateTime now = DateTime.Now;
                DateTime? serverStart = SafeInvoke(cb.GetServerStartTimeLocal);

                if (serverStart != _observedServerStartLocal)
                {
                    _observedServerStartLocal = serverStart;
                    _emptySinceUtc = null;
                    _lastAnnouncementUtc = DateTime.UtcNow;
                    _sentWarningsForCycle.Clear();
                    if (cfg.ScheduledRestart.Enabled && string.Equals(cfg.ScheduledRestart.Mode, "IntervalHours", StringComparison.OrdinalIgnoreCase))
                        RecomputeNextRestartLocked(now);
                }

                if (cfg.ScheduledRestart.Enabled && !_targetRestartLocal.HasValue)
                    RecomputeNextRestartLocked(now);

                targetRestart = _targetRestartLocal;
            }

            bool isOnline = SafeInvoke(cb.IsServerOnline);
            int playerCount = Math.Max(0, SafeInvoke(cb.GetOnlinePlayerCount));
            int nextDelayMs = 10000;

            // 1. Плановый безопасный рестарт с предупреждениями в чат
            if (cfg.ScheduledRestart.Enabled && targetRestart.HasValue && !_restartInProgress)
            {
                double secondsLeft = (targetRestart.Value - DateTime.Now).TotalSeconds;
                if (secondsLeft <= 75)
                    nextDelayMs = 2000;

                if (isOnline && cfg.ScheduledRestart.WarnInChat && playerCount > 0 && secondsLeft > 0)
                {
                    foreach (var (thresholdSec, key, label) in RestartWarnings)
                    {
                        if (secondsLeft <= thresholdSec)
                        {
                            bool shouldSend;
                            lock (_stateLock)
                            {
                                shouldSend = _sentWarningsForCycle.Add(key);
                            }

                            if (shouldSend)
                            {
                                string msg = $"Плановая перезагрузка сервера через {label}, мир будет сохранён.";
                                await SendChatSafeAsync(cb, msg).ConfigureAwait(false);
                                SetLastAction($"Предупреждение в чат: до рестарта {label}");
                            }
                        }
                    }
                }

                if (secondsLeft <= 0)
                {
                    if (!isOnline)
                    {
                        AdvanceNextRestartAfterCycle();
                    }
                    else if (cfg.ScheduledRestart.OnlyWhenEmpty && playerCount > 0)
                    {
                        SetLastAction("Рестарт отложен: на сервере есть игроки");
                        // Сдвигаем на 5 минут, чтобы не спамить
                        lock (_stateLock)
                        {
                            _targetRestartLocal = DateTime.Now.AddMinutes(5);
                            _sentWarningsForCycle.Clear();
                        }
                    }
                    else
                    {
                        await ExecuteScheduledRestartAsync(cfg, cb, ct).ConfigureAwait(false);
                    }
                }
            }

            // 2. Автоматическая остановка пустого сервера (Eco / Idle Auto-Stop)
            if (cfg.IdleAutoStop.Enabled && !_idleStopInProgress && !_restartInProgress)
            {
                if (!isOnline || playerCount > 0)
                {
                    lock (_stateLock) { _emptySinceUtc = null; }
                }
                else
                {
                    DateTime? startLocal = SafeInvoke(cb.GetServerStartTimeLocal);
                    int graceMin = Math.Max(0, cfg.IdleAutoStop.StartupGraceMinutes);
                    bool inGrace = startLocal.HasValue && (DateTime.Now - startLocal.Value).TotalMinutes < graceMin;

                    if (inGrace)
                    {
                        lock (_stateLock) { _emptySinceUtc = null; }
                    }
                    else
                    {
                        double emptyMinutes;
                        lock (_stateLock)
                        {
                            _emptySinceUtc ??= DateTime.UtcNow;
                            emptyMinutes = (DateTime.UtcNow - _emptySinceUtc.Value).TotalMinutes;
                        }

                        int thresholdMin = Math.Max(5, cfg.IdleAutoStop.IdleMinutes);
                        if (emptyMinutes >= thresholdMin)
                        {
                            await ExecuteIdleAutoStopAsync(cfg, cb, thresholdMin).ConfigureAwait(false);
                        }
                    }
                }
            }
            else
            {
                lock (_stateLock) { _emptySinceUtc = null; }
            }

            // 3. Периодические объявления в игровой чат
            if (cfg.PeriodicAnnouncements.Enabled && isOnline && playerCount > 0 && cfg.PeriodicAnnouncements.Messages.Count > 0)
            {
                int intervalMin = Math.Max(5, cfg.PeriodicAnnouncements.IntervalMinutes);
                if ((DateTime.UtcNow - _lastAnnouncementUtc).TotalMinutes >= intervalMin)
                {
                    string messageToSend = "";
                    lock (_stateLock)
                    {
                        var list = _config.PeriodicAnnouncements.Messages;
                        if (list.Count > 0)
                        {
                            messageToSend = list[_announcementIndex % list.Count]?.Trim() ?? "";
                            _announcementIndex = (_announcementIndex + 1) % list.Count;
                            _lastAnnouncementUtc = DateTime.UtcNow;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(messageToSend))
                    {
                        await SendChatSafeAsync(cb, messageToSend).ConfigureAwait(false);
                        SetLastAction($"Объявление в чат отправлено ({DateTime.Now:HH:mm})");
                    }
                }
            }

            return nextDelayMs;
        }

        private async Task ExecuteScheduledRestartAsync(AutomationConfig cfg, AutomationHostCallbacks cb, CancellationToken ct)
        {
            _restartInProgress = true;
            try
            {
                string serverName = SafeInvoke(cb.GetServerName) ?? "Valheim";
                SetLastAction("Выполняется плановый безопасный рестарт...");
                StatusMessage?.Invoke("Планировщик: запуск планового безопасного рестарта сервера.");

                if (cb.SaveWorldAsync != null)
                {
                    await cb.SaveWorldAsync().ConfigureAwait(false);
                }

                if (cfg.ScheduledRestart.BackupBeforeRestart && cb.CreateBackupAsync != null)
                {
                    await cb.CreateBackupAsync("auto").ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                _notifier.NotifyCustom(
                    "Плановый перезапуск сервера",
                    $"Сервер {serverName} сохраняется и уходит на перезагрузку по расписанию.",
                    ServerNotificationEventKind.ScheduledRestart);

                if (cb.RestartServerAsync != null)
                {
                    bool ok = await cb.RestartServerAsync("Плановая перезагрузка по расписанию").ConfigureAwait(false);
                    SetLastAction(ok
                        ? $"Плановый рестарт выполнен ({DateTime.Now:HH:mm})"
                        : $"Плановый рестарт завершился с ошибкой ({DateTime.Now:HH:mm})");
                }
                else
                {
                    SetLastAction("Колбэк перезапуска не привязан");
                }

                AdvanceNextRestartAfterCycle();
            }
            finally
            {
                _restartInProgress = false;
            }
        }

        private async Task ExecuteIdleAutoStopAsync(AutomationConfig cfg, AutomationHostCallbacks cb, int thresholdMin)
        {
            _idleStopInProgress = true;
            try
            {
                string serverName = SafeInvoke(cb.GetServerName) ?? "Valheim";
                SetLastAction($"Автостоп: сервер пуст {thresholdMin} мин");
                StatusMessage?.Invoke($"Планировщик: сервер пуст {thresholdMin} мин, сохраняю и останавливаю.");

                if (cfg.IdleAutoStop.SaveBeforeStop && cb.SaveWorldAsync != null)
                {
                    await cb.SaveWorldAsync().ConfigureAwait(false);
                }

                _notifier.NotifyServerStopped(serverName, $"Автостоп простоя (пусто {thresholdMin} мин)");

                if (cb.StopServerAsync != null)
                {
                    bool ok = await cb.StopServerAsync($"Автостоп: 0 игроков в течение {thresholdMin} мин").ConfigureAwait(false);
                    SetLastAction(ok
                        ? $"Сервер остановлен из-за простоя ({DateTime.Now:HH:mm})"
                        : $"Ошибка автостопа ({DateTime.Now:HH:mm})");
                }

                lock (_stateLock) { _emptySinceUtc = null; }
            }
            finally
            {
                _idleStopInProgress = false;
            }
        }

        private void AdvanceNextRestartAfterCycle()
        {
            lock (_stateLock)
            {
                _sentWarningsForCycle.Clear();
                RecomputeNextRestartLocked(DateTime.Now.AddMinutes(2));
            }
        }

        private void RecomputeNextRestartLocked(DateTime referenceNow)
        {
            if (!_config.ScheduledRestart.Enabled)
            {
                _targetRestartLocal = null;
                return;
            }

            if (string.Equals(_config.ScheduledRestart.Mode, "IntervalHours", StringComparison.OrdinalIgnoreCase))
            {
                int hours = Math.Clamp(_config.ScheduledRestart.IntervalHours, 1, 168);
                DateTime? started = SafeInvoke(_callbacks.GetServerStartTimeLocal);
                if (!started.HasValue)
                {
                    _targetRestartLocal = null;
                    return;
                }

                DateTime candidate = started.Value.AddHours(hours);
                while (candidate <= referenceNow)
                    candidate = candidate.AddHours(hours);
                _targetRestartLocal = candidate;
            }
            else
            {
                TimeSpan timeOfDay = ParseDailyTime(_config.ScheduledRestart.DailyTime);
                DateTime candidate = referenceNow.Date.Add(timeOfDay);
                if (candidate <= referenceNow)
                    candidate = candidate.AddDays(1);
                _targetRestartLocal = candidate;
            }
        }

        public static TimeSpan ParseDailyTime(string? text)
        {
            if (!string.IsNullOrWhiteSpace(text) &&
                TimeSpan.TryParseExact(text.Trim(), new[] { @"hh\:mm", @"h\:mm" }, CultureInfo.InvariantCulture, out TimeSpan parsed))
            {
                if (parsed >= TimeSpan.Zero && parsed < TimeSpan.FromDays(1))
                    return parsed;
            }
            return new TimeSpan(5, 0, 0);
        }

        private static async Task SendChatSafeAsync(AutomationHostCallbacks cb, string message)
        {
            if (cb.SendChatAnnouncementAsync == null) return;
            try
            {
                await cb.SendChatAnnouncementAsync(message).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private void SetLastAction(string text)
        {
            lock (_stateLock) { _lastActionText = text; }
        }

        private void PublishStatus()
        {
            try { StatusUpdated?.Invoke(GetStatusSnapshot()); } catch { }
        }

        private static T? SafeInvoke<T>(Func<T>? func)
        {
            if (func == null) return default;
            try { return func(); } catch { return default; }
        }

        private static string FormatDuration(TimeSpan ts)
        {
            if (ts.TotalHours >= 1)
                return $"{(int)ts.TotalHours} ч {ts.Minutes:D2} мин";
            if (ts.TotalMinutes >= 1)
                return $"{ts.Minutes} мин {ts.Seconds:D2} сек";
            return $"{Math.Max(0, ts.Seconds)} сек";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }
    }
}
