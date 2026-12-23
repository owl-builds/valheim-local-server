using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ValheimServerPanel.Services
{
    public sealed class UiStateData
    {
        public bool OnboardingCompleted { get; set; }
        public int OnboardingVersion { get; set; }
        public string? CompletedAtUtc { get; set; }
        public int? SkippedAtStep { get; set; }
        public string LastSeenAppVersion { get; set; } = "";
    }

    public sealed class OnboardingStep
    {
        public int Index { get; set; }
        public string Badge { get; set; } = "";
        public string Title { get; set; } = "";
        public string Summary { get; set; } = "";
        public IReadOnlyList<string> Highlights { get; set; } = Array.Empty<string>();
        public string TipText { get; set; } = "";
        public string IconKind { get; set; } = "layout";
    }

    /// <summary>
    /// Управление состоянием первичного обучения (6 шагов) в %LOCALAPPDATA%\ValheimServerPanel\ui_state.json.
    /// </summary>
    public sealed class OnboardingService
    {
        public const int CurrentOnboardingVersion = 1;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        private readonly string _statePath;
        private readonly List<OnboardingStep> _steps;

        public OnboardingService(string? statePathOverride = null)
        {
            _statePath = string.IsNullOrWhiteSpace(statePathOverride)
                ? GetDefaultStatePath()
                : statePathOverride;

            _steps = BuildDefaultSteps();
        }

        public static string GetDefaultStatePath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "ValheimServerPanel", "ui_state.json");
        }

        public string StatePath => _statePath;

        public IReadOnlyList<OnboardingStep> Steps => _steps;

        /// <summary>
        /// Определяет, нужно ли показать онбординг при старте панели.
        /// В режиме --self-test всегда возвращает false, чтобы не блокировать автотест.
        /// </summary>
        public bool ShouldShowOnStartup(bool isSelfTestMode)
        {
            if (isSelfTestMode)
                return false;

            var state = LoadState();
            return !state.OnboardingCompleted || state.OnboardingVersion < CurrentOnboardingVersion;
        }

        public UiStateData LoadState()
        {
            try
            {
                if (!File.Exists(_statePath))
                    return new UiStateData();

                string json = File.ReadAllText(_statePath, Encoding.UTF8);
                return JsonSerializer.Deserialize<UiStateData>(json, JsonOptions) ?? new UiStateData();
            }
            catch
            {
                return new UiStateData();
            }
        }

        public void MarkCompleted()
        {
            var state = LoadState();
            state.OnboardingCompleted = true;
            state.OnboardingVersion = CurrentOnboardingVersion;
            state.CompletedAtUtc = DateTime.UtcNow.ToString("O");
            state.SkippedAtStep = null;
            SaveState(state);
        }

        public void MarkSkipped(int stepIndex)
        {
            var state = LoadState();
            state.OnboardingCompleted = true;
            state.OnboardingVersion = CurrentOnboardingVersion;
            state.CompletedAtUtc = DateTime.UtcNow.ToString("O");
            state.SkippedAtStep = Math.Max(1, stepIndex);
            SaveState(state);
        }

        public void ResetOnboarding()
        {
            var state = LoadState();
            state.OnboardingCompleted = false;
            state.OnboardingVersion = 0;
            state.CompletedAtUtc = null;
            state.SkippedAtStep = null;
            SaveState(state);
        }

        private void SaveState(UiStateData state)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_statePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                string json = JsonSerializer.Serialize(state, JsonOptions);
                File.WriteAllText(_statePath, json, new UTF8Encoding(false));
            }
            catch
            {
                // Не роняем интерфейс при временной блокировке файла состояния.
            }
        }

        private static List<OnboardingStep> BuildDefaultSteps()
        {
            return new List<OnboardingStep>
            {
                new()
                {
                    Index = 1,
                    Badge = "АРХИТЕКТУРА ПАНЕЛИ",
                    Title = "Как устроена Панель сервера Valheim",
                    Summary = "Окно разделено на три спокойные зоны: навигация, рабочая область и живой контроль сервера.",
                    Highlights = new[]
                    {
                        "Левое меню: быстрое переключение между разделами Консоль, Игроки, Моды, Бэкапы, Автоматизация и Настройки.",
                        "Центральная зона: живые журналы, таблицы игроков и модов, архивы мира и настройки сложности.",
                        "Правый инспектор: кнопки запуска, ЦП, ОЗУ, честный серверный тикрейт (т/с) и список онлайн-игроков. Его можно свернуть в узкую полосу."
                    },
                    TipText = "Все основные действия доступны без правки конфигов вручную и без открытия чёрных окон консоли.",
                    IconKind = "layout"
                },
                new()
                {
                    Index = 2,
                    Badge = "БЕЗОПАСНОСТЬ МИРА",
                    Title = "Безопасный запуск и остановка",
                    Summary = "Чанк-миры Valheim 1.0 требуют корректного сохранения перед завершением процесса.",
                    Highlights = new[]
                    {
                        "Всегда останавливайте сервер кнопкой \"Сохранить и остановить\" - панель сохранит мир и дождётся выхода.",
                        "Нажатие на крестик окна не убивает сервер: панель аккуратно сворачивается в системный трей Windows.",
                        "Кнопка \"Принудительно\" нужна только если процесс полностью завис. Полный выход из панели защищён проверкой безопасности."
                    },
                    TipText = "Если идёт сохранение или бэкап, не выключайте ПК до статуса \"Остановлен\".",
                    IconKind = "shield"
                },
                new()
                {
                    Index = 3,
                    Badge = "МОДЫ БЕЗ РУТИНЫ",
                    Title = "Автоматическая связь с Gale Mod Manager",
                    Summary = "Собирайте моды в привычном профиле Gale, а панель сама подготовит чистую серверную копию.",
                    Highlights = new[]
                    {
                        "Клиентские моды (камера, UI, ускорители запуска) отсеиваются автоматически и не ломают dedicated server.",
                        "Внутренний мост ValheimPanelBridge работает незаметно и даёт точный тикрейт (50 Гц) и команды без RCON.",
                        "Перед запуском проверяется синхронность профиля и выводятся только реальные ошибки без шума Unity."
                    },
                    TipText = "Обновляйте и добавляйте моды в Gale только при остановленном сервере.",
                    IconKind = "mods"
                },
                new()
                {
                    Index = 4,
                    Badge = "УДОБНАЯ НАСТРОЙКА",
                    Title = "Русский редактор конфигов (.cfg)",
                    Summary = "Меняйте баланс модов на русском языке с понятными подсказками и безопасным сохранением.",
                    Highlights = new[]
                    {
                        "В разделе \"Моды\" откройте редактор .cfg для любого серверного мода.",
                        "Главные параметры сборки закреплены в сводном экране и снабжены готовыми рекомендациями баланса.",
                        "Локальные правки из редактора не затираются при повторной синхронизации с Gale."
                    },
                    TipText = "После изменения .cfg перезапустите сервер, чтобы моды с автосинхронизацией с клиентом разослали новые значения друзьям.",
                    IconKind = "sliders"
                },
                new()
                {
                    Index = 5,
                    Badge = "КООПЕРАТИВ ЗА 2 МИНУТЫ",
                    Title = "Как позвать друзей на сервер",
                    Summary = "Сервер работает напрямую через ZeroTier и локальную сеть (UDP 2456-2458) без лагов crossplay.",
                    Highlights = new[]
                    {
                        "Скопируйте ваш ZeroTier IP прямо из правого инспектора и нажмите \"Открыть порты\", если Firewall помечен предупреждением.",
                        "В Gale поделитесь кодом профиля с друзьями: у каждого должна быть та же сборка модов и запуск строго через Gale.",
                        "В окне Справочника есть готовая \"Памятка для друзей\" с кнопкой копирования в Telegram или Discord."
                    },
                    TipText = "При значении -public 0 сервер не отображается в публичном списке Steam, но отлично работает по прямому IP:2456.",
                    IconKind = "network"
                },
                new()
                {
                    Index = 6,
                    Badge = "ЗАЩИТА И ПОДДЕРЖКА",
                    Title = "Автобэкапы 1.0 и ИИ-помощник",
                    Summary = "Мир автоматически страхуется, а встроенный ИИ-помощник поможет разобрать любую ошибку за секунды.",
                    Highlights = new[]
                    {
                        "Бэкапы поддерживают новый формат чанков Valheim 1.0; при откате автоматически создаётся страховочный архив prerestore.",
                        "Встроенный ИИ-помощник подключается к Gemini, OpenRouter или локальной Ollama (ключи хранятся в зашифрованном виде на этом ПК).",
                        "Пройти этот тур снова или открыть шпаргалку команд можно в любой момент через кнопку \"Справка\" в шапке."
                    },
                    TipText = "Готово! Нажмите \"Начать работу\", чтобы перейти к управлению сервером.",
                    IconKind = "sparkles"
                }
            };
        }
    }
}
