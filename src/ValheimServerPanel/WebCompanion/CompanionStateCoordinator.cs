namespace ValheimServerPanel.WebCompanion;

public sealed class CompanionStateCoordinator : IDisposable
{
    private static readonly HashSet<string> AllowedCommandVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "help", "info", "ping", "say", "save", "kick", "ban", "unban",
        "banned", "listkeys", "time", "tod", "env", "randomevent", "stopevent", "sleep"
    };

    private static readonly HashSet<string> BlockedCommandVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "quit", "exit", "shutdown"
    };

    private readonly WebCompanionOptions _options;
    private readonly DiskDataReader _diskReader;
    private readonly NetworkDiscoveryService _networkService;
    private readonly BridgeProxyClient _bridgeClient;
    private readonly MetricsRingBuffer _ringBuffer;
    private readonly SemaphoreSlim _heavyActionLock = new(1, 1);
    private readonly object _stateLock = new();

    private CancellationTokenSource? _cts;
    private Task? _pollTask;

    private DiskServerConfig _serverConfig;
    private PublicModsResponse _modsCache;
    private PublicBackupsResponse _backupsCache;
    private PublicStatusResponse _statusCache;

    private DateTime _lastDiskRefreshUtc = DateTime.MinValue;
    private DateTime _lastHistoryPushUtc = DateTime.MinValue;
    private int _consecutiveSoftFailures;
    private bool _wasLive;

    public CompanionStateCoordinator(
        WebCompanionOptions options,
        DiskDataReader diskReader,
        NetworkDiscoveryService networkService,
        BridgeProxyClient bridgeClient)
    {
        _options = options;
        _diskReader = diskReader;
        _networkService = networkService;
        _bridgeClient = bridgeClient;
        _ringBuffer = new MetricsRingBuffer(60);

        _serverConfig = _diskReader.ReadServerConfig();
        _modsCache = _diskReader.ReadModsReport();
        _backupsCache = _diskReader.ReadBackups(_serverConfig);
        _lastDiskRefreshUtc = DateTime.UtcNow;

        var net = _networkService.GetNetworkInfo(_serverConfig.Port, _options.Port);
        _statusCache = BuildOfflineStatus(_serverConfig, net, _modsCache, _backupsCache);
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _pollTask = Task.Run(() => PollLoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (_cts == null)
        {
            return;
        }

        _cts.Cancel();
        if (_pollTask != null)
        {
            try
            {
                await _pollTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Игнорируем отмену фонового опроса при остановке
            }
        }
    }

    public PublicStatusResponse GetStatusSnapshot()
    {
        lock (_stateLock)
        {
            return _statusCache;
        }
    }

    public PublicModsResponse GetModsSnapshot()
    {
        lock (_stateLock)
        {
            return _modsCache;
        }
    }

    public PublicBackupsResponse GetBackupsSnapshot()
    {
        lock (_stateLock)
        {
            return _backupsCache;
        }
    }

    public AdminLogsResponse GetLogs(string source, int lines)
    {
        var tokenToMask = _bridgeClient.GetCurrentBridgeToken();
        var logs = _diskReader.ReadLogTail(source, lines, tokenToMask);
        logs.Mode = GetStatusSnapshot().Mode;
        return logs;
    }

    public async Task<(int StatusCode, AdminActionResponse Body)> ExecuteAdminActionAsync(AdminActionRequest req, CancellationToken ct)
    {
        var action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(action))
        {
            return (400, ErrorAction(action, "action_required", "Поле action обязательно."));
        }

        string? sanitizedArg = null;
        bool isHeavy = false;

        switch (action)
        {
            case "save":
            case "gc":
                isHeavy = true;
                break;

            case "reload-lists":
                break;

            case "say":
                var rawMsg = (req.Message ?? req.Text ?? string.Empty).Trim();
                if (rawMsg.Length is < 1 or > 200)
                {
                    return (400, ErrorAction(action, "invalid_message", "Текст объявления должен быть от 1 до 200 символов."));
                }
                if (ContainsControlChars(rawMsg) || rawMsg.Contains('<') || rawMsg.Contains('>'))
                {
                    return (400, ErrorAction(action, "invalid_message", "Текст объявления содержит недопустимые символы."));
                }
                sanitizedArg = rawMsg;
                break;

            case "kick":
                var rawTarget = (req.Target ?? req.Player ?? string.Empty).Trim();
                if (rawTarget.Length is < 1 or > 64 || ContainsControlChars(rawTarget))
                {
                    return (400, ErrorAction(action, "invalid_target", "Некорректное имя или идентификатор игрока."));
                }
                sanitizedArg = rawTarget;
                break;

            case "command":
                var rawCmd = (req.Command ?? req.Message ?? string.Empty).Trim();
                if (rawCmd.Length is < 1 or > 256 || ContainsControlChars(rawCmd) || rawCmd.Contains(';'))
                {
                    return (400, ErrorAction(action, "invalid_command", "Команда содержит недопустимые символы или превышает 256 знаков."));
                }
                var firstVerb = rawCmd.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
                if (BlockedCommandVerbs.Contains(firstVerb))
                {
                    return (400, ErrorAction(action, "command_blocked", "Остановка сервера через веб-пульт запрещена (используйте основную панель)."));
                }
                if (!AllowedCommandVerbs.Contains(firstVerb))
                {
                    return (400, ErrorAction(action, "command_not_allowed", $"Команда '{firstVerb}' отсутствует в белом списке веб-пульта."));
                }
                sanitizedArg = rawCmd;
                break;

            default:
                return (400, ErrorAction(action, "unsupported_action", "Действие отсутствует в белом списке."));
        }

        if (isHeavy && !await _heavyActionLock.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return (409, ErrorAction(action, "action_in_progress", "Тяжёлая операция уже выполняется, дождитесь завершения."));
        }

        try
        {
            BridgeActionPayload bridgeResp = action switch
            {
                "save" => await _bridgeClient.PostActionAsync("/save", new { }, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false),
                "gc" => await _bridgeClient.PostActionAsync("/gc", new { }, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false),
                "reload-lists" => await _bridgeClient.PostActionAsync("/reload-lists", new { }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false),
                "say" => await _bridgeClient.PostActionAsync("/command", new { command = "say " + sanitizedArg }, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false),
                "command" => await _bridgeClient.PostActionAsync("/command", new { command = sanitizedArg }, TimeSpan.FromSeconds(25), ct).ConfigureAwait(false),
                "kick" => await _bridgeClient.PostActionAsync("/kick", new { target = sanitizedArg }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false),
                _ => new BridgeActionPayload { Ok = false, Error = "unsupported_action" }
            };

            if (!bridgeResp.Ok && (bridgeResp.Error is "bridge_unavailable" or "bridge_error"))
            {
                return (503, new AdminActionResponse
                {
                    Ok = false,
                    Mode = "offline",
                    Action = action,
                    Error = bridgeResp.Error,
                    Message = bridgeResp.Message ?? "Сервер выключен или мост недоступен."
                });
            }

            string summaryMsg = bridgeResp.Message ?? (bridgeResp.Ok ? "Команда выполнена." : (bridgeResp.Error ?? "Ошибка выполнения."));
            if (bridgeResp.Ok && action == "save" && bridgeResp.SaveNumber.HasValue)
            {
                summaryMsg = $"Мир {bridgeResp.WorldName} сохранён (#{bridgeResp.SaveNumber.Value}, {bridgeResp.DurationMs} мс)";
            }
            else if (bridgeResp.Ok && action == "gc" && bridgeResp.ManagedBeforeMb.HasValue && bridgeResp.ManagedAfterMb.HasValue)
            {
                summaryMsg = $"ОЗУ очищено: {bridgeResp.ManagedBeforeMb.Value:0} -> {bridgeResp.ManagedAfterMb.Value:0} МБ ({bridgeResp.DurationMs} мс)";
            }

            return (bridgeResp.Ok ? 200 : 502, new AdminActionResponse
            {
                Ok = bridgeResp.Ok,
                Mode = "live",
                Action = action,
                DurationMs = bridgeResp.DurationMs,
                Message = summaryMsg,
                Error = bridgeResp.Error,
                Output = bridgeResp.Output ?? new List<string>()
            });
        }
        finally
        {
            if (isHeavy)
            {
                _heavyActionLock.Release();
            }
        }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                if (now - _lastDiskRefreshUtc >= TimeSpan.FromSeconds(15))
                {
                    var cfg = _diskReader.ReadServerConfig();
                    var mods = _diskReader.ReadModsReport();
                    var backups = _diskReader.ReadBackups(cfg);
                    lock (_stateLock)
                    {
                        _serverConfig = cfg;
                        _modsCache = mods;
                        _backupsCache = backups;
                    }
                    _lastDiskRefreshUtc = now;
                }

                await PollLiveAsync(now, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Не роняем фоновый цикл при разовой ошибке I/O или сети
            }

            try
            {
                await Task.Delay(_options.PollIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PollLiveAsync(DateTime now, CancellationToken ct)
    {
        var result = await _bridgeClient.PollStatusAsync(ct).ConfigureAwait(false);
        var cfg = GetConfigCopy();
        var net = _networkService.GetNetworkInfo(cfg.Port, _options.Port);
        PublicModsResponse mods;
        PublicBackupsResponse backups;
        lock (_stateLock)
        {
            mods = _modsCache;
            backups = _backupsCache;
        }

        if (result.Connected && result.Status != null)
        {
            _consecutiveSoftFailures = 0;
            bool firstOnline = !_wasLive;
            _wasLive = true;

            var status = BuildLiveStatus(result, cfg, net, mods, backups);
            if (firstOnline || now - _lastHistoryPushUtc >= TimeSpan.FromSeconds(_options.HistoryIntervalSec))
            {
                _ringBuffer.Add(new MetricPoint
                {
                    TsUtc = now.ToString("O"),
                    Label = now.ToLocalTime().ToString("HH:mm"),
                    TickRate = status.Metrics.TickRate,
                    RamUsedMb = status.Metrics.RamUsedMb,
                    CpuPercent = status.Metrics.CpuPercent,
                    PlayerCount = status.Players.Count
                });
                _lastHistoryPushUtc = now;
                status.History = _ringBuffer.Snapshot();
            }

            lock (_stateLock)
            {
                _statusCache = status;
            }
            return;
        }

        // Анти-дребезг: одиночный таймаут при тяжёлом сохранении мира не переключает в offline
        if (!result.HardOffline && _wasLive && ++_consecutiveSoftFailures < 2)
        {
            return;
        }

        _consecutiveSoftFailures = 0;
        _wasLive = false;

        var offline = BuildOfflineStatus(cfg, net, mods, backups);
        if (now - _lastHistoryPushUtc >= TimeSpan.FromSeconds(_options.HistoryIntervalSec))
        {
            _ringBuffer.Add(new MetricPoint
            {
                TsUtc = now.ToString("O"),
                Label = now.ToLocalTime().ToString("HH:mm"),
                TickRate = 0,
                RamUsedMb = 0,
                CpuPercent = 0,
                PlayerCount = 0
            });
            _lastHistoryPushUtc = now;
            offline.History = _ringBuffer.Snapshot();
        }

        lock (_stateLock)
        {
            _statusCache = offline;
        }
    }

    private PublicStatusResponse BuildLiveStatus(
        BridgeStatusResult bridge,
        DiskServerConfig cfg,
        PublicNetworkInfo net,
        PublicModsResponse mods,
        PublicBackupsResponse backups)
    {
        var s = bridge.Status!;
        var lastBackup = backups.Backups.FirstOrDefault();

        // Жёсткий allowlist: только 4 поля на каждого игрока
        var players = (s.Players ?? new List<BridgePlayerPayload>())
            .Select(p => new PublicPlayerDto
            {
                Name = p.Name,
                Ping = p.Ping,
                IsAdmin = p.IsAdmin,
                IsReady = p.IsReady
            })
            .ToList();

        return new PublicStatusResponse
        {
            Ok = true,
            Mode = "live",
            BridgeConnected = true,
            ServerState = s.IsSaving ? "saving" : (s.WorldOpen ? "online" : "loading"),
            UpdatedUtc = DateTime.UtcNow.ToString("O"),
            Server = new PublicServerInfo
            {
                Name = string.IsNullOrWhiteSpace(s.ServerName) ? cfg.ServerName : s.ServerName,
                WorldName = string.IsNullOrWhiteSpace(s.WorldName) ? cfg.WorldName : s.WorldName,
                Port = cfg.Port,
                IsPublic = cfg.Public == 1,
                HasPassword = cfg.HasPassword,
                ValheimVersion = string.IsNullOrWhiteSpace(s.ValheimVersion) ? "1.0.32" : s.ValheimVersion,
                UptimeSec = s.UptimeSec,
                WorldOpen = s.WorldOpen,
                IsSaving = s.IsSaving,
                SaveIntervalMinutes = cfg.SaveIntervalMinutes,
                BackupIntervalMinutes = cfg.BackupIntervalMinutes,
                RamBudgetGb = cfg.RamBudgetGb
            },
            World = new PublicWorldInfo
            {
                Day = s.Day,
                DayFraction = Math.Round(s.DayFraction, 3),
                GameTime = s.GameTime,
                IsDay = s.IsDay,
                IsNight = s.IsNight,
                Environment = string.IsNullOrWhiteSpace(s.Environment) ? "Clear" : s.Environment,
                ActiveEvent = s.ActiveEvent ?? string.Empty,
                Preset = cfg.WorldPreset,
                Modifiers = new PublicWorldModifiers
                {
                    Combat = cfg.ModifierCombat,
                    DeathPenalty = cfg.ModifierDeathPenalty,
                    Resources = cfg.ModifierResources,
                    Raids = cfg.ModifierRaids,
                    Portals = cfg.ModifierPortals
                }
            },
            Metrics = new PublicMetricsInfo
            {
                TickRate = Math.Round(s.TickRate, 1),
                TickTimeMs = Math.Round(s.TickTimeMs, 1),
                MaxTickTimeMs = Math.Round(s.MaxTickTimeMs, 1),
                TickTarget = 50,
                CpuPercent = bridge.CpuPercent,
                RamUsedMb = bridge.RamUsedMb,
                RamBudgetMb = cfg.RamBudgetGb * 1024.0
            },
            Players = new PublicPlayersInfo
            {
                Count = players.Count,
                MaxPlayers = s.MaxPlayers > 0 ? s.MaxPlayers : 10,
                List = players
            },
            Network = net,
            Summary = new PublicSummaryInfo
            {
                ModsTotal = mods.Counts.Total,
                ModsServer = mods.Counts.Server,
                ModsClient = mods.Counts.Client,
                ModsIssues = mods.Counts.Issues,
                BackupsCount = backups.TotalCount,
                LastBackupUtc = lastBackup?.CreatedUtc ?? string.Empty,
                LastBackupLocal = lastBackup?.CreatedLocal ?? string.Empty,
                LastSyncLocal = mods.TimestampLocal
            },
            HistoryIntervalSec = _options.HistoryIntervalSec,
            History = _ringBuffer.Snapshot()
        };
    }

    private PublicStatusResponse BuildOfflineStatus(
        DiskServerConfig cfg,
        PublicNetworkInfo net,
        PublicModsResponse mods,
        PublicBackupsResponse backups)
    {
        var lastBackup = backups.Backups.FirstOrDefault();
        return new PublicStatusResponse
        {
            Ok = true,
            Mode = "offline",
            BridgeConnected = false,
            ServerState = "offline",
            UpdatedUtc = DateTime.UtcNow.ToString("O"),
            Server = new PublicServerInfo
            {
                Name = cfg.ServerName,
                WorldName = cfg.WorldName,
                Port = cfg.Port,
                IsPublic = cfg.Public == 1,
                HasPassword = cfg.HasPassword,
                ValheimVersion = "1.0.32",
                SaveIntervalMinutes = cfg.SaveIntervalMinutes,
                BackupIntervalMinutes = cfg.BackupIntervalMinutes,
                RamBudgetGb = cfg.RamBudgetGb
            },
            World = new PublicWorldInfo
            {
                Environment = "Unknown",
                Preset = cfg.WorldPreset,
                Modifiers = new PublicWorldModifiers
                {
                    Combat = cfg.ModifierCombat,
                    DeathPenalty = cfg.ModifierDeathPenalty,
                    Resources = cfg.ModifierResources,
                    Raids = cfg.ModifierRaids,
                    Portals = cfg.ModifierPortals
                }
            },
            Metrics = new PublicMetricsInfo
            {
                TickTarget = 50,
                RamBudgetMb = cfg.RamBudgetGb * 1024.0
            },
            Players = new PublicPlayersInfo
            {
                Count = 0,
                MaxPlayers = 10
            },
            Network = net,
            Summary = new PublicSummaryInfo
            {
                ModsTotal = mods.Counts.Total,
                ModsServer = mods.Counts.Server,
                ModsClient = mods.Counts.Client,
                ModsIssues = mods.Counts.Issues,
                BackupsCount = backups.TotalCount,
                LastBackupUtc = lastBackup?.CreatedUtc ?? string.Empty,
                LastBackupLocal = lastBackup?.CreatedLocal ?? string.Empty,
                LastSyncLocal = mods.TimestampLocal
            },
            HistoryIntervalSec = _options.HistoryIntervalSec,
            History = _ringBuffer.Snapshot()
        };
    }

    private DiskServerConfig GetConfigCopy()
    {
        lock (_stateLock)
        {
            return _serverConfig;
        }
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }
        return false;
    }

    private AdminActionResponse ErrorAction(string action, string error, string message)
    {
        return new AdminActionResponse
        {
            Ok = false,
            Mode = GetStatusSnapshot().Mode,
            Action = action,
            Error = error,
            Message = message
        };
    }

    public void Dispose()
    {
        _cts?.Dispose();
        _heavyActionLock.Dispose();
    }
}
