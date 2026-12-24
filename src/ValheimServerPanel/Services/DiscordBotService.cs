using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ValheimServerPanel.Models;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Текстовый канал Discord, доступный боту на одном из серверов.
    /// </summary>
    public sealed class DiscordTextChannelItem
    {
        public string GuildId { get; init; } = "";
        public string GuildName { get; init; } = "";
        public string ChannelId { get; init; } = "";
        public string ChannelName { get; init; } = "";
        public string CategoryName { get; init; } = "";
        public int Position { get; init; }

        public string DisplayLabel =>
            string.IsNullOrWhiteSpace(GuildName)
                ? $"#{ChannelName}"
                : $"{GuildName} -> #{ChannelName}";

        public override string ToString() => DisplayLabel;
    }

    /// <summary>
    /// Нативный Discord-Пульт на чистом .NET 8 (Gateway v10 + REST v10) без внешних NuGet.
    /// Работает только с интентом GUILDS: карточки с кнопками, приватные (ephemeral) /-команды
    /// и автоматическая ежедневная летопись дня (по умолчанию в 05:00).
    /// </summary>
    public sealed class DiscordBotService : IDisposable
    {
        private const string ApiBaseUrl = "https://discord.com/api/v10";
        private const string FallbackGatewayUrl = "wss://gateway.discord.gg/?v=10&encoding=json";
        // Только GUILDS (1): без GUILD_MESSAGES и без MESSAGE_CONTENT
        private const int GatewayIntents = 1;
        private const int MaxGatewayFrameBytes = 4 * 1024 * 1024;
        private const int MinSendIntervalMs = 750;
        private const int ChronicleCheckIntervalMs = 30000;
        private const int ChronicleHistoryMaxLines = 90;
        private const int AccentGoldColor = 0xC99A49; // 13212233
        private const int OnlineGreenColor = 0x22C55E;
        private const int WarnAmberColor = 0xE09F3E;
        private const int OfflineMutedColor = 0x596273;
        private const int EphemeralFlag = 64;
        private static readonly int[] ReconnectBackoffSeconds = { 3, 6, 12, 24, 60 };

        private static readonly JsonSerializerOptions ChronicleJsonReadOpts = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly JsonSerializerOptions ChronicleJsonWriteOpts = new()
        {
            WriteIndented = true
        };

        private static readonly JsonSerializerOptions ChronicleJsonCompactOpts = new()
        {
            WriteIndented = false
        };

        private readonly HttpClient _http;
        private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
        private readonly object _stateLock = new();
        private readonly object _chronicleFileLock = new();

        private DiscordBotConfig _config = new();
        private CancellationTokenSource? _runCts;
        private Task? _gatewayTask;
        private Task? _workerTask;
        private readonly record struct OutboundMessage(string Text, bool IsStatus);
        private Channel<OutboundMessage>? _outboundQueue;

        private Func<BridgeClient?>? _getBridgeClient;
        private Func<BridgeStatusResponse?>? _getLatestStatus;
        private Func<ServerConfig>? _getServerConfig;
        private Func<NetworkDiagnosticResult>? _getNetworkDiag;
        private Func<bool>? _isServerOnline;
        private string _toolsRoot = "";
        private Action<Action<DiscordBotConfig>>? _persistConfigMutation;
        private Func<string?>? _getWebCompanionUrl;

        private bool _isRunning;
        private bool _isConnected;
        private string _botUsername = "";
        private string _botUserId = "";
        private string _channelName = "";
        private string _statusText = "Остановлен";
        private string _lastError = "";

        private DateTime _lastSendUtc = DateTime.MinValue;
        private ChronicleSnapshot? _pendingRolloverSummary;
        private string _pendingRolloverDate = "";
        private DateTime _nextChronicleRetryUtc = DateTime.MinValue;
        private bool _disposed;

        public event Action? StateChanged;

        public bool IsRunning
        {
            get { lock (_stateLock) return _isRunning; }
        }

        public bool IsConnected
        {
            get { lock (_stateLock) return _isConnected; }
        }

        public string BotUsername
        {
            get { lock (_stateLock) return _botUsername; }
        }

        public string ChannelName
        {
            get { lock (_stateLock) return _channelName; }
        }

        public string StatusText
        {
            get { lock (_stateLock) return _statusText; }
        }

        public string LastError
        {
            get { lock (_stateLock) return _lastError; }
        }

        public DiscordBotService()
        {
            _http = new HttpClient
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("ValheimServerPanel/2.3.1");
        }

        public void AttachHostCallbacks(
            Func<BridgeClient?> getBridgeClient,
            Func<BridgeStatusResponse?> getLatestStatus,
            Func<ServerConfig> getServerConfig,
            Func<NetworkDiagnosticResult> getNetworkDiag,
            Func<bool> isServerOnline,
            string toolsRoot,
            Action<Action<DiscordBotConfig>> persistConfigMutation,
            Func<string?> getWebCompanionUrl)
        {
            lock (_stateLock)
            {
                _getBridgeClient = getBridgeClient;
                _getLatestStatus = getLatestStatus;
                _getServerConfig = getServerConfig;
                _getNetworkDiag = getNetworkDiag;
                _isServerOnline = isServerOnline;
                _toolsRoot = toolsRoot ?? "";
                _persistConfigMutation = persistConfigMutation;
                _getWebCompanionUrl = getWebCompanionUrl;
            }
        }

        /// <summary>
        /// Нормализует имя slash-команды или custom_id кнопки в каноническое действие пульта.
        /// </summary>
        public static string? ResolveInteractionAction(string? nameOrCustomId)
        {
            if (string.IsNullOrWhiteSpace(nameOrCustomId))
                return null;

            return nameOrCustomId.Trim().ToLowerInvariant() switch
            {
                "онлайн" or "online" or "vh_online" => "online",
                "статус" or "status" or "vh_status" => "status",
                "день" or "day" or "vh_day" => "day",
                "итоги" or "summary" or "vh_summary" => "summary",
                "вход" or "connect" or "vh_connect" => "connect",
                _ => null
            };
        }

        /// <summary>
        /// Формирует JSON-массив из 5 slash-команд пульта для регистрации на сервере Discord.
        /// </summary>
        public static string BuildSlashCommandsPayloadJson(bool useFallbackLatin = false)
        {
            var commands = new object[]
            {
                new
                {
                    type = 1,
                    name = useFallbackLatin ? "online" : "онлайн",
                    name_localizations = new { ru = "онлайн" },
                    description = "Кто сейчас играет на сервере (видно только вам)"
                },
                new
                {
                    type = 1,
                    name = useFallbackLatin ? "status" : "статус",
                    name_localizations = new { ru = "статус" },
                    description = "Состояние сервера, тикрейт и игровой день (видно только вам)"
                },
                new
                {
                    type = 1,
                    name = useFallbackLatin ? "day" : "день",
                    name_localizations = new { ru = "день" },
                    description = "Текущий игровой день и время суток (видно только вам)"
                },
                new
                {
                    type = 1,
                    name = useFallbackLatin ? "summary" : "итоги",
                    name_localizations = new { ru = "итоги" },
                    description = "Сводка за текущие сутки: онлайн, стройка, рейды (видно только вам)"
                },
                new
                {
                    type = 1,
                    name = useFallbackLatin ? "connect" : "вход",
                    name_localizations = new { ru = "вход" },
                    description = "Адрес ZeroTier, сеть и ссылка на веб-статус (видно только вам)"
                }
            };

            return JsonSerializer.Serialize(commands);
        }

        /// <summary>
        /// Формирует JSON-карточку постоянного пульта "Пульт сервера Valheim" с 5 кнопками в 2 рядах.
        /// </summary>
        public static string BuildControlPanelPayloadJson()
        {
            var payload = new
            {
                embeds = new object[]
                {
                    new
                    {
                        title = "Пульт сервера Valheim",
                        description = "Нажмите кнопку ниже или введите / команду - ответ появится лично для вас и исчезнет после просмотра, не засоряя чат.",
                        color = AccentGoldColor,
                        footer = new
                        {
                            text = "ValheimServerTools v2.3.1 · Личные исчезающие ответы"
                        }
                    }
                },
                components = new object[]
                {
                    new
                    {
                        type = 1,
                        components = new object[]
                        {
                            new { type = 2, style = 1, label = "Кто онлайн", custom_id = "vh_online" },
                            new { type = 2, style = 2, label = "Статус сервера", custom_id = "vh_status" },
                            new { type = 2, style = 2, label = "Игровой день", custom_id = "vh_day" }
                        }
                    },
                    new
                    {
                        type = 1,
                        components = new object[]
                        {
                            new { type = 2, style = 3, label = "Итоги за сутки", custom_id = "vh_summary" },
                            new { type = 2, style = 2, label = "Как зайти / IP", custom_id = "vh_connect" }
                        }
                    }
                }
            };

            return JsonSerializer.Serialize(payload);
        }

        /// <summary>
        /// Формирует JSON ответа на взаимодействие Discord (ephemeral, виден только нажавшему).
        /// </summary>
        public static string BuildEphemeralInteractionCallbackJson(object embed)
        {
            var payload = new
            {
                type = 4,
                data = new
                {
                    flags = EphemeralFlag,
                    embeds = new object[] { embed }
                }
            };

            return JsonSerializer.Serialize(payload);
        }

        /// <summary>
        /// Форматирует длительность онлайна в понятную строку на русском языке.
        /// </summary>
        public static string FormatHumanDuration(double totalSeconds)
        {
            if (totalSeconds < 60.0)
                return "< 1 мин";

            int totalMinutes = (int)Math.Round(totalSeconds / 60.0, MidpointRounding.AwayFromZero);
            int hours = totalMinutes / 60;
            int minutes = totalMinutes % 60;

            if (hours <= 0)
                return $"{minutes} мин";
            if (minutes <= 0)
                return $"{hours} ч";
            return $"{hours} ч {minutes} мин";
        }

        /// <summary>
        /// Проверяет, пустая ли суточная летопись (никто не заходил, не было рейдов, смертей, боссов и изменений мира).
        /// </summary>
        public static bool IsChronicleEmpty(ChronicleSnapshot? snap)
        {
            if (snap == null)
                return true;

            bool hasPlayers = snap.Players != null &&
                snap.Players.Any(p => p.TotalOnlineSeconds > 0 || p.SessionsCount > 0);
            if (hasPlayers)
                return false;

            if (snap.RaidsCount > 0 || (snap.RaidsList != null && snap.RaidsList.Count > 0))
                return false;

            if (snap.TotalDeaths > 0)
                return false;

            if (snap.NewBossesDefeated != null && snap.NewBossesDefeated.Count > 0)
                return false;

            if (snap.Deltas != null && (
                snap.Deltas.BuiltPiecesDelta != 0 ||
                snap.Deltas.ContainersDelta != 0 ||
                snap.Deltas.PortalsDelta != 0 ||
                snap.Deltas.ShipsDelta != 0 ||
                snap.Deltas.PlantsDelta != 0 ||
                snap.Deltas.TotalObjectsDelta != 0))
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Определяет, пора ли выполнить ежедневную сводку летописи для текущего локального времени.
        /// </summary>
        public static bool ShouldTriggerDailySummary(
            DateTime nowLocal,
            string? timeHHmm,
            string? lastSummaryDateYmd,
            bool enabled)
        {
            if (!enabled)
                return false;

            string todayYmd = nowLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (string.Equals((lastSummaryDateYmd ?? "").Trim(), todayYmd, StringComparison.Ordinal))
                return false;

            TimeSpan scheduledTime = SchedulerService.ParseDailyTime(timeHHmm);
            return nowLocal.TimeOfDay >= scheduledTime;
        }

        /// <summary>
        /// Строит объект Embed для ежедневной летописи дня (без нулевых строк в дельтах).
        /// </summary>
        public static object BuildDailyChronicleEmbed(ChronicleSnapshot snap, bool isPreview = false)
        {
            snap ??= new ChronicleSnapshot();
            string dateLabel = FormatChronicleDateLabel(snap.LocalDate);
            string title = isPreview
                ? $"Летопись Вальхейма - итоги за {dateLabel} (промежуточная сводка)"
                : $"Летопись Вальхейма - итоги за {dateLabel}";

            // Поле 1: Кто был в мире
            var playersLines = new List<string>();
            var activePlayers = (snap.Players ?? new List<ChroniclePlayerEntry>())
                .Where(p => !string.IsNullOrWhiteSpace(p.Name) && (p.TotalOnlineSeconds > 0 || p.SessionsCount > 0))
                .OrderByDescending(p => p.TotalOnlineSeconds)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (activePlayers.Count > 0)
            {
                foreach (var p in activePlayers.Take(20))
                {
                    string safeName = NeutralizeMentions(CleanSingleLine(p.Name, 40, "Викинг"));
                    string dur = FormatHumanDuration(p.TotalOnlineSeconds);
                    playersLines.Add($"• {safeName} - {dur}");
                }
                if (activePlayers.Count > 20)
                    playersLines.Add($"• и ещё игроков: {activePlayers.Count - 20}");
            }
            else
            {
                playersLines.Add("За сутки никто не заходил в мир.");
            }

            string maxText = snap.MaxPlayers > 0 ? $" из {snap.MaxPlayers}" : "";
            string peakTimeText = !string.IsNullOrWhiteSpace(snap.PeakOnlineLocalTime)
                ? $" в {snap.PeakOnlineLocalTime.Trim()}"
                : "";
            playersLines.Add($"Пик онлайна: {snap.PeakOnlineCount}{maxText}{peakTimeText}");

            // Поле 2: Мир и база за сутки (только ненулевые дельты!)
            var worldLines = new List<string>();
            if (snap.GameDayCurrent > 0)
            {
                int startDay = snap.GameDayStart > 0 ? snap.GameDayStart : snap.GameDayCurrent;
                int passed = snap.GameDaysPassed > 0
                    ? snap.GameDaysPassed
                    : Math.Max(0, snap.GameDayCurrent - startDay);
                worldLines.Add($"Прожито игровых дней: {passed} (День {startDay} -> День {snap.GameDayCurrent})");
            }

            if (snap.Deltas != null)
            {
                AppendDeltaLine(worldLines, snap.Deltas.BuiltPiecesDelta, "Новых элементов базы", "Элементы базы: изменение");
                AppendDeltaLine(worldLines, snap.Deltas.ContainersDelta, "Новых сундуков и бочек", "Сундуки и бочки: изменение");
                AppendDeltaLine(worldLines, snap.Deltas.PortalsDelta, "Новых порталов", "Порталы: изменение");
                AppendDeltaLine(worldLines, snap.Deltas.ShipsDelta, "Построено кораблей", "Корабли: изменение");
                AppendDeltaLine(worldLines, snap.Deltas.PlantsDelta, "Посажено растений и саженцев", "Посадки и саженцы: изменение");
            }

            if (worldLines.Count == 0)
                worldLines.Add("Заметных изменений построек за сутки не зафиксировано.");

            // Поле 3: Приключения и испытания
            var adventureLines = new List<string>();
            int raidsCount = snap.RaidsCount > 0 ? snap.RaidsCount : (snap.RaidsList?.Count ?? 0);
            if (raidsCount > 0)
            {
                adventureLines.Add($"Отражено рейдов: {raidsCount}");
                if (snap.RaidsList != null && snap.RaidsList.Count > 0)
                {
                    var groupedRaids = snap.RaidsList
                        .Select(r => NeutralizeMentions(CleanSingleLine(r, 80, "Рейд")))
                        .Where(r => !string.IsNullOrEmpty(r))
                        .GroupBy(r => r, StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.Count() > 1 ? $"{g.Key} x{g.Count()}" : g.Key)
                        .Take(10);
                    adventureLines.Add(string.Join(", ", groupedRaids));
                }
            }

            if (snap.NewBossesDefeated != null && snap.NewBossesDefeated.Count > 0)
            {
                var bosses = snap.NewBossesDefeated
                    .Select(b => NeutralizeMentions(CleanSingleLine(b, 60, "")))
                    .Where(b => !string.IsNullOrEmpty(b));
                string bossLine = string.Join(", ", bosses);
                if (!string.IsNullOrEmpty(bossLine))
                    adventureLines.Add($"Побеждены новые боссы: {bossLine}");
            }

            if (snap.TotalDeaths > 0)
            {
                var deathLine = new StringBuilder($"Падений в бою: {snap.TotalDeaths}");
                if (snap.DeathsByPlayer != null && snap.DeathsByPlayer.Count > 0)
                {
                    var byPlayer = snap.DeathsByPlayer
                        .Where(kv => kv.Value > 0 && !string.IsNullOrWhiteSpace(kv.Key))
                        .OrderByDescending(kv => kv.Value)
                        .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                        .Take(10)
                        .Select(kv => $"{NeutralizeMentions(CleanSingleLine(kv.Key, 32, "Викинг"))}: {kv.Value}");
                    string joined = string.Join(", ", byPlayer);
                    if (!string.IsNullOrEmpty(joined))
                        deathLine.Append($" ({joined})");
                }
                adventureLines.Add(deathLine.ToString());
            }

            if (adventureLines.Count == 0)
                adventureLines.Add("Спокойные сутки без рейдов и потерь.");

            string footerText = isPreview
                ? "Предпросмотр текущих суток (счётчики не сброшены)"
                : "ValheimServerTools v2.3.1 · Ежедневная летопись";

            return new
            {
                title = title,
                color = AccentGoldColor,
                fields = new object[]
                {
                    new { name = "Кто был в мире", value = string.Join("\n", playersLines), inline = false },
                    new { name = "Мир и база за сутки", value = string.Join("\n", worldLines), inline = false },
                    new { name = "Приключения и испытания", value = string.Join("\n", adventureLines), inline = false }
                },
                footer = new { text = footerText }
            };
        }

        /// <summary>
        /// Формирует JSON-тело сообщения с Embed-летописью для отправки в канал Discord.
        /// </summary>
        public static string BuildDailyChronicleMessageJson(ChronicleSnapshot snap, bool isPreview = false)
        {
            object embed = BuildDailyChronicleEmbed(snap, isPreview);
            return JsonSerializer.Serialize(new { embeds = new object[] { embed } });
        }

        private static void AppendDeltaLine(List<string> target, int delta, string positiveLabel, string negativeLabel)
        {
            if (delta > 0)
                target.Add($"{positiveLabel}: +{delta}");
            else if (delta < 0)
                target.Add($"{negativeLabel}: {delta}");
        }

        private static string FormatChronicleDateLabel(string? rawLocalDate)
        {
            string s = (rawLocalDate ?? "").Trim();
            if (!string.IsNullOrEmpty(s) &&
                DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
            {
                return parsed.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
            }
            if (!string.IsNullOrEmpty(s))
                return s;
            return DateTime.Now.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Проверяет формат токена Discord-бота до обращения к API:
        /// очищает пробелы, кавычки и префикс "Bot ", ловит ошибочно вставленный Public Key (64 hex)
        /// или Application/Client ID (17-20 цифр).
        /// </summary>
        public static (bool IsValid, string CleanToken, string? ErrorMessage) ValidateTokenFormat(string? raw)
        {
            string clean = NormalizeToken(raw);
            if (string.IsNullOrEmpty(clean))
                return (false, "", "Сначала вставьте токен со вкладки Bot -> Reset Token.");

            if (clean.Length == 64 && !clean.Contains('.') && IsHexString(clean))
            {
                return (false, clean,
                    "Вы вставили Public Key с первой вкладки вместо токена. Слева на сайте Discord откройте вкладку Bot (с иконкой робота) и нажмите Reset Token.");
            }

            if (clean.Length is >= 17 and <= 20 && IsAllDigits(clean))
            {
                return (false, clean,
                    "Вы вставили ID приложения вместо токена. Откройте слева вкладку Bot и нажмите Reset Token.");
            }

            return (true, clean, null);
        }

        /// <summary>
        /// Извлекает Bot/Application ID из первой части Discord-токена (Base64 до первой точки).
        /// </summary>
        public static string? ExtractBotIdFromToken(string? raw)
        {
            var (isValid, clean, _) = ValidateTokenFormat(raw);
            if (!isValid) return null;

            int dotIdx = clean.IndexOf('.');
            if (dotIdx <= 0) return null;

            string part = clean[..dotIdx].Replace('-', '+').Replace('_', '/');
            int pad = (4 - (part.Length % 4)) % 4;
            if (pad > 0) part += new string('=', pad);

            try
            {
                byte[] bytes = Convert.FromBase64String(part);
                string decoded = Encoding.UTF8.GetString(bytes).Trim();
                return IsValidSnowflake(decoded) ? decoded : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Строит ссылку приглашения бота с правами для пульта и slash-команд (bot + applications.commands, permissions=84992).
        /// </summary>
        public static string BuildBotInviteUrl(string botId)
        {
            return $"https://discord.com/oauth2/authorize?client_id={(botId ?? "").Trim()}&scope=bot%20applications.commands&permissions=84992";
        }

        /// <summary>
        /// Получает имя бота, его ID, список серверов и доступных текстовых чатов (GUILD_TEXT, type == 0).
        /// </summary>
        public async Task<(bool Ok, string BotId, string BotName, int GuildCount, List<DiscordTextChannelItem> Channels, string Message)> FetchAccessibleTextChannelsAsync(
            string token,
            CancellationToken ct = default)
        {
            var validation = ValidateTokenFormat(token);
            if (!validation.IsValid)
                return (false, "", "", 0, new List<DiscordTextChannelItem>(), validation.ErrorMessage ?? "Неверный формат токена.");

            string cleanToken = validation.CleanToken;
            var result = new List<DiscordTextChannelItem>();

            try
            {
                using var meCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                meCts.CancelAfter(TimeSpan.FromSeconds(10));
                using var meReq = CreateDiscordRequest(HttpMethod.Get, $"{ApiBaseUrl}/users/@me", cleanToken);
                using var meResp = await _http.SendAsync(meReq, meCts.Token).ConfigureAwait(false);
                if (!meResp.IsSuccessStatusCode)
                    return (false, "", "", 0, result, FormatHttpError(meResp.StatusCode, isChannelRequest: false));

                string meBody = await meResp.Content.ReadAsStringAsync(meCts.Token).ConfigureAwait(false);
                string botName = ParseBotUsername(meBody);
                string botId = ParseJsonId(meBody);

                using var gCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                gCts.CancelAfter(TimeSpan.FromSeconds(10));
                using var gReq = CreateDiscordRequest(HttpMethod.Get, $"{ApiBaseUrl}/users/@me/guilds", cleanToken);
                using var gResp = await _http.SendAsync(gReq, gCts.Token).ConfigureAwait(false);
                if (!gResp.IsSuccessStatusCode)
                    return (false, botId, botName, 0, result, FormatHttpError(gResp.StatusCode, isChannelRequest: false));

                string gBody = await gResp.Content.ReadAsStringAsync(gCts.Token).ConfigureAwait(false);
                var guilds = new List<(string Id, string Name)>();
                using (var gDoc = JsonDocument.Parse(gBody))
                {
                    if (gDoc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var gEl in gDoc.RootElement.EnumerateArray())
                        {
                            string gid = GetJsonString(gEl, "id");
                            string gname = GetJsonString(gEl, "name");
                            if (!string.IsNullOrWhiteSpace(gid))
                                guilds.Add((gid, string.IsNullOrWhiteSpace(gname) ? "Сервер Discord" : gname));
                        }
                    }
                }

                if (guilds.Count == 0)
                {
                    return (true, botId, botName, 0, result,
                        $"Токен верный (бот {botName}), но он ещё не добавлен ни на один сервер Discord. Нажмите кнопку 'Пригласить бота на сервер' выше, выберите ваш сервер и нажмите 'Обновить чаты'.");
                }

                foreach (var (guildId, guildName) in guilds)
                {
                    ct.ThrowIfCancellationRequested();
                    using var chCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    chCts.CancelAfter(TimeSpan.FromSeconds(10));
                    using var chReq = CreateDiscordRequest(HttpMethod.Get, $"{ApiBaseUrl}/guilds/{guildId}/channels", cleanToken);
                    using var chResp = await _http.SendAsync(chReq, chCts.Token).ConfigureAwait(false);
                    if (!chResp.IsSuccessStatusCode)
                        continue;

                    string chBody = await chResp.Content.ReadAsStringAsync(chCts.Token).ConfigureAwait(false);
                    using var chDoc = JsonDocument.Parse(chBody);
                    if (chDoc.RootElement.ValueKind != JsonValueKind.Array)
                        continue;

                    var categories = new Dictionary<string, (string Name, int Position)>(StringComparer.Ordinal);
                    var rawTextChannels = new List<(string Id, string Name, string ParentId, int Position)>();

                    foreach (var el in chDoc.RootElement.EnumerateArray())
                    {
                        int type = GetJsonInt(el, "type", -1);
                        string id = GetJsonString(el, "id");
                        string name = GetJsonString(el, "name");
                        int pos = GetJsonInt(el, "position", 0);
                        string parentId = GetJsonString(el, "parent_id");

                        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                            continue;

                        if (type == 4)
                            categories[id] = (name, pos);
                        else if (type == 0)
                            rawTextChannels.Add((id, name, parentId, pos));
                    }

                    var sorted = rawTextChannels
                        .OrderBy(c => string.IsNullOrEmpty(c.ParentId) ? -1 : (categories.TryGetValue(c.ParentId, out var cat) ? cat.Position : int.MaxValue))
                        .ThenBy(c => c.ParentId ?? "", StringComparer.Ordinal)
                        .ThenBy(c => c.Position)
                        .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase);

                    foreach (var c in sorted)
                    {
                        string catName = !string.IsNullOrEmpty(c.ParentId) && categories.TryGetValue(c.ParentId, out var cat)
                            ? cat.Name
                            : "";
                        result.Add(new DiscordTextChannelItem
                        {
                            GuildId = guildId,
                            GuildName = guildName,
                            ChannelId = c.Id,
                            ChannelName = c.Name,
                            CategoryName = catName,
                            Position = c.Position
                        });
                    }
                }

                if (result.Count == 0)
                {
                    return (true, botId, botName, guilds.Count, result,
                        $"Бот {botName} добавлен на сервер, но не видит текстовых чатов. Проверьте права бота (просмотр каналов) на сервере Discord.");
                }

                return (true, botId, botName, guilds.Count, result,
                    $"Найдено чатов: {result.Count} (серверов: {guilds.Count}). Выберите нужный #чат из списка выше.");
            }
            catch (OperationCanceledException)
            {
                return (false, "", "", 0, result, "Таймаут обращения к Discord API. Проверьте интернет-соединение.");
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("DiscordBot", ex, "FetchAccessibleTextChannelsAsync");
                return (false, "", "", 0, result, $"Ошибка загрузки чатов Discord: {SanitizeMessage(ex.Message, cleanToken)}");
            }
        }

        /// <summary>
        /// Регистрирует 5 slash-команд пульта на указанном сервере Discord с автоматическим латинским фолбэком.
        /// </summary>
        public async Task<(bool Ok, bool UsedFallback, string Message)> RegisterGuildSlashCommandsAsync(
            string token,
            string appId,
            string guildId,
            CancellationToken ct = default)
        {
            string cleanToken = NormalizeToken(token);
            string cleanAppId = (appId ?? "").Trim();
            string cleanGuildId = (guildId ?? "").Trim();

            if (!IsValidSnowflake(cleanAppId) || !IsValidSnowflake(cleanGuildId))
                return (false, false, "Не указан ID приложения или сервера Discord для регистрации / команд.");

            string url = $"{ApiBaseUrl}/applications/{cleanAppId}/guilds/{cleanGuildId}/commands";

            try
            {
                string primaryPayload = BuildSlashCommandsPayloadJson(useFallbackLatin: false);
                var (status, body) = await PutJsonAsync(url, cleanToken, primaryPayload, ct).ConfigureAwait(false);
                if (status == HttpStatusCode.OK || status == HttpStatusCode.Created)
                {
                    PanelDiagLog.Info("DiscordBot", $"Slash-команды зарегистрированы на сервере {cleanGuildId} (кириллица).");
                    return (true, false, "Команды /онлайн, /статус, /день, /итоги, /вход зарегистрированы.");
                }

                int code = (int)status;
                if (code >= 400 && code < 500)
                {
                    PanelDiagLog.Warn("DiscordBot", $"Регистрация slash-команд вернула HTTP {code}: {SanitizeMessage(body, cleanToken)}. Пробую латинский фолбэк.");
                    string fallbackPayload = BuildSlashCommandsPayloadJson(useFallbackLatin: true);
                    var (fbStatus, fbBody) = await PutJsonAsync(url, cleanToken, fallbackPayload, ct).ConfigureAwait(false);
                    if (fbStatus == HttpStatusCode.OK || fbStatus == HttpStatusCode.Created)
                    {
                        PanelDiagLog.Info("DiscordBot", $"Slash-команды зарегистрированы на сервере {cleanGuildId} (латиница + ru локализация).");
                        return (true, true, "Команды / зарегистрированы (резервная схема с русской локализацией).");
                    }

                    string fbErr = $"Ошибка регистрации / команд: HTTP {(int)fbStatus} ({SanitizeMessage(fbBody, cleanToken)}).";
                    PanelDiagLog.Warn("DiscordBot", fbErr);
                    return (false, true, fbErr);
                }

                return (false, false, FormatHttpError(status, isChannelRequest: false));
            }
            catch (OperationCanceledException)
            {
                return (false, false, "Таймаут регистрации / команд в Discord.");
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("DiscordBot", ex, "RegisterGuildSlashCommandsAsync");
                return (false, false, $"Ошибка регистрации / команд: {SanitizeMessage(ex.Message, cleanToken)}");
            }
        }

        /// <summary>
        /// Проверяет токен, канал и сразу регистрирует slash-команды на сервере Discord.
        /// </summary>
        public async Task<(bool Ok, string BotName, string ChannelName, string GuildId, string Message)> VerifyConnectionAsync(
            string token,
            string channelId,
            CancellationToken ct = default)
        {
            var validation = ValidateTokenFormat(token);
            if (!validation.IsValid)
                return (false, "", "", "", validation.ErrorMessage ?? "Укажите токен бота Discord.");

            string cleanToken = validation.CleanToken;
            string cleanChannelId = (channelId ?? "").Trim();

            if (!IsValidSnowflake(cleanChannelId))
                return (false, "", "", "", "Выберите текстовый чат из списка или укажите числовой ID канала.");

            try
            {
                using var meCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                meCts.CancelAfter(TimeSpan.FromSeconds(10));
                using var meReq = CreateDiscordRequest(HttpMethod.Get, $"{ApiBaseUrl}/users/@me", cleanToken);
                using var meResp = await _http.SendAsync(meReq, meCts.Token).ConfigureAwait(false);
                if (!meResp.IsSuccessStatusCode)
                    return (false, "", "", "", FormatHttpError(meResp.StatusCode, isChannelRequest: false));

                string meBody = await meResp.Content.ReadAsStringAsync(meCts.Token).ConfigureAwait(false);
                string botName = ParseBotUsername(meBody);
                string botId = ParseJsonId(meBody);

                using var chCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                chCts.CancelAfter(TimeSpan.FromSeconds(10));
                using var chReq = CreateDiscordRequest(HttpMethod.Get, $"{ApiBaseUrl}/channels/{cleanChannelId}", cleanToken);
                using var chResp = await _http.SendAsync(chReq, chCts.Token).ConfigureAwait(false);
                if (!chResp.IsSuccessStatusCode)
                    return (false, botName, "", "", FormatHttpError(chResp.StatusCode, isChannelRequest: true));

                string chBody = await chResp.Content.ReadAsStringAsync(chCts.Token).ConfigureAwait(false);
                var (chName, guildId) = ParseChannelInfo(chBody, cleanChannelId);

                if (IsValidSnowflake(guildId))
                    PersistConfigField(c => c.DiscordGuildId = guildId);

                string cmdNote = "";
                if (IsValidSnowflake(botId) && IsValidSnowflake(guildId))
                {
                    var reg = await RegisterGuildSlashCommandsAsync(cleanToken, botId, guildId, ct).ConfigureAwait(false);
                    cmdNote = reg.Ok
                        ? " / команды зарегистрированы."
                        : $" (предупреждение: {reg.Message})";
                }

                return (true, botName, chName, guildId, $"Подключение проверено: {botName} -> #{chName}.{cmdNote}");
            }
            catch (OperationCanceledException)
            {
                return (false, "", "", "", "Таймаут обращения к Discord API. Проверьте интернет-соединение.");
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("DiscordBot", ex, "VerifyConnectionAsync");
                return (false, "", "", "", $"Ошибка проверки Discord: {SanitizeMessage(ex.Message, cleanToken)}");
            }
        }

        /// <summary>
        /// Публикует или обновляет постоянную карточку "Пульт сервера Valheim" с кнопками в указанном канале.
        /// </summary>
        public async Task<(bool Ok, string MessageId, bool UpdatedExisting, string Message)> PostOrUpdateControlPanelAsync(
            string token,
            string channelId,
            string? existingMessageId = null,
            string? existingChannelId = null,
            CancellationToken ct = default)
        {
            var validation = ValidateTokenFormat(token);
            if (!validation.IsValid)
                return (false, "", false, validation.ErrorMessage ?? "Проверьте токен бота Discord.");

            string cleanToken = validation.CleanToken;
            string cleanChannelId = (channelId ?? "").Trim();
            if (!IsValidSnowflake(cleanChannelId))
                return (false, "", false, "Выберите текстовый чат из списка или укажите числовой ID канала.");

            string payload = BuildControlPanelPayloadJson();
            string prevMsgId = (existingMessageId ?? "").Trim();
            string prevChId = (existingChannelId ?? "").Trim();

            try
            {
                // Если карточка уже публиковалась в этом же канале - пытаемся обновить её через PATCH
                if (IsValidSnowflake(prevMsgId) && string.Equals(prevChId, cleanChannelId, StringComparison.Ordinal))
                {
                    using var patchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    patchCts.CancelAfter(TimeSpan.FromSeconds(12));
                    using var patchReq = CreateDiscordRequest(HttpMethod.Patch, $"{ApiBaseUrl}/channels/{cleanChannelId}/messages/{prevMsgId}", cleanToken);
                    patchReq.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                    using var patchResp = await _http.SendAsync(patchReq, patchCts.Token).ConfigureAwait(false);

                    if (patchResp.IsSuccessStatusCode)
                    {
                        string patchBody = await patchResp.Content.ReadAsStringAsync(patchCts.Token).ConfigureAwait(false);
                        string updatedId = ParseJsonId(patchBody);
                        if (string.IsNullOrEmpty(updatedId)) updatedId = prevMsgId;

                        string guildId = await TryFetchChannelGuildIdAsync(cleanToken, cleanChannelId, ct).ConfigureAwait(false);
                        PersistConfigField(c =>
                        {
                            c.DiscordControlPanelMessageId = updatedId;
                            c.DiscordControlPanelChannelId = cleanChannelId;
                            if (IsValidSnowflake(guildId))
                                c.DiscordGuildId = guildId;
                        });

                        return (true, updatedId, true, "Карточка пульта обновлена в канале Discord.");
                    }

                    if (patchResp.StatusCode != HttpStatusCode.NotFound)
                        return (false, "", false, FormatHttpError(patchResp.StatusCode, isChannelRequest: true));
                }

                // Создаём новое сообщение с кнопками
                using var postCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                postCts.CancelAfter(TimeSpan.FromSeconds(12));
                using var postReq = CreateDiscordRequest(HttpMethod.Post, $"{ApiBaseUrl}/channels/{cleanChannelId}/messages", cleanToken);
                postReq.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var postResp = await _http.SendAsync(postReq, postCts.Token).ConfigureAwait(false);

                if (!postResp.IsSuccessStatusCode)
                    return (false, "", false, FormatHttpError(postResp.StatusCode, isChannelRequest: true));

                string postBody = await postResp.Content.ReadAsStringAsync(postCts.Token).ConfigureAwait(false);
                string newId = ParseJsonId(postBody);
                string resolvedGuildId = await TryFetchChannelGuildIdAsync(cleanToken, cleanChannelId, ct).ConfigureAwait(false);

                if (IsValidSnowflake(newId))
                {
                    PersistConfigField(c =>
                    {
                        c.DiscordControlPanelMessageId = newId;
                        c.DiscordControlPanelChannelId = cleanChannelId;
                        if (IsValidSnowflake(resolvedGuildId))
                            c.DiscordGuildId = resolvedGuildId;
                    });
                }

                return (true, newId, false, "Карточка \"Пульт сервера Valheim\" опубликована в канале Discord.");
            }
            catch (OperationCanceledException)
            {
                return (false, "", false, "Таймаут публикации пульта в Discord.");
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("DiscordBot", ex, "PostOrUpdateControlPanelAsync");
                return (false, "", false, $"Ошибка публикации пульта: {SanitizeMessage(ex.Message, cleanToken)}");
            }
        }

        /// <summary>
        /// Отправляет промежуточную летопись текущих суток (без сброса счётчиков).
        /// </summary>
        public async Task<(bool Ok, string Message)> SendCurrentChroniclePreviewAsync(
            string token,
            string channelId,
            CancellationToken ct = default)
        {
            var validation = ValidateTokenFormat(token);
            if (!validation.IsValid)
                return (false, validation.ErrorMessage ?? "Проверьте токен бота Discord.");

            string cleanToken = validation.CleanToken;
            string cleanChannelId = (channelId ?? "").Trim();
            if (!IsValidSnowflake(cleanChannelId))
                return (false, "Выберите текстовый чат из списка или укажите числовой ID канала.");

            try
            {
                ChronicleSnapshot? snap = await FetchCurrentChronicleSnapshotAsync(timeoutMs: 3500, ct).ConfigureAwait(false);
                snap ??= CreateEmptyChronicleSnapshot(DateTime.Now);

                string payload = BuildDailyChronicleMessageJson(snap, isPreview: true);
                bool sent = await SendPayloadToDiscordWithRateLimitAsync(cleanToken, cleanChannelId, payload, ct).ConfigureAwait(false);
                if (sent)
                    return (true, "Промежуточная летопись текущих суток отправлена в Discord (счётчики не сброшены).");

                return (false, "Не удалось отправить летопись в Discord. Проверьте права бота в канале.");
            }
            catch (OperationCanceledException)
            {
                return (false, "Таймаут отправки летописи в Discord.");
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("DiscordBot", ex, "SendCurrentChroniclePreviewAsync");
                return (false, $"Ошибка отправки летописи: {SanitizeMessage(ex.Message, cleanToken)}");
            }
        }

        public async Task<(bool Ok, string Message)> SendTestMessageAsync(
            string token,
            string channelId,
            CancellationToken ct = default)
        {
            var validation = ValidateTokenFormat(token);
            if (!validation.IsValid)
                return (false, validation.ErrorMessage ?? "Укажите токен бота Discord.");

            string cleanToken = validation.CleanToken;
            string cleanChannelId = (channelId ?? "").Trim();

            if (!IsValidSnowflake(cleanChannelId))
                return (false, "Выберите текстовый чат из списка или укажите числовой ID канала.");

            const string testText = "Тестовое сообщение от Valheim Server Panel v2.3.1: связь с каналом Discord настроена.";
            try
            {
                string json = JsonSerializer.Serialize(new { content = testText });
                bool ok = await SendPayloadToDiscordWithRateLimitAsync(cleanToken, cleanChannelId, json, ct).ConfigureAwait(false);
                return ok
                    ? (true, "Тестовое сообщение отправлено в канал Discord.")
                    : (false, "Не удалось отправить тестовое сообщение. Проверьте права бота.");
            }
            catch (OperationCanceledException)
            {
                return (false, "Таймаут отправки тестового сообщения в Discord.");
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("DiscordBot", ex, "SendTestMessageAsync");
                return (false, $"Ошибка отправки в Discord: {SanitizeMessage(ex.Message, cleanToken)}");
            }
        }

        public async Task StartAsync(DiscordBotConfig cfg)
        {
            ThrowIfDisposed();
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopCoreAsync().ConfigureAwait(false);

                DiscordBotConfig snapshot = (cfg ?? new DiscordBotConfig()).Clone();
                snapshot.DiscordBotTokenProtected = NormalizeToken(snapshot.DiscordBotTokenProtected);
                snapshot.DiscordChannelId = (snapshot.DiscordChannelId ?? "").Trim();
                snapshot.DiscordGuildId = (snapshot.DiscordGuildId ?? "").Trim();

                lock (_stateLock)
                {
                    _config = snapshot;
                }

                if (!snapshot.DiscordBotEnabled)
                {
                    SetState(running: false, connected: false, statusText: "Выключен", lastError: "");
                    return;
                }

                var tokenCheck = ValidateTokenFormat(snapshot.DiscordBotTokenProtected);
                if (!tokenCheck.IsValid)
                {
                    SetState(running: false, connected: false, statusText: "Не настроен: проверь токен", lastError: tokenCheck.ErrorMessage ?? "Неверный токен бота.");
                    return;
                }
                snapshot.DiscordBotTokenProtected = tokenCheck.CleanToken;

                if (!IsValidSnowflake(snapshot.DiscordChannelId))
                {
                    SetState(running: false, connected: false, statusText: "Не настроен: выбери чат", lastError: "Выберите текстовый чат из списка или укажите ID канала.");
                    return;
                }

                var cts = new CancellationTokenSource();
                var queue = Channel.CreateBounded<OutboundMessage>(new BoundedChannelOptions(120)
                {
                    FullMode = BoundedChannelFullMode.DropOldest,
                    SingleReader = true,
                    SingleWriter = false
                });

                _runCts = cts;
                _outboundQueue = queue;

                SetState(running: true, connected: false, statusText: "Подключение к Discord...", lastError: "");
                PanelDiagLog.Info("DiscordBot", "Запуск Discord-Пульта v2.3.1 (только интент GUILDS).");

                CancellationToken token = cts.Token;
                _gatewayTask = Task.Run(() => RunGatewayLoopAsync(snapshot, token), token);
                _workerTask = Task.Run(() => Task.WhenAll(
                    RunOutboundSenderLoopAsync(snapshot, queue.Reader, token),
                    RunDailyChronicleLoopAsync(token)), token);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public async Task StopAsync()
        {
            await _lifecycleLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        public void UpdateConfig(DiscordBotConfig cfg)
        {
            if (_disposed) return;

            DiscordBotConfig next = (cfg ?? new DiscordBotConfig()).Clone();
            next.DiscordBotTokenProtected = NormalizeToken(next.DiscordBotTokenProtected);
            next.DiscordChannelId = (next.DiscordChannelId ?? "").Trim();
            next.DiscordGuildId = (next.DiscordGuildId ?? "").Trim();

            bool needsRestart = false;
            bool shouldStop = false;

            lock (_stateLock)
            {
                bool running = _isRunning;
                bool credsChanged =
                    !string.Equals(_config.DiscordBotTokenProtected, next.DiscordBotTokenProtected, StringComparison.Ordinal) ||
                    !string.Equals(_config.DiscordChannelId, next.DiscordChannelId, StringComparison.Ordinal);

                _config = next;

                if (running && !next.DiscordBotEnabled)
                    shouldStop = true;
                else if (running && credsChanged)
                    needsRestart = true;
            }

            if (shouldStop)
            {
                _ = Task.Run(async () =>
                {
                    try { await StopAsync().ConfigureAwait(false); }
                    catch (Exception ex) { PanelDiagLog.Warn("DiscordBot", ex, "UpdateConfig.Stop"); }
                });
            }
            else if (needsRestart)
            {
                _ = Task.Run(async () =>
                {
                    try { await StartAsync(next).ConfigureAwait(false); }
                    catch (Exception ex) { PanelDiagLog.Warn("DiscordBot", ex, "UpdateConfig.Restart"); }
                });
            }
        }

        public void NotifyLifecycleEvent(string kind, string text)
        {
            if (_disposed) return;

            Channel<OutboundMessage>? queue;
            lock (_stateLock)
            {
                if (!_isRunning || !_config.DiscordBotEnabled || !_config.DiscordBridgeEvents)
                    return;
                queue = _outboundQueue;
            }

            if (queue == null) return;
            string cleanText = (text ?? "").Trim();
            string stamp = DateTime.Now.ToString("HH:mm:ss");
            bool isStatus = kind is "server_started" or "server_stopped";
            string message = kind switch
            {
                "server_started" => string.IsNullOrEmpty(cleanText)
                    ? $"Сервер запущен: Valheim (обновлено {stamp})"
                    : $"Сервер запущен: {NeutralizeMentions(cleanText)} (обновлено {stamp})",
                "server_stopped" => string.IsNullOrEmpty(cleanText)
                    ? $"Сервер остановлен: Valheim (штатно). (обновлено {stamp})"
                    : $"Сервер остановлен: {NeutralizeMentions(cleanText)} (обновлено {stamp})",
                _ => NeutralizeMentions(cleanText)
            };

            if (!string.IsNullOrWhiteSpace(message))
                queue.Writer.TryWrite(new OutboundMessage(message, isStatus));
        }

        private async Task StopCoreAsync()
        {
            CancellationTokenSource? cts = _runCts;
            Task? gw = _gatewayTask;
            Task? wk = _workerTask;
            Channel<OutboundMessage>? queue = _outboundQueue;

            _runCts = null;
            _gatewayTask = null;
            _workerTask = null;
            _outboundQueue = null;

            queue?.Writer.TryComplete();

            if (cts != null)
            {
                try { cts.Cancel(); }
                catch (Exception ex) { PanelDiagLog.Warn("DiscordBot", ex, "StopCoreAsync.Cancel"); }
            }

            var tasks = new List<Task>();
            if (gw != null) tasks.Add(gw);
            if (wk != null) tasks.Add(wk);

            if (tasks.Count > 0)
            {
                try
                {
                    await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("DiscordBot", ex, "StopCoreAsync.Await");
                }
            }

            cts?.Dispose();
            SetState(running: false, connected: false, statusText: "Остановлен", lastError: null);
        }

        private async Task RunGatewayLoopAsync(DiscordBotConfig cfg, CancellationToken ct)
        {
            int backoffIndex = 0;

            while (!ct.IsCancellationRequested)
            {
                string gatewayUrl = FallbackGatewayUrl;
                try
                {
                    var (url, fatalError) = await FetchGatewayUrlAsync(cfg.DiscordBotTokenProtected, ct).ConfigureAwait(false);
                    if (fatalError != null)
                    {
                        SetState(running: false, connected: false, statusText: "Ошибка: неверный токен", lastError: fatalError);
                        PanelDiagLog.Info("DiscordBot", "Остановка цикла Gateway из-за неверного токена.");
                        return;
                    }
                    if (!string.IsNullOrEmpty(url))
                        gatewayUrl = url;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("DiscordBot", ex, "FetchGatewayUrlAsync");
                }

                bool fatalClose = false;
                bool resetBackoff = false;

                try
                {
                    using var ws = new ClientWebSocket();
                    ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);

                    using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                        await ws.ConnectAsync(new Uri(gatewayUrl), connectCts.Token).ConfigureAwait(false);
                    }

                    (fatalClose, resetBackoff) = await RunGatewaySessionAsync(ws, cfg, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("DiscordBot", ex, "RunGatewaySessionAsync");
                    SetState(running: true, connected: false, statusText: "Переподключение к Discord...", lastError: SanitizeMessage(ex.Message, cfg.DiscordBotTokenProtected));
                }

                if (ct.IsCancellationRequested || fatalClose)
                    return;

                if (resetBackoff)
                    backoffIndex = 0;

                int delaySec = ReconnectBackoffSeconds[Math.Min(backoffIndex, ReconnectBackoffSeconds.Length - 1)];
                backoffIndex = Math.Min(backoffIndex + 1, ReconnectBackoffSeconds.Length - 1);

                SetState(running: true, connected: false, statusText: $"Переподключение через {delaySec} с...", lastError: null);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySec), ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private async Task<(bool FatalClose, bool ResetBackoff)> RunGatewaySessionAsync(
            ClientWebSocket ws,
            DiscordBotConfig cfg,
            CancellationToken ct)
        {
            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var sendLock = new SemaphoreSlim(1, 1);
            int lastSequence = -1;
            int heartbeatAcked = 1;
            bool resetBackoff = false;
            Task? heartbeatTask = null;

            async Task SendJsonAsync(string json, CancellationToken sendCt)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                await sendLock.WaitAsync(sendCt).ConfigureAwait(false);
                try
                {
                    if (ws.State == WebSocketState.Open)
                        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, sendCt).ConfigureAwait(false);
                }
                finally
                {
                    sendLock.Release();
                }
            }

            async Task SendHeartbeatAsync(CancellationToken hbCt)
            {
                int seq = Volatile.Read(ref lastSequence);
                string payload = seq >= 0 ? $"{{\"op\":1,\"d\":{seq}}}" : "{\"op\":1,\"d\":null}";
                await SendJsonAsync(payload, hbCt).ConfigureAwait(false);
            }

            try
            {
                while (ws.State == WebSocketState.Open && !sessionCts.IsCancellationRequested)
                {
                    var (isClose, closeStatus, closeDesc, json) = await ReceiveFullMessageAsync(ws, sessionCts.Token).ConfigureAwait(false);
                    if (isClose)
                    {
                        int code = closeStatus.HasValue ? (int)closeStatus.Value : 0;
                        if (code == 4004)
                        {
                            SetState(running: false, connected: false, statusText: "Ошибка: неверный токен (4004)", lastError: "Discord отклонил токен бота (код 4004).");
                            return (true, false);
                        }

                        string desc = string.IsNullOrWhiteSpace(closeDesc) ? "без описания" : closeDesc;
                        PanelDiagLog.Info("DiscordBot", $"Шлюз Discord закрыл соединение: код {code} ({desc}).");
                        return (false, resetBackoff);
                    }

                    if (string.IsNullOrEmpty(json))
                        continue;

                    using var doc = JsonDocument.Parse(json);
                    JsonElement root = doc.RootElement;

                    if (root.TryGetProperty("s", out JsonElement seqEl) && seqEl.ValueKind == JsonValueKind.Number && seqEl.TryGetInt32(out int seqVal))
                        Volatile.Write(ref lastSequence, seqVal);

                    if (!root.TryGetProperty("op", out JsonElement opEl) || opEl.ValueKind != JsonValueKind.Number)
                        continue;

                    int op = opEl.GetInt32();
                    switch (op)
                    {
                        case 10: // HELLO
                        {
                            int intervalMs = 41250;
                            if (root.TryGetProperty("d", out JsonElement dEl) &&
                                dEl.TryGetProperty("heartbeat_interval", out JsonElement hbEl) &&
                                hbEl.TryGetInt32(out int parsedInterval))
                            {
                                intervalMs = Math.Max(5000, parsedInterval);
                            }

                            if (heartbeatTask == null)
                            {
                                heartbeatTask = Task.Run(async () =>
                                {
                                    try
                                    {
                                        int jitter = Random.Shared.Next(500, Math.Min(3000, Math.Max(600, intervalMs / 4)));
                                        await Task.Delay(jitter, sessionCts.Token).ConfigureAwait(false);

                                        while (!sessionCts.IsCancellationRequested && ws.State == WebSocketState.Open)
                                        {
                                            if (Volatile.Read(ref heartbeatAcked) == 0)
                                            {
                                                PanelDiagLog.Info("DiscordBot", "Не получен HEARTBEAT_ACK, переподключение.");
                                                sessionCts.Cancel();
                                                break;
                                            }

                                            Volatile.Write(ref heartbeatAcked, 0);
                                            await SendHeartbeatAsync(sessionCts.Token).ConfigureAwait(false);
                                            await Task.Delay(intervalMs, sessionCts.Token).ConfigureAwait(false);
                                        }
                                    }
                                    catch (OperationCanceledException)
                                    {
                                    }
                                    catch (Exception ex)
                                    {
                                        PanelDiagLog.Warn("DiscordBot", ex, "HeartbeatLoop");
                                        sessionCts.Cancel();
                                    }
                                }, sessionCts.Token);
                            }

                            string identifyJson = JsonSerializer.Serialize(new
                            {
                                op = 2,
                                d = new
                                {
                                    token = cfg.DiscordBotTokenProtected,
                                    intents = GatewayIntents,
                                    properties = new
                                    {
                                        os = "windows",
                                        browser = "ValheimServerPanel",
                                        device = "ValheimServerPanel"
                                    }
                                }
                            });
                            await SendJsonAsync(identifyJson, sessionCts.Token).ConfigureAwait(false);
                            break;
                        }

                        case 11: // HEARTBEAT_ACK
                            Volatile.Write(ref heartbeatAcked, 1);
                            break;

                        case 1: // Запрос HEARTBEAT от шлюза
                            await SendHeartbeatAsync(sessionCts.Token).ConfigureAwait(false);
                            break;

                        case 7: // RECONNECT
                            PanelDiagLog.Info("DiscordBot", "Получен op 7 RECONNECT от Discord Gateway.");
                            return (false, true);

                        case 9: // INVALID_SESSION
                            PanelDiagLog.Info("DiscordBot", "Получен op 9 INVALID_SESSION от Discord Gateway.");
                            Volatile.Write(ref lastSequence, -1);
                            await Task.Delay(Random.Shared.Next(1500, 4000), sessionCts.Token).ConfigureAwait(false);
                            return (false, false);

                        case 0: // DISPATCH
                        {
                            string eventType = root.TryGetProperty("t", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String
                                ? tEl.GetString() ?? ""
                                : "";
                            if (!root.TryGetProperty("d", out JsonElement dEl) || dEl.ValueKind != JsonValueKind.Object)
                                break;

                            if (eventType == "READY")
                            {
                                resetBackoff = true;
                                await HandleReadyEventAsync(dEl, cfg, sessionCts.Token).ConfigureAwait(false);
                            }
                            else if (eventType == "INTERACTION_CREATE")
                            {
                                JsonElement clonedInteraction = dEl.Clone();
                                CancellationToken bgCt = sessionCts.Token;
                                _ = Task.Run(() => HandleInteractionCreateEventAsync(clonedInteraction, bgCt), bgCt);
                            }
                            break;
                        }
                    }
                }
            }
            finally
            {
                sessionCts.Cancel();
                if (heartbeatTask != null)
                {
                    try { await Task.WhenAny(heartbeatTask, Task.Delay(1000)).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { PanelDiagLog.Warn("DiscordBot", ex, "HeartbeatCleanup"); }
                }
            }

            return (false, resetBackoff);
        }

        private async Task HandleReadyEventAsync(JsonElement d, DiscordBotConfig cfg, CancellationToken ct)
        {
            string botId = "";
            string botName = "Bot";
            if (d.TryGetProperty("user", out JsonElement userEl) && userEl.ValueKind == JsonValueKind.Object)
            {
                botId = GetJsonString(userEl, "id");
                botName = GetJsonString(userEl, "username");
                if (string.IsNullOrEmpty(botName)) botName = "Bot";
            }

            string chName = cfg.DiscordChannelId;
            string guildId = (cfg.DiscordGuildId ?? "").Trim();
            string err = "";
            try
            {
                using var chCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                chCts.CancelAfter(TimeSpan.FromSeconds(8));
                using var req = CreateDiscordRequest(HttpMethod.Get, $"{ApiBaseUrl}/channels/{cfg.DiscordChannelId}", cfg.DiscordBotTokenProtected);
                using var resp = await _http.SendAsync(req, chCts.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string body = await resp.Content.ReadAsStringAsync(chCts.Token).ConfigureAwait(false);
                    var info = ParseChannelInfo(body, cfg.DiscordChannelId);
                    chName = info.Name;
                    if (IsValidSnowflake(info.GuildId))
                        guildId = info.GuildId;
                }
                else
                {
                    err = FormatHttpError(resp.StatusCode, isChannelRequest: true);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("DiscordBot", ex, "HandleReadyEventAsync.ChannelLookup");
            }

            lock (_stateLock)
            {
                _botUserId = botId;
                _botUsername = botName;
                _channelName = chName;
                _isConnected = true;
                _lastError = err;
                _statusText = $"Подключён: {botName} -> #{chName}";
                if (IsValidSnowflake(guildId))
                    _config.DiscordGuildId = guildId;
            }

            if (IsValidSnowflake(guildId))
            {
                PersistConfigField(c => c.DiscordGuildId = guildId);
                if (IsValidSnowflake(botId))
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await RegisterGuildSlashCommandsAsync(cfg.DiscordBotTokenProtected, botId, guildId, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { }
                        catch (Exception ex) { PanelDiagLog.Warn("DiscordBot", ex, "Ready.RegisterSlashCommands"); }
                    }, ct);
                }
            }

            PanelDiagLog.Info("DiscordBot", $"Готов: {botName} -> #{chName}");
            RaiseStateChanged();
        }

        private async Task HandleInteractionCreateEventAsync(JsonElement d, CancellationToken ct)
        {
            string interactionId = GetJsonString(d, "id");
            string interactionToken = GetJsonString(d, "token");
            int type = GetJsonInt(d, "type", 0);
            if (string.IsNullOrWhiteSpace(interactionId) || string.IsNullOrWhiteSpace(interactionToken))
                return;

            string rawName = "";
            if (d.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object)
            {
                if (type == 2) // APPLICATION_COMMAND
                    rawName = GetJsonString(dataEl, "name");
                else if (type == 3) // MESSAGE_COMPONENT
                    rawName = GetJsonString(dataEl, "custom_id");
            }

            string? action = ResolveInteractionAction(rawName);
            object embed;
            if (action == null)
            {
                embed = new
                {
                    title = "Неизвестная команда",
                    description = "Используйте кнопки пульта или команды: `/онлайн`, `/статус`, `/день`, `/итоги`, `/вход`.",
                    color = WarnAmberColor
                };
            }
            else
            {
                embed = await BuildInteractionEmbedAsync(action, ct).ConfigureAwait(false);
            }

            string callbackJson = BuildEphemeralInteractionCallbackJson(embed);
            string callbackUrl = $"{ApiBaseUrl}/interactions/{interactionId}/{interactionToken}/callback";

            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                reqCts.CancelAfter(TimeSpan.FromSeconds(5));
                // Callback к interactions не требует заголовка Authorization
                using var req = new HttpRequestMessage(HttpMethod.Post, callbackUrl)
                {
                    Content = new StringContent(callbackJson, Encoding.UTF8, "application/json")
                };
                using var resp = await _http.SendAsync(req, reqCts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    PanelDiagLog.Warn("DiscordBot", $"Callback взаимодействия вернул HTTP {(int)resp.StatusCode} для действия '{action ?? rawName}'.");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("DiscordBot", ex, "HandleInteractionCreateEventAsync.Callback");
            }
        }

        private async Task<object> BuildInteractionEmbedAsync(string action, CancellationToken ct)
        {
            bool online = SafeIsServerOnline();
            BridgeStatusResponse? status = SafeGetLatestStatus();
            ServerConfig srvCfg = SafeGetServerConfig();
            NetworkDiagnosticResult netDiag = SafeGetNetworkDiag();

            string serverName = !string.IsNullOrWhiteSpace(status?.ServerName)
                ? status.ServerName
                : (!string.IsNullOrWhiteSpace(srvCfg.ServerName) ? srvCfg.ServerName : "Valheim");
            string worldName = !string.IsNullOrWhiteSpace(status?.WorldName)
                ? status.WorldName
                : (!string.IsNullOrWhiteSpace(srvCfg.WorldName) ? srvCfg.WorldName : "-");
            int maxPlayers = status != null && status.MaxPlayers > 0 ? status.MaxPlayers : 10;

            switch (action)
            {
                case "online":
                {
                    if (!online)
                    {
                        return new
                        {
                            title = "Кто онлайн",
                            description = "Сервер сейчас выключен.",
                            color = OfflineMutedColor,
                            footer = new { text = $"Сервер: {serverName}" }
                        };
                    }

                    if (status == null)
                    {
                        return new
                        {
                            title = "Кто онлайн",
                            description = "Сервер запускается, данные моста ещё не получены.",
                            color = WarnAmberColor
                        };
                    }

                    ChronicleSnapshot? liveChronicle = TryLoadChronicleFromDisk();
                    var players = status.Players?
                        .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                        .ToList() ?? new List<BridgePlayerInfo>();
                    int count = status.PlayerCount > 0 ? status.PlayerCount : players.Count;

                    string desc;
                    if (count <= 0)
                    {
                        desc = $"Сейчас в мире никого нет (0 / {maxPlayers}).";
                    }
                    else if (players.Count > 0)
                    {
                        var lines = players.Select(p =>
                        {
                            string safeName = NeutralizeMentions(CleanSingleLine(p.Name, 36, "Викинг"));
                            return p.Ping >= 0 ? $"• {safeName} ({p.Ping} мс)" : $"• {safeName}";
                        });
                        desc = string.Join("\n", lines);
                    }
                    else
                    {
                        desc = $"Игроков в мире: {count} / {maxPlayers} (список уточняется).";
                    }

                    var fields = new List<object>();
                    if (liveChronicle != null && liveChronicle.PeakOnlineCount > 0)
                    {
                        string peakTime = !string.IsNullOrWhiteSpace(liveChronicle.PeakOnlineLocalTime)
                            ? $" в {liveChronicle.PeakOnlineLocalTime}"
                            : "";
                        fields.Add(new
                        {
                            name = "Пик за текущие сутки",
                            value = $"{liveChronicle.PeakOnlineCount} из {maxPlayers}{peakTime}",
                            inline = true
                        });
                    }

                    return new
                    {
                        title = $"Кто онлайн ({count} / {maxPlayers})",
                        description = desc,
                        color = count > 0 ? OnlineGreenColor : AccentGoldColor,
                        fields = fields,
                        footer = new { text = $"Мир: {worldName}" }
                    };
                }

                case "status":
                {
                    if (!online)
                    {
                        return new
                        {
                            title = "Статус сервера: Офлайн",
                            color = OfflineMutedColor,
                            fields = new object[]
                            {
                                new { name = "Сервер / мир", value = $"{NeutralizeMentions(serverName)} / {NeutralizeMentions(worldName)}", inline = false },
                                new { name = "Игроки", value = $"0 / {maxPlayers}", inline = true }
                            }
                        };
                    }

                    string uptimeText = status != null && status.UptimeSec > 0
                        ? FormatHumanDuration(status.UptimeSec)
                        : "-";
                    string tickText = status != null
                        ? $"{status.TickRate:0.#} т/с ({status.TickTimeMs:0.#} мс)"
                        : "ожидание моста";
                    string dayText = status != null
                        ? $"День {status.Day} ({(status.IsNight ? "Ночь" : "День")}, {(string.IsNullOrWhiteSpace(status.GameTime) ? "--:--" : status.GameTime)})"
                        : "-";
                    int count = status?.PlayerCount ?? 0;

                    return new
                    {
                        title = "Статус сервера: Онлайн",
                        color = OnlineGreenColor,
                        fields = new object[]
                        {
                            new { name = "Сервер / мир", value = $"{NeutralizeMentions(serverName)} / {NeutralizeMentions(worldName)}", inline = false },
                            new { name = "Игроки", value = $"{count} / {maxPlayers}", inline = true },
                            new { name = "Серверный тикрейт", value = tickText, inline = true },
                            new { name = "Игровой день", value = dayText, inline = true },
                            new { name = "Аптайм", value = uptimeText, inline = true }
                        }
                    };
                }

                case "day":
                {
                    if (online && status != null)
                    {
                        string phase = status.IsNight ? "Ночь" : "День";
                        string timeText = string.IsNullOrWhiteSpace(status.GameTime) ? "--:--" : status.GameTime;
                        var fields = new List<object>
                        {
                            new { name = "Игровой день", value = $"День {status.Day}", inline = true },
                            new { name = "Время суток", value = $"{phase} ({timeText})", inline = true }
                        };
                        if (!string.IsNullOrWhiteSpace(status.Environment))
                            fields.Add(new { name = "Погода", value = NeutralizeMentions(status.Environment), inline = true });

                        return new
                        {
                            title = "Игровой день и время суток",
                            color = AccentGoldColor,
                            fields = fields,
                            footer = new { text = $"Мир: {worldName}" }
                        };
                    }

                    ChronicleSnapshot? saved = TryLoadChronicleFromDisk();
                    if (saved != null && saved.GameDayCurrent > 0)
                    {
                        string phase = saved.IsNight ? "Ночь" : (saved.IsDay ? "День" : "-");
                        string timeText = string.IsNullOrWhiteSpace(saved.TimeOfDay) ? "--:--" : saved.TimeOfDay;
                        return new
                        {
                            title = "Игровой день (сервер выключен)",
                            description = "Показаны последние сохранённые данные из локальной летописи.",
                            color = OfflineMutedColor,
                            fields = new object[]
                            {
                                new { name = "Последний день", value = $"День {saved.GameDayCurrent}", inline = true },
                                new { name = "Время суток", value = $"{phase} ({timeText})", inline = true }
                            }
                        };
                    }

                    return new
                    {
                        title = "Игровой день",
                        description = "Сервер сейчас выключен, сохранённых данных о дне пока нет.",
                        color = OfflineMutedColor
                    };
                }

                case "summary":
                {
                    ChronicleSnapshot? snap = await FetchCurrentChronicleSnapshotAsync(timeoutMs: 1800, ct).ConfigureAwait(false);
                    if (snap == null)
                    {
                        return new
                        {
                            title = "Итоги за текущие сутки",
                            description = "Данные летописи за сегодня пока не накоплены. Запустите сервер и немного поиграйте.",
                            color = OfflineMutedColor
                        };
                    }
                    return BuildDailyChronicleEmbed(snap, isPreview: true);
                }

                case "connect":
                {
                    int port = srvCfg.Port > 0 ? srvCfg.Port : 2456;
                    ZeroTierNetworkInfo ztInfo = ClientPackExporter.DetectZeroTierNetworkInfo(netDiag);
                    string ztAddress = netDiag.ZeroTierConnected && !string.IsNullOrWhiteSpace(netDiag.ZeroTierIp)
                        ? $"{netDiag.ZeroTierIp}:{port}"
                        : "ZeroTier не подключён";
                    string lanAddress = !string.IsNullOrWhiteSpace(netDiag.LanIp)
                        ? $"{netDiag.LanIp}:{port}"
                        : "не определён";

                    var fields = new List<object>
                    {
                        new { name = "Сервер", value = NeutralizeMentions(serverName), inline = false },
                        new { name = "Адрес ZeroTier", value = $"`{ztAddress}`", inline = true }
                    };

                    if (!string.IsNullOrWhiteSpace(ztInfo.NetworkId))
                        fields.Add(new { name = "Network ID (ZeroTier)", value = $"`{ztInfo.NetworkId}`", inline = true });

                    fields.Add(new { name = "Запасной адрес (LAN)", value = $"`{lanAddress}`", inline = true });

                    string? webUrl = SafeGetWebCompanionUrl();
                    if (!string.IsNullOrWhiteSpace(webUrl))
                        fields.Add(new { name = "Веб-статус сервера", value = webUrl, inline = false });

                    return new
                    {
                        title = "Как зайти на сервер",
                        description = "Подключитесь к сети ZeroTier и введите адрес сервера в окне игры Valheim. Пароль узнайте у администратора.",
                        color = AccentGoldColor,
                        fields = fields
                    };
                }

                default:
                    return new
                    {
                        title = "Пульт сервера Valheim",
                        description = "Неизвестное действие.",
                        color = OfflineMutedColor
                    };
            }
        }

        private async Task RunOutboundSenderLoopAsync(
            DiscordBotConfig cfg,
            ChannelReader<OutboundMessage> reader,
            CancellationToken ct)
        {
            try
            {
                await foreach (OutboundMessage item in reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    string rawText = item.Text ?? "";
                    string text = rawText.Length > 1950 ? rawText[..1950] : rawText;
                    if (string.IsNullOrWhiteSpace(text))
                        continue;

                    string payload = JsonSerializer.Serialize(new { content = text });
                    if (item.IsStatus)
                    {
                        await UpsertStatusMessageToDiscordWithRateLimitAsync(
                                cfg.DiscordBotTokenProtected,
                                cfg.DiscordChannelId,
                                payload,
                                ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await SendPayloadToDiscordWithRateLimitAsync(
                                cfg.DiscordBotTokenProtected,
                                cfg.DiscordChannelId,
                                payload,
                                ct)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("DiscordBot", ex, "RunOutboundSenderLoopAsync");
            }
        }

        private async Task RunDailyChronicleLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(ChronicleCheckIntervalMs, ct).ConfigureAwait(false);
                    await CheckAndRunDailyChronicleAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("DiscordBot", ex, "RunDailyChronicleLoopAsync");
                }
            }
        }

        private async Task CheckAndRunDailyChronicleAsync(CancellationToken ct)
        {
            DiscordBotConfig cfg;
            lock (_stateLock)
            {
                cfg = _config.Clone();
            }

            if (!cfg.DiscordBotEnabled || !cfg.DiscordDailySummaryEnabled)
                return;

            DateTime nowLocal = DateTime.Now;
            string todayYmd = nowLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (!ShouldTriggerDailySummary(nowLocal, cfg.DiscordDailySummaryTime, cfg.DiscordLastSummaryDate, cfg.DiscordDailySummaryEnabled))
                return;

            if (DateTime.UtcNow < _nextChronicleRetryUtc)
                return;

            ChronicleSnapshot? summary = null;
            if (_pendingRolloverSummary != null && string.Equals(_pendingRolloverDate, todayYmd, StringComparison.Ordinal))
            {
                summary = _pendingRolloverSummary;
            }
            else
            {
                if (SafeIsServerOnline())
                {
                    BridgeClient? bridge = SafeGetBridgeClient();
                    if (bridge != null)
                    {
                        BridgeChronicleRolloverResponse? resp = await bridge.RolloverChronicleAsync(ct).ConfigureAwait(false);
                        if (resp != null && resp.Ok && resp.Summary != null)
                            summary = resp.Summary;
                    }
                }

                // Фолбэк: локальный rollover, если сервер офлайн или мост не ответил
                summary ??= PerformLocalChronicleRollover(nowLocal);
                _pendingRolloverSummary = summary;
                _pendingRolloverDate = todayYmd;
            }

            if (cfg.DiscordSkipEmptyDailySummary && IsChronicleEmpty(summary))
            {
                PanelDiagLog.Info("DiscordBot", $"Летопись за {todayYmd} пропущена (пустые сутки).");
                MarkChronicleCompleted(todayYmd);
                return;
            }

            if (!IsValidSnowflake(cfg.DiscordChannelId) || string.IsNullOrWhiteSpace(cfg.DiscordBotTokenProtected))
                return;

            string payload = BuildDailyChronicleMessageJson(summary, isPreview: false);
            bool sent = await SendPayloadToDiscordWithRateLimitAsync(cfg.DiscordBotTokenProtected, cfg.DiscordChannelId, payload, ct).ConfigureAwait(false);
            if (sent)
            {
                PanelDiagLog.Info("DiscordBot", $"Ежедневная летопись за {summary.LocalDate} отправлена в канал #{cfg.DiscordChannelId}.");
                MarkChronicleCompleted(todayYmd);
            }
            else
            {
                // Повторная попытка через 5 минут, чтобы не спамить каждые 30 секунд при недоступном Discord
                _nextChronicleRetryUtc = DateTime.UtcNow.AddMinutes(5);
                PanelDiagLog.Warn("DiscordBot", $"Не удалось отправить летопись за {todayYmd}; повтор через 5 мин.");
            }
        }

        private void MarkChronicleCompleted(string todayYmd)
        {
            _pendingRolloverSummary = null;
            _pendingRolloverDate = "";
            _nextChronicleRetryUtc = DateTime.MinValue;
            lock (_stateLock)
            {
                _config.DiscordLastSummaryDate = todayYmd;
            }
            PersistConfigField(c => c.DiscordLastSummaryDate = todayYmd);
        }

        private async Task<ChronicleSnapshot?> FetchCurrentChronicleSnapshotAsync(int timeoutMs, CancellationToken ct)
        {
            if (SafeIsServerOnline())
            {
                BridgeClient? bridge = SafeGetBridgeClient();
                if (bridge != null)
                {
                    try
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        cts.CancelAfter(Math.Clamp(timeoutMs, 500, 10000));
                        ChronicleSnapshot? onlineSnap = await bridge.GetChronicleTodayAsync(cts.Token).ConfigureAwait(false);
                        if (onlineSnap != null && onlineSnap.Ok)
                            return onlineSnap;
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        PanelDiagLog.Warn("DiscordBot", ex, "FetchCurrentChronicleSnapshotAsync");
                    }
                }
            }

            return TryLoadChronicleFromDisk();
        }

        private string GetChronicleLivePath()
        {
            string root;
            lock (_stateLock) root = _toolsRoot;
            return string.IsNullOrWhiteSpace(root) ? "" : Path.Combine(root, "logs", "chronicle_live.json");
        }

        private string GetChronicleHistoryPath()
        {
            string root;
            lock (_stateLock) root = _toolsRoot;
            return string.IsNullOrWhiteSpace(root) ? "" : Path.Combine(root, "logs", "chronicle_history.jsonl");
        }

        private ChronicleSnapshot? TryLoadChronicleFromDisk()
        {
            string path = GetChronicleLivePath();
            if (string.IsNullOrEmpty(path)) return null;

            lock (_chronicleFileLock)
            {
                try
                {
                    if (!File.Exists(path)) return null;
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    var snap = JsonSerializer.Deserialize<ChronicleSnapshot>(json, ChronicleJsonReadOpts);
                    return snap;
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("DiscordBot", ex, "TryLoadChronicleFromDisk");
                    return null;
                }
            }
        }

        private ChronicleSnapshot PerformLocalChronicleRollover(DateTime nowLocal)
        {
            string livePath = GetChronicleLivePath();
            string historyPath = GetChronicleHistoryPath();

            lock (_chronicleFileLock)
            {
                ChronicleSnapshot current = CreateEmptyChronicleSnapshot(nowLocal);
                if (!string.IsNullOrEmpty(livePath) && File.Exists(livePath))
                {
                    try
                    {
                        string raw = File.ReadAllText(livePath, Encoding.UTF8);
                        var parsed = JsonSerializer.Deserialize<ChronicleSnapshot>(raw, ChronicleJsonReadOpts);
                        if (parsed != null)
                            current = parsed;
                    }
                    catch (Exception ex)
                    {
                        PanelDiagLog.Warn("DiscordBot", ex, "PerformLocalChronicleRollover.Read");
                    }
                }

                // Архивация завершённых суток в chronicle_history.jsonl с ротацией до 90 строк
                if (!string.IsNullOrEmpty(historyPath))
                {
                    try
                    {
                        string? dir = Path.GetDirectoryName(historyPath);
                        if (!string.IsNullOrEmpty(dir))
                            Directory.CreateDirectory(dir);

                        var lines = File.Exists(historyPath)
                            ? File.ReadAllLines(historyPath, Encoding.UTF8).Where(l => !string.IsNullOrWhiteSpace(l)).ToList()
                            : new List<string>();

                        lines.Add(JsonSerializer.Serialize(current, ChronicleJsonCompactOpts));
                        if (lines.Count > ChronicleHistoryMaxLines)
                            lines = lines.Skip(lines.Count - ChronicleHistoryMaxLines).ToList();

                        string tmpHistory = historyPath + ".tmp";
                        File.WriteAllLines(tmpHistory, lines, new UTF8Encoding(false));
                        File.Move(tmpHistory, historyPath, overwrite: true);
                    }
                    catch (Exception ex)
                    {
                        PanelDiagLog.Warn("DiscordBot", ex, "PerformLocalChronicleRollover.Archive");
                    }
                }

                // Сбрасываем live-файл под новые сутки, перенося текущие worldCounts как baseline
                if (!string.IsNullOrEmpty(livePath))
                {
                    try
                    {
                        string? dir = Path.GetDirectoryName(livePath);
                        if (!string.IsNullOrEmpty(dir))
                            Directory.CreateDirectory(dir);

                        ChronicleWorldCounts baseCounts = current.WorldCounts ?? new ChronicleWorldCounts();
                        var next = new ChronicleSnapshot
                        {
                            Ok = true,
                            BridgeVersion = current.BridgeVersion,
                            LocalDate = nowLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                            StartedAtLocalIso = nowLocal.ToString("o", CultureInfo.InvariantCulture),
                            UpdatedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                            WorldName = current.WorldName,
                            ServerName = current.ServerName,
                            GameDayStart = current.GameDayCurrent,
                            GameDayCurrent = current.GameDayCurrent,
                            GameDaysPassed = 0,
                            IsDay = current.IsDay,
                            IsNight = current.IsNight,
                            TimeOfDay = current.TimeOfDay,
                            PeakOnlineCount = 0,
                            PeakOnlineLocalTime = "",
                            CurrentOnlineCount = 0,
                            MaxPlayers = current.MaxPlayers,
                            Players = new List<ChroniclePlayerEntry>(),
                            WorldCounts = new ChronicleWorldCounts
                            {
                                BuiltPieces = baseCounts.BuiltPieces,
                                Containers = baseCounts.Containers,
                                Portals = baseCounts.Portals,
                                Ships = baseCounts.Ships,
                                Plants = baseCounts.Plants,
                                TotalObjects = baseCounts.TotalObjects
                            },
                            BaselineCounts = new ChronicleWorldCounts
                            {
                                BuiltPieces = baseCounts.BuiltPieces,
                                Containers = baseCounts.Containers,
                                Portals = baseCounts.Portals,
                                Ships = baseCounts.Ships,
                                Plants = baseCounts.Plants,
                                TotalObjects = baseCounts.TotalObjects
                            },
                            Deltas = new ChronicleDeltas(),
                            RaidsCount = 0,
                            RaidsList = new List<string>(),
                            RaidKeys = new List<string>(),
                            TotalDeaths = 0,
                            DeathsByPlayer = new Dictionary<string, int>(),
                            NewBossesDefeated = new List<string>(),
                            NewBossKeys = new List<string>()
                        };

                        string tmpLive = livePath + ".tmp";
                        File.WriteAllText(tmpLive, JsonSerializer.Serialize(next, ChronicleJsonWriteOpts), new UTF8Encoding(false));
                        File.Move(tmpLive, livePath, overwrite: true);
                    }
                    catch (Exception ex)
                    {
                        PanelDiagLog.Warn("DiscordBot", ex, "PerformLocalChronicleRollover.Reset");
                    }
                }

                return current;
            }
        }

        private ChronicleSnapshot CreateEmptyChronicleSnapshot(DateTime nowLocal)
        {
            ServerConfig srvCfg = SafeGetServerConfig();
            return new ChronicleSnapshot
            {
                Ok = true,
                LocalDate = nowLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                StartedAtLocalIso = nowLocal.ToString("o", CultureInfo.InvariantCulture),
                UpdatedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                WorldName = srvCfg.WorldName ?? "",
                ServerName = srvCfg.ServerName ?? ""
            };
        }

        private async Task<bool> UpsertStatusMessageToDiscordWithRateLimitAsync(
            string token,
            string channelId,
            string jsonPayload,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(token) || !IsValidSnowflake(channelId))
                return false;

            string prevMsgId;
            string prevChId;
            lock (_stateLock)
            {
                prevMsgId = (_config.DiscordStatusMessageId ?? "").Trim();
                prevChId = (_config.DiscordStatusChannelId ?? "").Trim();
            }

            const int maxAttempts = 4;

            // Если статусное сообщение уже отправлялось в этот же канал - обновляем его через PATCH
            if (IsValidSnowflake(prevMsgId) && string.Equals(prevChId, channelId, StringComparison.Ordinal))
            {
                for (int attempt = 1; attempt <= maxAttempts; attempt++)
                {
                    double elapsedMs = (DateTime.UtcNow - _lastSendUtc).TotalMilliseconds;
                    if (elapsedMs < MinSendIntervalMs)
                    {
                        int waitMs = Math.Max(50, MinSendIntervalMs - (int)elapsedMs);
                        await Task.Delay(waitMs, ct).ConfigureAwait(false);
                    }

                    try
                    {
                        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        reqCts.CancelAfter(TimeSpan.FromSeconds(12));
                        using var patchReq = CreateDiscordRequest(HttpMethod.Patch, $"{ApiBaseUrl}/channels/{channelId}/messages/{prevMsgId}", token);
                        patchReq.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                        using var patchResp = await _http.SendAsync(patchReq, reqCts.Token).ConfigureAwait(false);
                        _lastSendUtc = DateTime.UtcNow;

                        if (patchResp.IsSuccessStatusCode)
                        {
                            string patchBody = await patchResp.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
                            string updatedId = ParseJsonId(patchBody);
                            if (IsValidSnowflake(updatedId) && !string.Equals(updatedId, prevMsgId, StringComparison.Ordinal))
                                SaveStatusMessageRef(updatedId, channelId);
                            return true;
                        }

                        if (patchResp.StatusCode == HttpStatusCode.NotFound)
                        {
                            PanelDiagLog.Info("DiscordBot", "Статусное сообщение удалено вручную (HTTP 404), создаём новое.");
                            break;
                        }

                        if (patchResp.StatusCode == HttpStatusCode.TooManyRequests)
                        {
                            TimeSpan retryAfter = await ParseRetryAfterAsync(patchResp, reqCts.Token).ConfigureAwait(false);
                            int delayMs = (int)Math.Clamp(retryAfter.TotalMilliseconds + 150, 1000, 60000);
                            PanelDiagLog.Info("DiscordBot", $"Discord HTTP 429 (PATCH status): пауза {delayMs} мс (попытка {attempt}/{maxAttempts}).");
                            await Task.Delay(delayMs, ct).ConfigureAwait(false);
                            continue;
                        }

                        string errText = FormatHttpError(patchResp.StatusCode, isChannelRequest: true);
                        PanelDiagLog.Info("DiscordBot", $"Ошибка PATCH статусного сообщения в Discord: {errText}");
                        return false;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        PanelDiagLog.Warn("DiscordBot", ex, "UpsertStatusMessageToDiscordWithRateLimitAsync.Patch");
                        if (attempt < maxAttempts)
                            await Task.Delay(1500, ct).ConfigureAwait(false);
                        else
                            return false;
                    }
                }
            }

            // ID отсутствует, канал изменился или PATCH вернул 404: отправляем новое сообщение и сохраняем его ID
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                double elapsedMs = (DateTime.UtcNow - _lastSendUtc).TotalMilliseconds;
                if (elapsedMs < MinSendIntervalMs)
                {
                    int waitMs = Math.Max(50, MinSendIntervalMs - (int)elapsedMs);
                    await Task.Delay(waitMs, ct).ConfigureAwait(false);
                }

                try
                {
                    using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    reqCts.CancelAfter(TimeSpan.FromSeconds(12));
                    using var postReq = CreateDiscordRequest(HttpMethod.Post, $"{ApiBaseUrl}/channels/{channelId}/messages", token);
                    postReq.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                    using var postResp = await _http.SendAsync(postReq, reqCts.Token).ConfigureAwait(false);
                    _lastSendUtc = DateTime.UtcNow;

                    if (postResp.IsSuccessStatusCode)
                    {
                        string postBody = await postResp.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
                        string newId = ParseJsonId(postBody);
                        if (IsValidSnowflake(newId))
                            SaveStatusMessageRef(newId, channelId);
                        return true;
                    }

                    if (postResp.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        TimeSpan retryAfter = await ParseRetryAfterAsync(postResp, reqCts.Token).ConfigureAwait(false);
                        int delayMs = (int)Math.Clamp(retryAfter.TotalMilliseconds + 150, 1000, 60000);
                        PanelDiagLog.Info("DiscordBot", $"Discord HTTP 429 (POST status): пауза {delayMs} мс (попытка {attempt}/{maxAttempts}).");
                        await Task.Delay(delayMs, ct).ConfigureAwait(false);
                        continue;
                    }

                    string errText = FormatHttpError(postResp.StatusCode, isChannelRequest: true);
                    PanelDiagLog.Info("DiscordBot", $"Ошибка отправки статусного сообщения в Discord: {errText}");
                    return false;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("DiscordBot", ex, "UpsertStatusMessageToDiscordWithRateLimitAsync.Post");
                    if (attempt < maxAttempts)
                        await Task.Delay(1500, ct).ConfigureAwait(false);
                }
            }

            return false;
        }

        private void SaveStatusMessageRef(string messageId, string channelId)
        {
            lock (_stateLock)
            {
                _config.DiscordStatusMessageId = messageId;
                _config.DiscordStatusChannelId = channelId;
            }

            PersistConfigField(c =>
            {
                c.DiscordStatusMessageId = messageId;
                c.DiscordStatusChannelId = channelId;
            });
        }

        private async Task<bool> SendPayloadToDiscordWithRateLimitAsync(
            string token,
            string channelId,
            string jsonPayload,
            CancellationToken ct)
        {
            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                double elapsedMs = (DateTime.UtcNow - _lastSendUtc).TotalMilliseconds;
                if (elapsedMs < MinSendIntervalMs)
                {
                    int waitMs = Math.Max(50, MinSendIntervalMs - (int)elapsedMs);
                    await Task.Delay(waitMs, ct).ConfigureAwait(false);
                }

                try
                {
                    using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    reqCts.CancelAfter(TimeSpan.FromSeconds(12));
                    using var req = CreateDiscordRequest(HttpMethod.Post, $"{ApiBaseUrl}/channels/{channelId}/messages", token);
                    req.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                    using var resp = await _http.SendAsync(req, reqCts.Token).ConfigureAwait(false);
                    _lastSendUtc = DateTime.UtcNow;

                    if (resp.IsSuccessStatusCode)
                        return true;

                    if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        TimeSpan retryAfter = await ParseRetryAfterAsync(resp, reqCts.Token).ConfigureAwait(false);
                        int delayMs = (int)Math.Clamp(retryAfter.TotalMilliseconds + 150, 1000, 60000);
                        PanelDiagLog.Info("DiscordBot", $"Discord HTTP 429: пауза {delayMs} мс (попытка {attempt}/{maxAttempts}).");
                        await Task.Delay(delayMs, ct).ConfigureAwait(false);
                        continue;
                    }

                    string errText = FormatHttpError(resp.StatusCode, isChannelRequest: true);
                    PanelDiagLog.Info("DiscordBot", $"Ошибка отправки сообщения в Discord: {errText}");
                    return false;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("DiscordBot", ex, "SendPayloadToDiscordWithRateLimitAsync");
                    if (attempt < maxAttempts)
                        await Task.Delay(1500, ct).ConfigureAwait(false);
                }
            }

            return false;
        }

        private async Task<(HttpStatusCode Status, string Body)> PutJsonAsync(
            string url,
            string token,
            string jsonPayload,
            CancellationToken ct)
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(12));
            using var req = CreateDiscordRequest(HttpMethod.Put, url, token);
            req.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, reqCts.Token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
            return (resp.StatusCode, body);
        }

        private async Task<string> TryFetchChannelGuildIdAsync(string token, string channelId, CancellationToken ct)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(6));
                using var req = CreateDiscordRequest(HttpMethod.Get, $"{ApiBaseUrl}/channels/{channelId}", token);
                using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return "";
                string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                return ParseChannelInfo(body, channelId).GuildId;
            }
            catch
            {
                return "";
            }
        }

        private async Task<(string? Url, string? FatalError)> FetchGatewayUrlAsync(string token, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var req = CreateDiscordRequest(HttpMethod.Get, $"{ApiBaseUrl}/gateway/bot", token);
            using var resp = await _http.SendAsync(req, cts.Token).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
                return (null, FormatHttpError(resp.StatusCode, isChannelRequest: false));

            if (!resp.IsSuccessStatusCode)
                return (FallbackGatewayUrl, null);

            string body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            string baseUrl = GetJsonString(doc.RootElement, "url");
            if (string.IsNullOrWhiteSpace(baseUrl))
                return (FallbackGatewayUrl, null);

            string sep = baseUrl.Contains('?') ? "&" : "?";
            return ($"{baseUrl}{sep}v=10&encoding=json", null);
        }

        private static async Task<(bool IsClose, WebSocketCloseStatus? Status, string Description, string Text)> ReceiveFullMessageAsync(
            ClientWebSocket ws,
            CancellationToken ct)
        {
            byte[] buffer = new byte[8192];
            using var ms = new MemoryStream();

            while (true)
            {
                WebSocketReceiveResult result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    return (true, result.CloseStatus, result.CloseStatusDescription ?? "", "");

                if (result.Count > 0)
                {
                    if (ms.Length + result.Count > MaxGatewayFrameBytes)
                        throw new InvalidOperationException("Превышен допустимый размер фрейма Discord Gateway.");
                    ms.Write(buffer, 0, result.Count);
                }

                if (result.EndOfMessage)
                    return (false, null, "", Encoding.UTF8.GetString(ms.ToArray()));
            }
        }

        private static async Task<TimeSpan> ParseRetryAfterAsync(HttpResponseMessage resp, CancellationToken ct)
        {
            if (resp.Headers.RetryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
                return delta;

            if (resp.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values))
            {
                string? raw = values.FirstOrDefault();
                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) && sec > 0)
                    return TimeSpan.FromSeconds(sec);
            }

            try
            {
                string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("retry_after", out JsonElement raEl) &&
                        raEl.ValueKind == JsonValueKind.Number &&
                        raEl.TryGetDouble(out double jsonSec) &&
                        jsonSec > 0)
                    {
                        return TimeSpan.FromSeconds(jsonSec);
                    }
                }
            }
            catch
            {
            }

            return TimeSpan.FromSeconds(2);
        }

        private void PersistConfigField(Action<DiscordBotConfig> mutate)
        {
            Action<Action<DiscordBotConfig>>? cb;
            lock (_stateLock) cb = _persistConfigMutation;
            if (cb == null) return;
            try
            {
                cb(mutate);
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("DiscordBot", ex, "PersistConfigField");
            }
        }

        private BridgeClient? SafeGetBridgeClient()
        {
            try { return _getBridgeClient?.Invoke(); }
            catch (Exception ex) { PanelDiagLog.Warn("DiscordBot", ex, "GetBridgeClient"); return null; }
        }

        private BridgeStatusResponse? SafeGetLatestStatus()
        {
            try { return _getLatestStatus?.Invoke(); }
            catch (Exception ex) { PanelDiagLog.Warn("DiscordBot", ex, "GetLatestStatus"); return null; }
        }

        private ServerConfig SafeGetServerConfig()
        {
            try { return _getServerConfig?.Invoke() ?? new ServerConfig(); }
            catch (Exception ex) { PanelDiagLog.Warn("DiscordBot", ex, "GetServerConfig"); return new ServerConfig(); }
        }

        private NetworkDiagnosticResult SafeGetNetworkDiag()
        {
            try { return _getNetworkDiag?.Invoke() ?? new NetworkDiagnosticResult(); }
            catch (Exception ex) { PanelDiagLog.Warn("DiscordBot", ex, "GetNetworkDiag"); return new NetworkDiagnosticResult(); }
        }

        private bool SafeIsServerOnline()
        {
            try { return _isServerOnline?.Invoke() == true; }
            catch (Exception ex) { PanelDiagLog.Warn("DiscordBot", ex, "IsServerOnline"); return false; }
        }

        private string? SafeGetWebCompanionUrl()
        {
            try { return _getWebCompanionUrl?.Invoke(); }
            catch (Exception ex) { PanelDiagLog.Warn("DiscordBot", ex, "GetWebCompanionUrl"); return null; }
        }

        private void SetState(bool running, bool connected, string? statusText, string? lastError)
        {
            lock (_stateLock)
            {
                _isRunning = running;
                _isConnected = connected;
                if (statusText != null) _statusText = statusText;
                if (lastError != null) _lastError = lastError;
                if (!connected)
                    _botUserId = "";
            }
            RaiseStateChanged();
        }

        private void RaiseStateChanged()
        {
            try { StateChanged?.Invoke(); } catch { }
        }

        private static HttpRequestMessage CreateDiscordRequest(HttpMethod method, string url, string token)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bot", token);
            return req;
        }

        private static string FormatHttpError(HttpStatusCode code, bool isChannelRequest)
        {
            return code switch
            {
                HttpStatusCode.Unauthorized => "Неверный токен бота Discord (401). Проверьте токен в Discord Developer Portal.",
                HttpStatusCode.Forbidden => isChannelRequest
                    ? "Нет доступа к каналу Discord (403). Убедитесь, что бот приглашён на сервер и имеет права на просмотр и отправку сообщений."
                    : "Доступ запрещён Discord API (403). Проверьте права бота.",
                HttpStatusCode.NotFound => isChannelRequest
                    ? "Канал Discord не найден (404). Проверьте ID канала."
                    : "Ресурс Discord API не найден (404).",
                HttpStatusCode.TooManyRequests => "Превышен лимит запросов Discord (429). Подождите немного и повторите.",
                _ => $"Ошибка Discord API: HTTP {(int)code} ({code})."
            };
        }

        private static string ParseBotUsername(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                string username = GetJsonString(doc.RootElement, "username");
                string disc = GetJsonString(doc.RootElement, "discriminator");
                if (string.IsNullOrWhiteSpace(username)) return "DiscordBot";
                return (!string.IsNullOrWhiteSpace(disc) && disc != "0") ? $"{username}#{disc}" : username;
            }
            catch
            {
                return "DiscordBot";
            }
        }

        private static (string Name, string GuildId) ParseChannelInfo(string json, string fallbackId)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                string name = GetJsonString(doc.RootElement, "name");
                string guildId = GetJsonString(doc.RootElement, "guild_id");
                return (string.IsNullOrWhiteSpace(name) ? fallbackId : name, guildId);
            }
            catch
            {
                return (fallbackId, "");
            }
        }

        private static string GetJsonString(JsonElement obj, string propName)
        {
            if (obj.ValueKind == JsonValueKind.Object &&
                obj.TryGetProperty(propName, out JsonElement el) &&
                el.ValueKind == JsonValueKind.String)
            {
                return el.GetString() ?? "";
            }
            return "";
        }

        private static string ParseJsonId(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                return GetJsonString(doc.RootElement, "id");
            }
            catch
            {
                return "";
            }
        }

        private static int GetJsonInt(JsonElement obj, string propName, int fallback)
        {
            if (obj.ValueKind == JsonValueKind.Object &&
                obj.TryGetProperty(propName, out JsonElement el) &&
                el.ValueKind == JsonValueKind.Number &&
                el.TryGetInt32(out int val))
            {
                return val;
            }
            return fallback;
        }

        private static string NormalizeToken(string? raw)
        {
            string t = (raw ?? "").Trim();
            t = TrimSurroundingQuotes(t);
            if (t.StartsWith("Bot ", StringComparison.OrdinalIgnoreCase))
                t = t[4..].Trim();
            t = TrimSurroundingQuotes(t);
            return t;
        }

        private static string TrimSurroundingQuotes(string s)
        {
            while (s.Length >= 2 &&
                   ((s[0] == '"' && s[^1] == '"') || (s[0] == '\'' && s[^1] == '\'')))
            {
                s = s[1..^1].Trim();
            }
            return s.Trim('"', '\'').Trim();
        }

        private static bool IsHexString(string s)
        {
            foreach (char ch in s)
            {
                bool isHex = (ch >= '0' && ch <= '9')
                          || (ch >= 'a' && ch <= 'f')
                          || (ch >= 'A' && ch <= 'F');
                if (!isHex) return false;
            }
            return s.Length > 0;
        }

        private static bool IsAllDigits(string s)
        {
            foreach (char ch in s)
            {
                if (ch < '0' || ch > '9') return false;
            }
            return s.Length > 0;
        }

        private static bool IsValidSnowflake(string id)
        {
            if (id.Length < 10 || id.Length > 25) return false;
            return IsAllDigits(id);
        }

        private static string CleanSingleLine(string? raw, int maxLen, string fallback)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;
            var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
            bool prevSpace = false;
            foreach (char ch in raw)
            {
                if (ch == '\r' || ch == '\n' || ch == '\t' || char.IsControl(ch))
                {
                    if (!prevSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                    continue;
                }
                if (ch == ' ')
                {
                    if (!prevSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                    continue;
                }
                sb.Append(ch);
                prevSpace = false;
                if (sb.Length >= maxLen) break;
            }
            string result = sb.ToString().Trim();
            return string.IsNullOrEmpty(result) ? fallback : result;
        }

        private static string NeutralizeMentions(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text
                .Replace("@everyone", "@\u200Beveryone", StringComparison.OrdinalIgnoreCase)
                .Replace("@here", "@\u200Bhere", StringComparison.OrdinalIgnoreCase);
        }

        private static string SanitizeMessage(string msg, string token)
        {
            if (string.IsNullOrEmpty(msg)) return "";
            if (!string.IsNullOrEmpty(token))
                return msg.Replace(token, "[redacted]", StringComparison.Ordinal);
            return msg;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(DiscordBotService));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                _outboundQueue?.Writer.TryComplete();
                _runCts?.Cancel();
            }
            catch
            {
            }

            try { _runCts?.Dispose(); } catch { }
            try { _http.Dispose(); } catch { }
            try { _lifecycleLock.Dispose(); } catch { }
        }
    }
}
