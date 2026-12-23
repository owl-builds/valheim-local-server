using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace ValheimServerPanel.Services
{
    public enum ServerNotificationEventKind
    {
        ServerStarted,
        ServerStopped,
        ServerCrashed,
        PlayerJoined,
        PlayerLeft,
        BackupCreated,
        HealthAlert,
        ScheduledRestart,
        Custom,
        Test
    }

    public sealed class NotificationConfig
    {
        public bool Enabled { get; set; }
        public string Channel { get; set; } = "Discord"; // Discord | Telegram
        public string DiscordWebhookUrl { get; set; } = "";
        public string TelegramBotToken { get; set; } = "";
        public string TelegramChatId { get; set; } = "";
        public bool NotifyServerStarted { get; set; } = true;
        public bool NotifyServerStopped { get; set; } = true;
        public bool NotifyServerCrashed { get; set; } = true;
        public bool NotifyPlayerJoinLeave { get; set; } = true;
        public bool NotifyBackupCreated { get; set; }
        public bool NotifyHealthAlert { get; set; } = true;
        public int CooldownSeconds { get; set; } = 10;

        public NotificationConfig Clone() => new()
        {
            Enabled = Enabled,
            Channel = Channel,
            DiscordWebhookUrl = DiscordWebhookUrl,
            TelegramBotToken = TelegramBotToken,
            TelegramChatId = TelegramChatId,
            NotifyServerStarted = NotifyServerStarted,
            NotifyServerStopped = NotifyServerStopped,
            NotifyServerCrashed = NotifyServerCrashed,
            NotifyPlayerJoinLeave = NotifyPlayerJoinLeave,
            NotifyBackupCreated = NotifyBackupCreated,
            NotifyHealthAlert = NotifyHealthAlert,
            CooldownSeconds = CooldownSeconds
        };
    }

    public sealed class WebhookSendResult
    {
        public bool Ok { get; init; }
        public int StatusCode { get; init; }
        public string Message { get; init; } = "";
    }

    /// <summary>
    /// Защита секретов (Discord Webhook URL, Telegram Bot Token) через Windows DPAPI (CurrentUser).
    /// Без внешних пакетов и unsafe-кода.
    /// </summary>
    internal static class DpapiSecretProtector
    {
        private const string Prefix = "dpapi:";
        private const int CryptProtectUiForbidden = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(
            ref DataBlob pDataIn,
            string? szDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(
            ref DataBlob pDataIn,
            IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        public static string Protect(string? plainText)
        {
            if (string.IsNullOrEmpty(plainText))
                return "";
            if (plainText.StartsWith(Prefix, StringComparison.Ordinal))
                return plainText;

            byte[] input = Encoding.UTF8.GetBytes(plainText);
            IntPtr inPtr = Marshal.AllocHGlobal(input.Length);
            DataBlob outBlob = default;
            try
            {
                Marshal.Copy(input, 0, inPtr, input.Length);
                var inBlob = new DataBlob { cbData = input.Length, pbData = inPtr };
                bool ok = CryptProtectData(
                    ref inBlob,
                    "ValheimServerPanelSecret",
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outBlob);

                if (!ok || outBlob.pbData == IntPtr.Zero || outBlob.cbData <= 0)
                    return plainText;

                byte[] protectedBytes = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, protectedBytes, 0, outBlob.cbData);
                return Prefix + Convert.ToBase64String(protectedBytes);
            }
            catch
            {
                return plainText;
            }
            finally
            {
                Marshal.FreeHGlobal(inPtr);
                if (outBlob.pbData != IntPtr.Zero)
                    LocalFree(outBlob.pbData);
            }
        }

        public static string Unprotect(string? storedValue)
        {
            if (string.IsNullOrEmpty(storedValue))
                return "";
            if (!storedValue.StartsWith(Prefix, StringComparison.Ordinal))
                return storedValue;

            byte[] encrypted;
            try
            {
                encrypted = Convert.FromBase64String(storedValue[Prefix.Length..]);
            }
            catch
            {
                return "";
            }

            if (encrypted.Length == 0)
                return "";

            IntPtr inPtr = Marshal.AllocHGlobal(encrypted.Length);
            DataBlob outBlob = default;
            try
            {
                Marshal.Copy(encrypted, 0, inPtr, encrypted.Length);
                var inBlob = new DataBlob { cbData = encrypted.Length, pbData = inPtr };
                bool ok = CryptUnprotectData(
                    ref inBlob,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outBlob);

                if (!ok || outBlob.pbData == IntPtr.Zero || outBlob.cbData <= 0)
                    return "";

                byte[] plainBytes = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, plainBytes, 0, outBlob.cbData);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                return "";
            }
            finally
            {
                Marshal.FreeHGlobal(inPtr);
                if (outBlob.pbData != IntPtr.Zero)
                    LocalFree(outBlob.pbData);
            }
        }
    }

    /// <summary>
    /// Лёгкая неблокирующая отправка уведомлений в Discord Webhook и Telegram Bot API.
    /// Очередь ограничена, защита от спама по кулдауну, таймаут HTTP 8 секунд.
    /// </summary>
    public sealed class WebhookNotificationService : IDisposable
    {
        private const int DiscordGoldColor = 0xC99A49;
        private const int DiscordGreenColor = 0x22C55E;
        private const int DiscordAmberColor = 0xE09F3E;
        private const int DiscordRedColor = 0xC94A4A;

        private sealed record NotificationWorkItem(
            ServerNotificationEventKind Kind,
            string CooldownKey,
            string Title,
            string Description,
            int ColorRgb,
            IReadOnlyList<(string Name, string Value, bool Inline)> Fields);

        private readonly HttpClient _http;
        private readonly Channel<NotificationWorkItem> _queue;
        private readonly ConcurrentDictionary<string, DateTime> _lastSentUtc = new(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _workerTask;
        private readonly object _cfgLock = new();
        private NotificationConfig _config = new();
        private bool _disposed;

        public event Action<string>? StatusMessage;

        public WebhookNotificationService()
        {
            _http = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(8)
            };

            _queue = Channel.CreateBounded<NotificationWorkItem>(new BoundedChannelOptions(64)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });

            _workerTask = Task.Run(ConsumeLoopAsync);
        }

        public NotificationConfig GetConfigSnapshot()
        {
            lock (_cfgLock)
            {
                return _config.Clone();
            }
        }

        public void UpdateConfig(NotificationConfig config)
        {
            if (config == null) return;
            lock (_cfgLock)
            {
                _config = config.Clone();
                _config.DiscordWebhookUrl = DpapiSecretProtector.Unprotect(_config.DiscordWebhookUrl);
                _config.TelegramBotToken = DpapiSecretProtector.Unprotect(_config.TelegramBotToken);
            }
        }

        public void NotifyServerStarted(string serverName, string worldName, string address)
        {
            var fields = new List<(string, string, bool)>
            {
                ("Сервер", string.IsNullOrWhiteSpace(serverName) ? "Valheim" : serverName, true),
                ("Мир", string.IsNullOrWhiteSpace(worldName) ? "-" : worldName, true)
            };
            if (!string.IsNullOrWhiteSpace(address))
                fields.Add(("Адрес для входа", address, false));

            Enqueue(
                ServerNotificationEventKind.ServerStarted,
                "server_started",
                "Сервер запущен и готов к входу",
                "Мир загружен, игровой порт открыт и принимает подключения.",
                DiscordGreenColor,
                fields);
        }

        public void NotifyServerStopped(string serverName, string reason)
        {
            var fields = new List<(string, string, bool)>
            {
                ("Сервер", string.IsNullOrWhiteSpace(serverName) ? "Valheim" : serverName, true),
                ("Причина", string.IsNullOrWhiteSpace(reason) ? "Штатная остановка" : reason, true)
            };

            Enqueue(
                ServerNotificationEventKind.ServerStopped,
                "server_stopped",
                "Сервер остановлен",
                "Работа игрового сервера завершена.",
                DiscordAmberColor,
                fields);
        }

        public void NotifyServerCrashed(string serverName, string details)
        {
            var fields = new List<(string, string, bool)>
            {
                ("Сервер", string.IsNullOrWhiteSpace(serverName) ? "Valheim" : serverName, true),
                ("Детали", string.IsNullOrWhiteSpace(details) ? "Выполняется перезапуск" : details, false)
            };

            Enqueue(
                ServerNotificationEventKind.ServerCrashed,
                "server_crashed",
                "Аварийный перезапуск сервера",
                "Процесс valheim_server.exe завершился неожиданно.",
                DiscordRedColor,
                fields);
        }

        public void NotifyPlayerJoined(string playerName, int onlineCount, int maxPlayers = 10)
        {
            string safeName = string.IsNullOrWhiteSpace(playerName) ? "Игрок" : playerName;
            var fields = new List<(string, string, bool)>
            {
                ("Игрок", safeName, true),
                ("Онлайн", $"{Math.Max(0, onlineCount)}/{Math.Max(1, maxPlayers)}", true)
            };

            Enqueue(
                ServerNotificationEventKind.PlayerJoined,
                "player_join_" + safeName,
                "Игрок подключился",
                $"{safeName} вошёл в мир.",
                DiscordGreenColor,
                fields);
        }

        public void NotifyPlayerLeft(string playerName, int onlineCount, int maxPlayers = 10)
        {
            string safeName = string.IsNullOrWhiteSpace(playerName) ? "Игрок" : playerName;
            var fields = new List<(string, string, bool)>
            {
                ("Игрок", safeName, true),
                ("Онлайн", $"{Math.Max(0, onlineCount)}/{Math.Max(1, maxPlayers)}", true)
            };

            Enqueue(
                ServerNotificationEventKind.PlayerLeft,
                "player_leave_" + safeName,
                "Игрок вышел с сервера",
                $"{safeName} покинул мир.",
                DiscordGoldColor,
                fields);
        }

        public void NotifyBackupCreated(string worldName, string fileName, double sizeMb)
        {
            string sizeText = sizeMb >= 0.01 ? $"{sizeMb:0.00} МБ" : "< 0.01 МБ";
            var fields = new List<(string, string, bool)>
            {
                ("Мир", string.IsNullOrWhiteSpace(worldName) ? "-" : worldName, true),
                ("Размер", sizeText, true),
                ("Архив", string.IsNullOrWhiteSpace(fileName) ? "-" : fileName, false)
            };

            Enqueue(
                ServerNotificationEventKind.BackupCreated,
                "backup_created",
                "Создана резервная копия мира",
                "Сохранение успешно упаковано в архив.",
                DiscordGoldColor,
                fields);
        }

        public void NotifyHealthAlert(string metricName, string message)
        {
            string safeMetric = string.IsNullOrWhiteSpace(metricName) ? "Ресурсы" : metricName;
            var fields = new List<(string, string, bool)>
            {
                ("Показатель", safeMetric, true)
            };

            Enqueue(
                ServerNotificationEventKind.HealthAlert,
                "health_" + safeMetric,
                "Предупреждение о состоянии сервера",
                string.IsNullOrWhiteSpace(message) ? "Обнаружено отклонение метрики сервера." : message,
                DiscordRedColor,
                fields);
        }

        public void NotifyCustom(string title, string description, ServerNotificationEventKind kind = ServerNotificationEventKind.Custom)
        {
            int color = kind switch
            {
                ServerNotificationEventKind.ServerStarted => DiscordGreenColor,
                ServerNotificationEventKind.ServerCrashed or ServerNotificationEventKind.HealthAlert => DiscordRedColor,
                ServerNotificationEventKind.ServerStopped or ServerNotificationEventKind.ScheduledRestart => DiscordAmberColor,
                _ => DiscordGoldColor
            };

            Enqueue(kind, "custom_" + kind, title, description, color, Array.Empty<(string, string, bool)>());
        }

        public async Task<WebhookSendResult> SendTestAsync(NotificationConfig? overrideConfig = null, CancellationToken ct = default)
        {
            NotificationConfig cfg = overrideConfig != null ? overrideConfig.Clone() : GetConfigSnapshot();
            cfg.DiscordWebhookUrl = DpapiSecretProtector.Unprotect(cfg.DiscordWebhookUrl);
            cfg.TelegramBotToken = DpapiSecretProtector.Unprotect(cfg.TelegramBotToken);

            var fields = new List<(string, string, bool)>
            {
                ("Канал", string.Equals(cfg.Channel, "Telegram", StringComparison.OrdinalIgnoreCase) ? "Telegram Bot API" : "Discord Webhook", true),
                ("Статус", "Проверка доставки прошла", true),
                ("Время", DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss"), false)
            };

            var item = new NotificationWorkItem(
                ServerNotificationEventKind.Test,
                "test",
                "Тестовое уведомление: Панель сервера Valheim",
                "Связь с панелью управления настроена корректно. Уведомления о событиях сервера будут приходить сюда.",
                DiscordGoldColor,
                fields);

            return await SendCoreAsync(cfg, item, ct).ConfigureAwait(false);
        }

        private void Enqueue(
            ServerNotificationEventKind kind,
            string cooldownKey,
            string title,
            string description,
            int colorRgb,
            IReadOnlyList<(string Name, string Value, bool Inline)> fields)
        {
            if (_disposed) return;

            NotificationConfig cfg = GetConfigSnapshot();
            if (!cfg.Enabled) return;
            if (!IsEventEnabled(cfg, kind)) return;

            int cooldownSec = Math.Max(0, cfg.CooldownSeconds);
            if (kind == ServerNotificationEventKind.HealthAlert)
                cooldownSec = Math.Max(60, cooldownSec);

            DateTime nowUtc = DateTime.UtcNow;
            if (cooldownSec > 0 && _lastSentUtc.TryGetValue(cooldownKey, out DateTime prevUtc))
            {
                if ((nowUtc - prevUtc).TotalSeconds < cooldownSec)
                    return;
            }
            _lastSentUtc[cooldownKey] = nowUtc;

            var item = new NotificationWorkItem(kind, cooldownKey, title, description, colorRgb, fields);
            _queue.Writer.TryWrite(item);
        }

        private static bool IsEventEnabled(NotificationConfig cfg, ServerNotificationEventKind kind) => kind switch
        {
            ServerNotificationEventKind.ServerStarted => cfg.NotifyServerStarted,
            ServerNotificationEventKind.ServerStopped => cfg.NotifyServerStopped,
            ServerNotificationEventKind.ServerCrashed => cfg.NotifyServerCrashed,
            ServerNotificationEventKind.PlayerJoined => cfg.NotifyPlayerJoinLeave,
            ServerNotificationEventKind.PlayerLeft => cfg.NotifyPlayerJoinLeave,
            ServerNotificationEventKind.BackupCreated => cfg.NotifyBackupCreated,
            ServerNotificationEventKind.HealthAlert => cfg.NotifyHealthAlert,
            ServerNotificationEventKind.ScheduledRestart => cfg.NotifyServerStopped || cfg.NotifyServerStarted,
            _ => true
        };

        private async Task ConsumeLoopAsync()
        {
            try
            {
                while (await _queue.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
                {
                    while (_queue.Reader.TryRead(out var item))
                    {
                        NotificationConfig cfg = GetConfigSnapshot();
                        if (!cfg.Enabled) continue;

                        var res = await SendCoreAsync(cfg, item, _cts.Token).ConfigureAwait(false);
                        if (!res.Ok)
                            StatusMessage?.Invoke($"Уведомление не доставлено: {res.Message}");
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                StatusMessage?.Invoke($"Ошибка очереди уведомлений: {ex.Message}");
            }
        }

        private async Task<WebhookSendResult> SendCoreAsync(NotificationConfig cfg, NotificationWorkItem item, CancellationToken ct)
        {
            try
            {
                if (string.Equals(cfg.Channel, "Telegram", StringComparison.OrdinalIgnoreCase))
                    return await SendTelegramAsync(cfg, item, ct).ConfigureAwait(false);

                return await SendDiscordAsync(cfg, item, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                return new WebhookSendResult { Ok = false, Message = "Таймаут запроса (8 сек). Проверьте соединение или URL." };
            }
            catch (Exception ex)
            {
                return new WebhookSendResult { Ok = false, Message = ex.Message };
            }
        }

        private async Task<WebhookSendResult> SendDiscordAsync(NotificationConfig cfg, NotificationWorkItem item, CancellationToken ct)
        {
            string url = (cfg.DiscordWebhookUrl ?? "").Trim();
            if (string.IsNullOrWhiteSpace(url))
                return new WebhookSendResult { Ok = false, Message = "Не указан Discord Webhook URL." };

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                return new WebhookSendResult { Ok = false, Message = "Некорректный формат Discord Webhook URL." };
            }

            var fieldsPayload = new List<object>(item.Fields.Count);
            foreach (var (name, value, inline) in item.Fields)
            {
                fieldsPayload.Add(new
                {
                    name,
                    value = string.IsNullOrWhiteSpace(value) ? "-" : value,
                    inline
                });
            }

            var payload = new
            {
                username = "Панель сервера Valheim",
                embeds = new[]
                {
                    new
                    {
                        title = item.Title,
                        description = item.Description,
                        color = item.ColorRgb,
                        timestamp = DateTimeOffset.UtcNow.ToString("o"),
                        fields = fieldsPayload,
                        footer = new
                        {
                            text = "Панель сервера Valheim"
                        }
                    }
                }
            };

            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(uri, content, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;

            if (resp.IsSuccessStatusCode)
                return new WebhookSendResult { Ok = true, StatusCode = code, Message = $"Доставлено в Discord (HTTP {code})." };

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string shortErr = body.Length > 180 ? body[..180] : body;
            return new WebhookSendResult
            {
                Ok = false,
                StatusCode = code,
                Message = $"Discord вернул HTTP {code}: {shortErr}"
            };
        }

        private async Task<WebhookSendResult> SendTelegramAsync(NotificationConfig cfg, NotificationWorkItem item, CancellationToken ct)
        {
            string token = (cfg.TelegramBotToken ?? "").Trim();
            string chatId = (cfg.TelegramChatId ?? "").Trim();
            if (string.IsNullOrWhiteSpace(token))
                return new WebhookSendResult { Ok = false, Message = "Не указан Telegram Bot Token." };
            if (string.IsNullOrWhiteSpace(chatId))
                return new WebhookSendResult { Ok = false, Message = "Не указан Telegram Chat ID." };

            var sb = new StringBuilder();
            sb.Append("<b>").Append(WebUtility.HtmlEncode(item.Title)).Append("</b>");
            if (!string.IsNullOrWhiteSpace(item.Description))
            {
                sb.Append('\n').Append(WebUtility.HtmlEncode(item.Description));
            }
            if (item.Fields.Count > 0)
            {
                sb.Append('\n');
                foreach (var (name, value, _) in item.Fields)
                {
                    sb.Append('\n')
                      .Append("<b>").Append(WebUtility.HtmlEncode(name)).Append(":</b> ")
                      .Append(WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(value) ? "-" : value));
                }
            }
            sb.Append("\n\n<i>Панель сервера Valheim</i>");

            string url = $"https://api.telegram.org/bot{token}/sendMessage";
            var payload = new
            {
                chat_id = chatId,
                text = sb.ToString(),
                parse_mode = "HTML",
                disable_web_page_preview = true
            };

            string json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(url, content, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;

            if (resp.IsSuccessStatusCode)
                return new WebhookSendResult { Ok = true, StatusCode = code, Message = $"Доставлено в Telegram (HTTP {code})." };

            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string shortErr = body.Length > 180 ? body[..180] : body;
            return new WebhookSendResult
            {
                Ok = false,
                StatusCode = code,
                Message = $"Telegram вернул HTTP {code}: {shortErr}"
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _queue.Writer.TryComplete();
            try { _cts.Cancel(); } catch { }
            try { _workerTask.Wait(TimeSpan.FromSeconds(1)); } catch { }
            _cts.Dispose();
            _http.Dispose();
        }
    }
}
