using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ValheimServerPanel.Services
{
    public enum AiProviderPreset
    {
        Gemini = 0,
        OpenAiCompatible = 1,
        Ollama = 2
    }

    public sealed class AiAssistantSettings
    {
        public AiProviderPreset Provider { get; set; } = AiProviderPreset.Gemini;
        public string Model { get; set; } = "gemini-2.5-flash";
        public string EndpointUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
        public string EncryptedApiKey { get; set; } = "";
        public double Temperature { get; set; } = 0.35;
        public bool IncludeLiveContext { get; set; } = true;
    }

    public sealed class AiServerContextSnapshot
    {
        public string ServerStatus { get; set; } = "Остановлен";
        public bool IsServerRunning { get; set; }
        public string ServerName { get; set; } = "";
        public string WorldName { get; set; } = "";
        public string UptimeText { get; set; } = "-";
        public double TickRate { get; set; }
        public double TickTimeMs { get; set; }
        public double MaxTickTimeMs { get; set; }
        public double CpuPercent { get; set; }
        public double RamGb { get; set; }
        public double RamBudgetGb { get; set; }
        public int PlayerCount { get; set; }
        public int MaxPlayers { get; set; } = 10;
        public List<string> OnlinePlayerNames { get; set; } = new();
        public string ZeroTierIp { get; set; } = "";
        public int Port { get; set; } = 2456;
        public bool FirewallOk { get; set; }
        public string FirewallSummary { get; set; } = "";
        public int ServerModsCount { get; set; }
        public int ClientModsCount { get; set; }
        public int WarningModsCount { get; set; }
        public List<string> RecentEventsAndErrors { get; set; } = new();
        public string KeySettingsSummary { get; set; } = "";
        public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;

        public AiServerContextSnapshot Clone()
        {
            return new AiServerContextSnapshot
            {
                ServerStatus = ServerStatus,
                IsServerRunning = IsServerRunning,
                ServerName = ServerName,
                WorldName = WorldName,
                UptimeText = UptimeText,
                TickRate = TickRate,
                TickTimeMs = TickTimeMs,
                MaxTickTimeMs = MaxTickTimeMs,
                CpuPercent = CpuPercent,
                RamGb = RamGb,
                RamBudgetGb = RamBudgetGb,
                PlayerCount = PlayerCount,
                MaxPlayers = MaxPlayers,
                OnlinePlayerNames = OnlinePlayerNames != null ? new List<string>(OnlinePlayerNames) : new List<string>(),
                ZeroTierIp = ZeroTierIp,
                Port = Port,
                FirewallOk = FirewallOk,
                FirewallSummary = FirewallSummary,
                ServerModsCount = ServerModsCount,
                ClientModsCount = ClientModsCount,
                WarningModsCount = WarningModsCount,
                RecentEventsAndErrors = RecentEventsAndErrors != null ? new List<string>(RecentEventsAndErrors.Take(15)) : new List<string>(),
                KeySettingsSummary = KeySettingsSummary,
                CapturedAtUtc = CapturedAtUtc
            };
        }
    }

    public sealed class AiChatMessage
    {
        public string Role { get; set; } = "assistant";
        public string Text { get; set; } = "";
        public DateTime Timestamp { get; set; } = DateTime.Now;
        public string? SuggestedCommand { get; set; }
        public bool IsError { get; set; }
    }

    public sealed class AiConnectionTestResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public long LatencyMs { get; set; }
        public string ModelUsed { get; set; } = "";
    }

    /// <summary>
    /// Встроенный ИИ-помощник администратора ValheimServerPanel.
    /// Работает строго в режиме советника (read-only контекст). API-ключ шифруется через Windows DPAPI.
    /// </summary>
    public sealed class AiAssistantService : IDisposable
    {
        private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("ValheimServerPanel.AiAssistant.DPAPI.v1");

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private static readonly Regex CmdLineRegex = new(
            @"^\s*CMD:\s*`?([^\r\n`]+?)`?\s*$",
            RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex BacktickCommandRegex = new(
            @"`(/?(?:save|sleep|stopevent|info|ping|kick|ban|unban|banned|help|lodbias|devcommands|env|resetenv|tod|skiptime|wind|resetwind|randomevent|removedrops|pos)(?:\s+[^`\r\n]{1,60})?)`",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly object _sync = new();
        private readonly HttpClient _http;
        private readonly string _settingsPath;
        private AiAssistantSettings _settings;
        private AiServerContextSnapshot _latestContext = new();
        private bool _disposed;

        public const string DefaultGeminiBaseUrl = "https://generativelanguage.googleapis.com/v1beta";
        public const string DefaultGeminiModel = "gemini-2.5-flash";
        public const string DefaultOpenRouterEndpoint = "https://openrouter.ai/api/v1/chat/completions";
        public const string DefaultOpenRouterModel = "openai/gpt-4o-mini";
        public const string DefaultOllamaEndpoint = "http://127.0.0.1:11434/v1/chat/completions";
        public const string DefaultOllamaModel = "llama3.2";

        public AiAssistantService(string? settingsPathOverride = null)
        {
            _settingsPath = string.IsNullOrWhiteSpace(settingsPathOverride)
                ? GetDefaultSettingsPath()
                : settingsPathOverride;

            _http = new HttpClient
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("ValheimServerPanel/1.0");

            _settings = LoadSettingsFromDisk();
        }

        public static string GetDefaultSettingsPath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "ValheimServerPanel", "ai_assistant.json");
        }

        public string SettingsPath => _settingsPath;

        public AiAssistantSettings GetSettingsCopy()
        {
            lock (_sync)
            {
                return new AiAssistantSettings
                {
                    Provider = _settings.Provider,
                    Model = _settings.Model,
                    EndpointUrl = _settings.EndpointUrl,
                    EncryptedApiKey = _settings.EncryptedApiKey,
                    Temperature = _settings.Temperature,
                    IncludeLiveContext = _settings.IncludeLiveContext
                };
            }
        }

        public void SaveSettings(AiAssistantSettings settings, string? newPlainApiKey = null, bool clearApiKey = false)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));

            lock (_sync)
            {
                string encrypted = _settings.EncryptedApiKey;
                if (clearApiKey)
                {
                    encrypted = "";
                }
                else if (!string.IsNullOrWhiteSpace(newPlainApiKey))
                {
                    encrypted = ProtectSecret(newPlainApiKey.Trim());
                }
                else if (!string.IsNullOrWhiteSpace(settings.EncryptedApiKey))
                {
                    encrypted = settings.EncryptedApiKey;
                }

                string normalizedEndpoint = string.IsNullOrWhiteSpace(settings.EndpointUrl)
                    ? GetDefaultEndpoint(settings.Provider)
                    : settings.EndpointUrl.Trim();

                string normalizedModel = string.IsNullOrWhiteSpace(settings.Model)
                    ? GetDefaultModel(settings.Provider)
                    : settings.Model.Trim();

                _settings = new AiAssistantSettings
                {
                    Provider = settings.Provider,
                    Model = normalizedModel,
                    EndpointUrl = normalizedEndpoint,
                    EncryptedApiKey = encrypted,
                    Temperature = Math.Clamp(settings.Temperature, 0.0, 1.2),
                    IncludeLiveContext = settings.IncludeLiveContext
                };

                WriteSettingsToDisk(_settings);
            }
        }

        public bool HasStoredApiKey()
        {
            lock (_sync)
            {
                return !string.IsNullOrEmpty(UnprotectSecret(_settings.EncryptedApiKey));
            }
        }

        public bool IsReadyWithoutSetup()
        {
            lock (_sync)
            {
                if (_settings.Provider == AiProviderPreset.Ollama)
                    return true;
                return !string.IsNullOrEmpty(UnprotectSecret(_settings.EncryptedApiKey));
            }
        }

        public string GetMaskedApiKey()
        {
            string plain;
            lock (_sync)
            {
                plain = UnprotectSecret(_settings.EncryptedApiKey);
            }

            if (string.IsNullOrEmpty(plain))
                return "";

            if (plain.Length <= 8)
                return new string('*', plain.Length);

            return $"{plain[..4]}...{plain[^4..]}";
        }

        public void UpdateContext(AiServerContextSnapshot ctx)
        {
            if (ctx == null) return;
            lock (_sync)
            {
                _latestContext = ctx.Clone();
                if (_latestContext.CapturedAtUtc == default)
                    _latestContext.CapturedAtUtc = DateTime.UtcNow;
            }
        }

        public AiServerContextSnapshot GetCurrentContext()
        {
            lock (_sync)
            {
                return _latestContext.Clone();
            }
        }

        public static string GetProviderDisplayName(AiProviderPreset preset) => preset switch
        {
            AiProviderPreset.Gemini => "Google Gemini",
            AiProviderPreset.OpenAiCompatible => "OpenAI / OpenRouter / Groq",
            AiProviderPreset.Ollama => "Локальная Ollama",
            _ => "API"
        };

        public static string GetDefaultEndpoint(AiProviderPreset preset) => preset switch
        {
            AiProviderPreset.Gemini => DefaultGeminiBaseUrl,
            AiProviderPreset.OpenAiCompatible => DefaultOpenRouterEndpoint,
            AiProviderPreset.Ollama => DefaultOllamaEndpoint,
            _ => DefaultGeminiBaseUrl
        };

        public static string GetDefaultModel(AiProviderPreset preset) => preset switch
        {
            AiProviderPreset.Gemini => DefaultGeminiModel,
            AiProviderPreset.OpenAiCompatible => DefaultOpenRouterModel,
            AiProviderPreset.Ollama => DefaultOllamaModel,
            _ => DefaultGeminiModel
        };

        public static IReadOnlyList<string> GetSuggestedModels(AiProviderPreset preset) => preset switch
        {
            AiProviderPreset.Gemini => new[]
            {
                "gemini-2.5-flash",
                "gemini-2.5-pro",
                "gemini-2.0-flash"
            },
            AiProviderPreset.OpenAiCompatible => new[]
            {
                "openai/gpt-4o-mini",
                "deepseek/deepseek-chat",
                "google/gemini-2.5-flash",
                "llama-3.3-70b-versatile",
                "gpt-4o-mini"
            },
            AiProviderPreset.Ollama => new[]
            {
                "llama3.2",
                "qwen2.5:7b",
                "mistral",
                "gemma3:4b"
            },
            _ => Array.Empty<string>()
        };

        public static string GetProviderKeyGuide(AiProviderPreset preset) => preset switch
        {
            AiProviderPreset.Gemini =>
                "Бесплатный ключ за 1 минуту: откройте Google AI Studio (aistudio.google.com/apikey), войдите в Google-аккаунт, нажмите \"Create API key\" и вставьте ключ ниже. Ключ хранится в зашифрованном виде на этом ПК.",
            AiProviderPreset.OpenAiCompatible =>
                "Подходит любой OpenAI-совместимый сервис: OpenRouter (openrouter.ai/keys, есть бесплатные модели), Groq (console.groq.com/keys), DeepSeek или OpenAI. Укажите URL /v1/chat/completions, модель и ключ.",
            AiProviderPreset.Ollama =>
                "Работает полностью локально и бесплатно без ключа: установите Ollama (ollama.com), выполните в терминале \"ollama pull llama3.2\" и нажмите \"Найти модели\".",
            _ => ""
        };

        public static string GetProviderKeyUrl(AiProviderPreset preset) => preset switch
        {
            AiProviderPreset.Gemini => "https://aistudio.google.com/apikey",
            AiProviderPreset.OpenAiCompatible => "https://openrouter.ai/keys",
            AiProviderPreset.Ollama => "https://ollama.com/download",
            _ => "https://aistudio.google.com/apikey"
        };

        public async Task<bool> IsOllamaAvailableAsync(CancellationToken ct = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(2));
                using var resp = await _http.GetAsync("http://127.0.0.1:11434/api/tags", cts.Token).ConfigureAwait(false);
                return resp.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public async Task<List<string>> FetchOllamaModelsAsync(string? endpointUrl = null, CancellationToken ct = default)
        {
            var result = new List<string>();
            string tagsUrl = ResolveOllamaTagsUrl(endpointUrl);

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(4));

                using var resp = await _http.GetAsync(tagsUrl, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return result;

                string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("models", out JsonElement modelsEl) && modelsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in modelsEl.EnumerateArray())
                    {
                        if (item.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
                        {
                            string name = nameEl.GetString() ?? "";
                            if (!string.IsNullOrWhiteSpace(name) && !result.Contains(name, StringComparer.OrdinalIgnoreCase))
                                result.Add(name);
                        }
                    }
                }
            }
            catch
            {
                // Тихо возвращаем пустой список, если Ollama не запущена или недоступна.
            }

            return result;
        }

        public async Task<AiChatMessage> AskAsync(
            string userQuestion,
            IReadOnlyList<AiChatMessage>? history = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(userQuestion))
            {
                return new AiChatMessage
                {
                    Role = "assistant",
                    Text = "Введите вопрос или нажмите на один из готовых чипсов выше.",
                    Timestamp = DateTime.Now,
                    IsError = true
                };
            }

            AiAssistantSettings cfg;
            string apiKey;
            AiServerContextSnapshot ctx;

            lock (_sync)
            {
                cfg = new AiAssistantSettings
                {
                    Provider = _settings.Provider,
                    Model = _settings.Model,
                    EndpointUrl = _settings.EndpointUrl,
                    EncryptedApiKey = _settings.EncryptedApiKey,
                    Temperature = _settings.Temperature,
                    IncludeLiveContext = _settings.IncludeLiveContext
                };
                apiKey = UnprotectSecret(_settings.EncryptedApiKey);
                ctx = _latestContext.Clone();
            }

            if (cfg.Provider != AiProviderPreset.Ollama && string.IsNullOrWhiteSpace(apiKey))
            {
                return new AiChatMessage
                {
                    Role = "assistant",
                    Text = "Сначала добавьте API-ключ в карточке настройки сверху или переключитесь на локальную Ollama (работает без ключа).",
                    Timestamp = DateTime.Now,
                    IsError = true
                };
            }

            string systemPrompt = BuildSystemPrompt(cfg.IncludeLiveContext ? ctx : null);
            var trimmedHistory = (history ?? Array.Empty<AiChatMessage>())
                .Where(m => !m.IsError && !string.IsNullOrWhiteSpace(m.Text))
                .TakeLast(10)
                .ToList();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(25));

            try
            {
                string rawAnswer = cfg.Provider == AiProviderPreset.Gemini
                    ? await SendGeminiAsync(cfg, apiKey, systemPrompt, trimmedHistory, userQuestion.Trim(), cts.Token).ConfigureAwait(false)
                    : await SendOpenAiCompatibleAsync(cfg, apiKey, systemPrompt, trimmedHistory, userQuestion.Trim(), cts.Token).ConfigureAwait(false);

                string cleaned = SanitizeAssistantText(rawAnswer);
                string? suggestedCmd = ExtractSuggestedCommand(cleaned);

                return new AiChatMessage
                {
                    Role = "assistant",
                    Text = string.IsNullOrWhiteSpace(cleaned)
                        ? "Модель вернула пустой ответ. Попробуйте переформулировать вопрос."
                        : cleaned,
                    Timestamp = DateTime.Now,
                    SuggestedCommand = suggestedCmd,
                    IsError = false
                };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return ErrorMessage("Превышен таймаут ожидания ответа (25 сек). Проверьте интернет, скорость модели или статус локальной Ollama.");
            }
            catch (OperationCanceledException)
            {
                return ErrorMessage("Запрос отменён пользователем.");
            }
            catch (AiHttpException ex)
            {
                return ErrorMessage(ex.UserMessage);
            }
            catch (HttpRequestException ex)
            {
                if (cfg.Provider == AiProviderPreset.Ollama)
                    return ErrorMessage("Не удалось подключиться к локальной Ollama (127.0.0.1:11434). Убедитесь, что Ollama запущена.");
                return ErrorMessage($"Ошибка сети при обращении к API: {SanitizeAssistantText(ex.Message)}");
            }
            catch (Exception ex)
            {
                return ErrorMessage($"Не удалось получить ответ от помощника: {SanitizeAssistantText(ex.Message)}");
            }
        }

        public async Task<AiConnectionTestResult> TestConnectionAsync(CancellationToken ct = default)
        {
            var cfg = GetSettingsCopy();
            var sw = Stopwatch.StartNew();

            var response = await AskAsync(
                "Ответь одной короткой фразой: \"Связь с помощником работает\".",
                Array.Empty<AiChatMessage>(),
                ct).ConfigureAwait(false);

            sw.Stop();
            return new AiConnectionTestResult
            {
                Success = !response.IsError,
                Message = response.IsError
                    ? response.Text
                    : $"Подключение успешно ({sw.ElapsedMilliseconds} мс, модель {cfg.Model}).",
                LatencyMs = sw.ElapsedMilliseconds,
                ModelUsed = cfg.Model
            };
        }

        private async Task<string> SendGeminiAsync(
            AiAssistantSettings cfg,
            string apiKey,
            string systemPrompt,
            IReadOnlyList<AiChatMessage> history,
            string userQuestion,
            CancellationToken ct)
        {
            string baseUrl = string.IsNullOrWhiteSpace(cfg.EndpointUrl)
                ? DefaultGeminiBaseUrl
                : cfg.EndpointUrl.Trim().TrimEnd('/');
            string model = string.IsNullOrWhiteSpace(cfg.Model) ? DefaultGeminiModel : cfg.Model.Trim();

            string url = baseUrl.Contains(":generateContent", StringComparison.OrdinalIgnoreCase)
                ? baseUrl
                : $"{baseUrl}/models/{Uri.EscapeDataString(model)}:generateContent";

            var contents = new List<object>();
            foreach (var msg in history)
            {
                string geminiRole = string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase) ? "user" : "model";
                contents.Add(new
                {
                    role = geminiRole,
                    parts = new[] { new { text = msg.Text } }
                });
            }
            contents.Add(new
            {
                role = "user",
                parts = new[] { new { text = userQuestion } }
            });

            var payload = new
            {
                system_instruction = new
                {
                    parts = new[] { new { text = systemPrompt } }
                },
                contents,
                generationConfig = new
                {
                    temperature = Math.Clamp(cfg.Temperature, 0.0, 1.2),
                    maxOutputTokens = 1024
                }
            };

            string jsonBody = JsonSerializer.Serialize(payload);
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            };
            req.Headers.Add("x-goog-api-key", apiKey);

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            string respText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
                throw new AiHttpException(BuildFriendlyHttpError(resp.StatusCode, respText, AiProviderPreset.Gemini));

            using var doc = JsonDocument.Parse(respText);
            if (doc.RootElement.TryGetProperty("candidates", out JsonElement candidates) &&
                candidates.ValueKind == JsonValueKind.Array &&
                candidates.GetArrayLength() > 0)
            {
                var first = candidates[0];
                if (first.TryGetProperty("content", out JsonElement content) &&
                    content.TryGetProperty("parts", out JsonElement parts) &&
                    parts.ValueKind == JsonValueKind.Array)
                {
                    var sb = new StringBuilder();
                    foreach (var p in parts.EnumerateArray())
                    {
                        if (p.TryGetProperty("text", out JsonElement t) && t.ValueKind == JsonValueKind.String)
                        {
                            if (sb.Length > 0) sb.AppendLine();
                            sb.Append(t.GetString());
                        }
                    }
                    return sb.ToString();
                }
            }

            return "";
        }

        private async Task<string> SendOpenAiCompatibleAsync(
            AiAssistantSettings cfg,
            string apiKey,
            string systemPrompt,
            IReadOnlyList<AiChatMessage> history,
            string userQuestion,
            CancellationToken ct)
        {
            string url = string.IsNullOrWhiteSpace(cfg.EndpointUrl)
                ? GetDefaultEndpoint(cfg.Provider)
                : cfg.EndpointUrl.Trim();

            if (!url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) &&
                !url.Contains("/chat/completions?", StringComparison.OrdinalIgnoreCase))
            {
                string trimmed = url.TrimEnd('/');
                if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                    url = trimmed + "/chat/completions";
                else
                    url = trimmed + "/v1/chat/completions";
            }

            var messages = new List<object>
            {
                new { role = "system", content = systemPrompt }
            };
            foreach (var msg in history)
            {
                string role = string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase) ? "user" : "assistant";
                messages.Add(new { role, content = msg.Text });
            }
            messages.Add(new { role = "user", content = userQuestion });

            var payload = new
            {
                model = string.IsNullOrWhiteSpace(cfg.Model) ? GetDefaultModel(cfg.Provider) : cfg.Model.Trim(),
                messages,
                temperature = Math.Clamp(cfg.Temperature, 0.0, 1.2),
                max_tokens = 1024,
                stream = false
            };

            string jsonBody = JsonSerializer.Serialize(payload);
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            };

            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            if (cfg.Provider == AiProviderPreset.OpenAiCompatible &&
                url.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase))
            {
                req.Headers.TryAddWithoutValidation("X-Title", "ValheimServerPanel");
            }

            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            string respText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
                throw new AiHttpException(BuildFriendlyHttpError(resp.StatusCode, respText, cfg.Provider));

            using var doc = JsonDocument.Parse(respText);
            if (doc.RootElement.TryGetProperty("choices", out JsonElement choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (first.TryGetProperty("message", out JsonElement messageEl) &&
                    messageEl.TryGetProperty("content", out JsonElement contentEl))
                {
                    if (contentEl.ValueKind == JsonValueKind.String)
                        return contentEl.GetString() ?? "";

                    if (contentEl.ValueKind == JsonValueKind.Array)
                    {
                        var sb = new StringBuilder();
                        foreach (var part in contentEl.EnumerateArray())
                        {
                            if (part.TryGetProperty("text", out JsonElement t) && t.ValueKind == JsonValueKind.String)
                            {
                                if (sb.Length > 0) sb.AppendLine();
                                sb.Append(t.GetString());
                            }
                        }
                        return sb.ToString();
                    }
                }
            }

            return "";
        }

        private static string BuildSystemPrompt(AiServerContextSnapshot? ctx)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Ты встроенный ИИ-помощник администратора в программе ValheimServerPanel.");
            sb.AppendLine("Отвечай коротко, понятно, по-человечески и строго на русском языке, без воды.");
            sb.AppendLine("Оформление: НЕ используй длинное или среднее тире (используй обычный дефис \"-\", двоеточие или запятые).");
            sb.AppendLine("Терминология: для сервера никогда не пиши про клиентские кадры в секунду, используй только \"серверный тикрейт\" (т/с и мс, база движка FixedUpdate 50 Гц).");
            sb.AppendLine("Контекст продукта:");
            sb.AppendLine("- Сервер: Valheim Dedicated Server 1.0.32 (network version 42), форматы чанк-миров worlds_local\\<WorldName>\\_main.<N>.*.");
            sb.AppendLine("- Моды: BepInExPack Valheim 5.4.2360, Doorstop 4.6.0, мод-менеджер Gale (синхронизация sync_mods.ps1 отсеивает клиентские моды и не трогает локальные более свежие .cfg).");
            sb.AppendLine("- Сеть: ZeroTier + LAN, порты UDP 2456-2458, запуск штатно строго без -crossplay. При -public 0 Steam SDK не отвечает на A2S_INFO (порт 2457), это норма.");
            sb.AppendLine("- Бэкапы: backup_world.ps1 создаёт ZIP-архивы чанк-миров, восстановление делает prerestore-страховку.");
            sb.AppendLine("- Безопасность: ты работаешь строго в режиме советника (read-only). Ты не выполняешь команды сам и не изменяешь файлы. Если советуешь конкретную консольную команду Valheim, выведи её отдельной строкой в формате: CMD: <команда>.");

            if (ctx != null)
            {
                sb.AppendLine();
                sb.AppendLine("ТЕКУЩЕЕ СОСТОЯНИЕ СЕРВЕРА (живой срез):");
                sb.AppendLine($"- Статус: {ctx.ServerStatus} (запущен: {(ctx.IsServerRunning ? "да" : "нет")})");
                if (!string.IsNullOrWhiteSpace(ctx.ServerName))
                    sb.AppendLine($"- Сервер: {ctx.ServerName}");
                if (!string.IsNullOrWhiteSpace(ctx.WorldName))
                    sb.AppendLine($"- Мир: {ctx.WorldName}");
                if (ctx.IsServerRunning)
                {
                    sb.AppendLine($"- Аптайм: {ctx.UptimeText}");
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "- Тикрейт: {0:0.0} т/с (кадр {1:0.0} мс, пик {2:0.0} мс)",
                        ctx.TickRate,
                        ctx.TickTimeMs,
                        ctx.MaxTickTimeMs));
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "- Ресурсы: ЦП {0:0.0}%, ОЗУ {1:0.00} ГБ / лимит {2:0.0} ГБ",
                        ctx.CpuPercent,
                        ctx.RamGb,
                        ctx.RamBudgetGb));
                }
                string playerNames = ctx.OnlinePlayerNames.Count > 0
                    ? $" ({string.Join(", ", ctx.OnlinePlayerNames)})"
                    : "";
                sb.AppendLine($"- Игроки онлайн: {ctx.PlayerCount}/{ctx.MaxPlayers}{playerNames}");
                sb.AppendLine($"- Сеть: ZeroTier IP {(string.IsNullOrWhiteSpace(ctx.ZeroTierIp) ? "не определён" : ctx.ZeroTierIp)}, порт UDP {ctx.Port}");
                if (!string.IsNullOrWhiteSpace(ctx.FirewallSummary))
                    sb.AppendLine($"- Firewall: {(ctx.FirewallOk ? "OK" : "требуется проверка")} ({ctx.FirewallSummary})");
                sb.AppendLine($"- Моды: серверных {ctx.ServerModsCount}, клиентских {ctx.ClientModsCount}, с предупреждениями {ctx.WarningModsCount}");
                if (!string.IsNullOrWhiteSpace(ctx.KeySettingsSummary))
                    sb.AppendLine($"- Основные настройки: {ctx.KeySettingsSummary}");
                if (ctx.RecentEventsAndErrors.Count > 0)
                {
                    sb.AppendLine("- Последние события и ошибки сервера:");
                    foreach (string line in ctx.RecentEventsAndErrors.Take(15))
                    {
                        sb.AppendLine("  * " + SanitizeAssistantText(line));
                    }
                }
                else
                {
                    sb.AppendLine("- Последние события и ошибки сервера: ошибок не зафиксировано.");
                }
            }

            return sb.ToString();
        }

        private static string BuildFriendlyHttpError(HttpStatusCode statusCode, string responseBody, AiProviderPreset preset)
        {
            string details = ExtractApiErrorDetails(responseBody);
            string suffix = string.IsNullOrWhiteSpace(details) ? "" : $" ({details})";

            return (int)statusCode switch
            {
                401 => $"Неверный API-ключ или отсутствует авторизация для {GetProviderDisplayName(preset)}{suffix}. Проверьте ключ в настройках помощника.",
                403 => $"Доступ отклонён (HTTP 403) для {GetProviderDisplayName(preset)}{suffix}. Проверьте права ключа, биллинг или региональные ограничения.",
                404 => $"Модель или адрес API не найдены (HTTP 404){suffix}. Проверьте имя модели и URL эндпоинта.",
                429 => $"Превышен лимит запросов (HTTP 429){suffix}. Подождите минуту или выберите другую модель/локальную Ollama.",
                >= 500 => $"Сервис ИИ временно недоступен (HTTP {(int)statusCode}){suffix}. Повторите попытку позже.",
                _ => $"Ошибка API (HTTP {(int)statusCode}){suffix}."
            };
        }

        private static string ExtractApiErrorDetails(string responseBody)
        {
            if (string.IsNullOrWhiteSpace(responseBody))
                return "";

            try
            {
                using var doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.TryGetProperty("error", out JsonElement err))
                {
                    if (err.ValueKind == JsonValueKind.String)
                        return Truncate(SanitizeAssistantText(err.GetString() ?? ""), 180);
                    if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out JsonElement msg))
                        return Truncate(SanitizeAssistantText(msg.GetString() ?? ""), 180);
                }
            }
            catch
            {
                // Не JSON: возвращаем укороченный текст.
            }

            return Truncate(SanitizeAssistantText(responseBody.Replace("\r", " ").Replace("\n", " ")), 160);
        }

        private static string? ExtractSuggestedCommand(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            var cmdMatch = CmdLineRegex.Match(text);
            if (cmdMatch.Success)
                return cmdMatch.Groups[1].Value.Trim();

            var backtickMatch = BacktickCommandRegex.Match(text);
            if (backtickMatch.Success)
                return backtickMatch.Groups[1].Value.Trim();

            return null;
        }

        private static string ResolveOllamaTagsUrl(string? endpointUrl)
        {
            string fallback = "http://127.0.0.1:11434/api/tags";
            if (string.IsNullOrWhiteSpace(endpointUrl))
                return fallback;

            if (Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out Uri? uri))
            {
                return $"{uri.Scheme}://{uri.Authority}/api/tags";
            }

            return fallback;
        }

        private static string SanitizeAssistantText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";

            return text
                .Replace('\u2014', '-')
                .Replace('\u2013', '-')
                .Trim();
        }

        private static string Truncate(string s, int maxLen)
        {
            if (s.Length <= maxLen) return s;
            return s[..maxLen] + "...";
        }

        private static AiChatMessage ErrorMessage(string text) => new()
        {
            Role = "assistant",
            Text = text,
            Timestamp = DateTime.Now,
            IsError = true
        };

        private static string ProtectSecret(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            byte[] raw = Encoding.UTF8.GetBytes(plain);
            byte[] protectedBytes = ProtectedData.Protect(raw, DpapiEntropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(protectedBytes);
        }

        private static string UnprotectSecret(string encryptedBase64)
        {
            if (string.IsNullOrWhiteSpace(encryptedBase64)) return "";
            try
            {
                byte[] encrypted = Convert.FromBase64String(encryptedBase64);
                byte[] raw = ProtectedData.Unprotect(encrypted, DpapiEntropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(raw);
            }
            catch
            {
                return "";
            }
        }

        private AiAssistantSettings LoadSettingsFromDisk()
        {
            try
            {
                if (!File.Exists(_settingsPath))
                    return new AiAssistantSettings();

                string json = File.ReadAllText(_settingsPath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<AiAssistantSettings>(json, JsonOptions);
                if (loaded == null)
                    return new AiAssistantSettings();

                if (string.IsNullOrWhiteSpace(loaded.Model))
                    loaded.Model = GetDefaultModel(loaded.Provider);
                if (string.IsNullOrWhiteSpace(loaded.EndpointUrl))
                    loaded.EndpointUrl = GetDefaultEndpoint(loaded.Provider);

                return loaded;
            }
            catch
            {
                return new AiAssistantSettings();
            }
        }

        private void WriteSettingsToDisk(AiAssistantSettings settings)
        {
            string? dir = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(_settingsPath, json, new UTF8Encoding(false));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http.Dispose();
        }

        private sealed class AiHttpException : Exception
        {
            public string UserMessage { get; }

            public AiHttpException(string userMessage) : base(userMessage)
            {
                UserMessage = userMessage;
            }
        }
    }
}
