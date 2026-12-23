using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ValheimServerPanel.Services;

namespace ValheimServerPanel.Views
{
    public partial class AiAssistantWindow : Window
    {
        private readonly AiAssistantService _service;
        private readonly Func<AiServerContextSnapshot>? _contextProvider;
        private readonly Action<string>? _sendToConsoleCallback;
        private readonly List<AiChatMessage> _history = new();

        private bool _isLoadingUi;
        private bool _isBusy;
        private CancellationTokenSource? _activeCts;

        public AiAssistantWindow(
            AiAssistantService service,
            Func<AiServerContextSnapshot>? contextProvider = null,
            Action<string>? sendToConsoleCallback = null)
        {
            InitializeComponent();
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _contextProvider = contextProvider;
            _sendToConsoleCallback = sendToConsoleCallback;

            SourceInitialized += (_, _) => NativeInterop.ApplyObsidianWindowChrome(this, applyRoundedCorners: true);
            Loaded += AiAssistantWindow_Loaded;
            Closing += AiAssistantWindow_Closing;

            LoadSettingsIntoUi();
            RefreshContextBanner();
            AddWelcomeMessage();
        }

        private async void AiAssistantWindow_Loaded(object sender, RoutedEventArgs e)
        {
            // Если API ещё не настроен, проверяем локальную Ollama. Если и её нет, держим карточку быстрой настройки открытой.
            if (!_service.HasStoredApiKey() && _service.GetSettingsCopy().Provider != AiProviderPreset.Ollama)
            {
                bool ollamaAlive = await _service.IsOllamaAvailableAsync();
                if (ollamaAlive)
                {
                    TxtSetupFeedback.Foreground = TryRes("MetricOkBrush", Color.FromRgb(0x34, 0xD3, 0x99));
                    TxtSetupFeedback.Text = "Обнаружена запущенная локальная Ollama - можно переключиться на неё без API-ключа.";
                }
                PanelSetupCard.Visibility = Visibility.Visible;
            }
            else if (_service.GetSettingsCopy().Provider == AiProviderPreset.Ollama)
            {
                PanelSetupCard.Visibility = Visibility.Collapsed;
                await RefreshOllamaModelsQuietlyAsync();
            }
            else
            {
                PanelSetupCard.Visibility = Visibility.Collapsed;
            }

            UpdateHeaderStatus();
        }

        private void AiAssistantWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            try { _activeCts?.Cancel(); } catch { }
            _activeCts?.Dispose();
            _activeCts = null;
        }

        private void LoadSettingsIntoUi()
        {
            _isLoadingUi = true;
            try
            {
                var cfg = _service.GetSettingsCopy();
                switch (cfg.Provider)
                {
                    case AiProviderPreset.OpenAiCompatible:
                        RbPresetOpenAi.IsChecked = true;
                        break;
                    case AiProviderPreset.Ollama:
                        RbPresetOllama.IsChecked = true;
                        break;
                    default:
                        RbPresetGemini.IsChecked = true;
                        break;
                }

                ApplyPresetUiLayout(cfg.Provider, keepCurrentValues: true, cfg.EndpointUrl, cfg.Model);
                ChkIncludeContext.IsChecked = cfg.IncludeLiveContext;
                UpdateSavedKeyHint();
                UpdateHeaderStatus();
            }
            finally
            {
                _isLoadingUi = false;
            }
        }

        private AiProviderPreset GetSelectedPreset()
        {
            if (RbPresetOpenAi.IsChecked == true) return AiProviderPreset.OpenAiCompatible;
            if (RbPresetOllama.IsChecked == true) return AiProviderPreset.Ollama;
            return AiProviderPreset.Gemini;
        }

        private void ApplyPresetUiLayout(
            AiProviderPreset preset,
            bool keepCurrentValues = false,
            string? endpointOverride = null,
            string? modelOverride = null)
        {
            TxtProviderGuide.Text = AiAssistantService.GetProviderKeyGuide(preset);
            PanelApiKeyRow.Visibility = preset == AiProviderPreset.Ollama ? Visibility.Collapsed : Visibility.Visible;
            PanelEndpointRow.Visibility = preset == AiProviderPreset.Gemini ? Visibility.Collapsed : Visibility.Visible;
            BtnFetchOllamaModels.Visibility = preset == AiProviderPreset.Ollama ? Visibility.Visible : Visibility.Collapsed;

            string endpoint = keepCurrentValues && !string.IsNullOrWhiteSpace(endpointOverride)
                ? endpointOverride
                : AiAssistantService.GetDefaultEndpoint(preset);
            TxtEndpointUrl.Text = endpoint;

            CmbModel.Items.Clear();
            foreach (string m in AiAssistantService.GetSuggestedModels(preset))
                CmbModel.Items.Add(m);

            string targetModel = keepCurrentValues && !string.IsNullOrWhiteSpace(modelOverride)
                ? modelOverride
                : AiAssistantService.GetDefaultModel(preset);
            CmbModel.Text = targetModel;
        }

        private void UpdateSavedKeyHint()
        {
            string masked = _service.GetMaskedApiKey();
            if (string.IsNullOrEmpty(masked))
            {
                TxtSavedKeyHint.Foreground = TryRes("TextMutedBrush", Color.FromRgb(0x59, 0x62, 0x73));
                TxtSavedKeyHint.Text = "Ключ не задан";
                BtnClearSavedKey.IsEnabled = false;
            }
            else
            {
                TxtSavedKeyHint.Foreground = TryRes("MetricOkBrush", Color.FromRgb(0x34, 0xD3, 0x99));
                TxtSavedKeyHint.Text = $"Сохранён на этом ПК: {masked}";
                BtnClearSavedKey.IsEnabled = true;
            }
        }

        private void UpdateHeaderStatus()
        {
            var cfg = _service.GetSettingsCopy();
            string shortName = cfg.Provider switch
            {
                AiProviderPreset.Gemini => "Gemini",
                AiProviderPreset.OpenAiCompatible => "OpenAI API",
                AiProviderPreset.Ollama => "Ollama",
                _ => "API"
            };
            TxtActiveProviderBadge.Text = $"{shortName}: {cfg.Model}";

            bool ready = _service.IsReadyWithoutSetup();
            DotStatus.Fill = ready
                ? TryRes("MetricOkBrush", Color.FromRgb(0x34, 0xD3, 0x99))
                : TryRes("WarnAmberBrush", Color.FromRgb(0xE0, 0x9F, 0x3E));
        }

        private void RefreshContextBanner()
        {
            if (_contextProvider != null)
            {
                try
                {
                    var fresh = _contextProvider();
                    if (fresh != null)
                        _service.UpdateContext(fresh);
                }
                catch { }
            }

            var ctx = _service.GetCurrentContext();
            string tickText = ctx.IsServerRunning
                ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} т/с", ctx.TickRate)
                : "-";
            string worldText = string.IsNullOrWhiteSpace(ctx.WorldName) ? "мир не выбран" : ctx.WorldName;
            int errs = ctx.RecentEventsAndErrors?.Count ?? 0;

            string statusText = ctx.ServerStatus switch
            {
                "Online" => "В сети",
                "Offline" => "Остановлен",
                _ => $"Статус: {ctx.ServerStatus}"
            };

            TxtContextSummary.Text =
                $"{statusText} | Мир: {worldText} | Тикрейт: {tickText} | Игроки: {ctx.PlayerCount}/{ctx.MaxPlayers} | События/ошибки: {errs}";
        }

        private void AddWelcomeMessage()
        {
            PanelMessages.Children.Clear();
            var welcome = new AiChatMessage
            {
                Role = "assistant",
                Timestamp = DateTime.Now,
                Text = "Привет! Я встроенный ИИ-помощник Панели сервера Valheim. Я работаю строго как советник (только советы, без автодействий): читаю срез состояния сервера, разбираю ошибки, тикрейт (т/с), моды и подсказываю команды. Выберите быстрый вопрос выше или напишите свой."
            };
            AppendMessageBubble(welcome);
        }

        private void AppendMessageBubble(AiChatMessage msg)
        {
            bool isUser = string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase);

            Brush bg = isUser
                ? TryRes("AccentGoldSoftBgBrush", Color.FromArgb(0x1F, 0xC9, 0x9A, 0x49))
                : msg.IsError
                    ? TryRes("DangerRedBgBrush", Color.FromRgb(0x29, 0x13, 0x16))
                    : TryRes("BgSurfaceBrush", Color.FromRgb(0x12, 0x16, 0x1E));

            Brush border = isUser
                ? TryRes("AccentGoldSoftBorderBrush", Color.FromArgb(0x66, 0xC9, 0x9A, 0x49))
                : msg.IsError
                    ? TryRes("DangerRedBorderBrush", Color.FromRgb(0x59, 0x24, 0x2A))
                    : TryRes("BorderPrimaryBrush", Color.FromRgb(0x1F, 0x24, 0x2D));

            Brush roleColor = isUser
                ? TryRes("AccentGoldBrush", Color.FromRgb(0xC9, 0x9A, 0x49))
                : msg.IsError
                    ? TryRes("DangerRedTextBrush", Color.FromRgb(0xE8, 0x8B, 0x8B))
                    : TryRes("MetricOkBrush", Color.FromRgb(0x34, 0xD3, 0x99));

            Brush textPrimary = TryRes("TextPrimaryBrush", Color.FromRgb(0xF3, 0xF4, 0xF6));
            Brush textMuted = TryRes("TextMutedBrush", Color.FromRgb(0x59, 0x62, 0x73));
            Brush bgInput = TryRes("BgInputBrush", Color.FromRgb(0x0E, 0x12, 0x19));
            FontFamily mono = Application.Current?.TryFindResource("MonoFontFamily") as FontFamily ?? new FontFamily("Consolas");

            var card = new Border
            {
                Background = bg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(13, 10, 13, 10),
                Margin = new Thickness(isUser ? 54 : 0, 0, isUser ? 0 : 28, 10),
                HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Stretch
            };

            var stack = new StackPanel();

            var metaRow = new Grid { Margin = new Thickness(0, 0, 0, 5) };
            var leftMeta = new StackPanel { Orientation = Orientation.Horizontal };
            leftMeta.Children.Add(new TextBlock
            {
                Text = isUser ? "Вы" : (msg.IsError ? "Ошибка" : "Помощник"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = roleColor,
                Margin = new Thickness(0, 0, 8, 0)
            });
            leftMeta.Children.Add(new TextBlock
            {
                Text = msg.Timestamp.ToString("HH:mm"),
                FontSize = 10.5,
                Foreground = textMuted,
                VerticalAlignment = VerticalAlignment.Center
            });
            metaRow.Children.Add(leftMeta);

            if (!isUser)
            {
                var btnCopy = new Button
                {
                    Content = "Копировать",
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Padding = new Thickness(7, 1.5, 7, 1.5),
                    FontSize = 10.5
                };
                if (Application.Current?.TryFindResource("TerminalGhostChip") is Style chipStyle)
                    btnCopy.Style = chipStyle;
                string copyText = msg.Text;
                btnCopy.Click += (_, _) => CopyWithFeedback(btnCopy, copyText, "Копировать");
                metaRow.Children.Add(btnCopy);
            }
            stack.Children.Add(metaRow);

            var bodyBox = new TextBox
            {
                Text = msg.Text,
                IsReadOnly = true,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = textPrimary,
                FontSize = 12.6,
                TextWrapping = TextWrapping.Wrap,
                Padding = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Top,
                Cursor = Cursors.IBeam
            };
            stack.Children.Add(bodyBox);

            // Выделенный блок с рекомендованной командой и кнопкой копирования/отправки
            if (!isUser && !string.IsNullOrWhiteSpace(msg.SuggestedCommand))
            {
                string cmd = msg.SuggestedCommand.Trim();
                var cmdBox = new Border
                {
                    Background = bgInput,
                    BorderBrush = TryRes("BorderControlBrush", Color.FromRgb(0x25, 0x2D, 0x3A)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 7, 8, 7),
                    Margin = new Thickness(0, 9, 0, 0)
                };
                var cmdGrid = new Grid();
                cmdGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                cmdGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var cmdText = new TextBlock
                {
                    Text = cmd,
                    FontFamily = mono,
                    FontSize = 12,
                    Foreground = TryRes("AccentGoldBrush", Color.FromRgb(0xC9, 0x9A, 0x49)),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                };
                Grid.SetColumn(cmdText, 0);
                cmdGrid.Children.Add(cmdText);

                var cmdActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var btnCopyCmd = new Button
                {
                    Content = "Копировать команду",
                    Margin = new Thickness(8, 0, 0, 0),
                    Padding = new Thickness(8, 3, 8, 3),
                    FontSize = 11
                };
                if (Application.Current?.TryFindResource("TableActionButton") is Style tblStyle)
                    btnCopyCmd.Style = tblStyle;
                btnCopyCmd.Click += (_, _) => CopyWithFeedback(btnCopyCmd, cmd, "Копировать команду");
                cmdActions.Children.Add(btnCopyCmd);

                if (_sendToConsoleCallback != null)
                {
                    var btnInsert = new Button
                    {
                        Content = "В консоль",
                        Margin = new Thickness(6, 0, 0, 0),
                        Padding = new Thickness(8, 3, 8, 3),
                        FontSize = 11
                    };
                    if (Application.Current?.TryFindResource("TableActionButton") is Style tblStyle2)
                        btnInsert.Style = tblStyle2;
                    btnInsert.Click += (_, _) => _sendToConsoleCallback(cmd);
                    cmdActions.Children.Add(btnInsert);
                }

                Grid.SetColumn(cmdActions, 1);
                cmdGrid.Children.Add(cmdActions);
                cmdBox.Child = cmdGrid;
                stack.Children.Add(cmdBox);
            }

            card.Child = stack;
            PanelMessages.Children.Add(card);
            ScrollChat.ScrollToEnd();
        }

        private async Task SendQuestionAsync(string question)
        {
            string trimmed = question.Trim();
            if (string.IsNullOrEmpty(trimmed) || _isBusy)
                return;

            RefreshContextBanner();

            var userMsg = new AiChatMessage
            {
                Role = "user",
                Text = trimmed,
                Timestamp = DateTime.Now
            };
            _history.Add(userMsg);
            AppendMessageBubble(userMsg);

            TxtPrompt.Clear();
            SetBusyState(true);

            _activeCts = new CancellationTokenSource();
            try
            {
                var reply = await _service.AskAsync(trimmed, _history, _activeCts.Token);
                if (!reply.IsError)
                    _history.Add(reply);
                AppendMessageBubble(reply);
            }
            finally
            {
                _activeCts?.Dispose();
                _activeCts = null;
                SetBusyState(false);
            }
        }

        private void SetBusyState(bool busy)
        {
            _isBusy = busy;
            PanelBusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            BtnSend.IsEnabled = !busy;
            PanelQuickChips.IsEnabled = !busy;
        }

        private void SaveCurrentUiSettings()
        {
            var preset = GetSelectedPreset();
            var settings = new AiAssistantSettings
            {
                Provider = preset,
                EndpointUrl = string.IsNullOrWhiteSpace(TxtEndpointUrl.Text)
                    ? AiAssistantService.GetDefaultEndpoint(preset)
                    : TxtEndpointUrl.Text.Trim(),
                Model = string.IsNullOrWhiteSpace(CmbModel.Text)
                    ? AiAssistantService.GetDefaultModel(preset)
                    : CmbModel.Text.Trim(),
                IncludeLiveContext = ChkIncludeContext.IsChecked == true,
                Temperature = 0.35
            };

            string typedKey = PwdApiKey.Password.Trim();
            _service.SaveSettings(settings, newPlainApiKey: string.IsNullOrEmpty(typedKey) ? null : typedKey);
            if (!string.IsNullOrEmpty(typedKey))
                PwdApiKey.Clear();

            UpdateSavedKeyHint();
            UpdateHeaderStatus();
        }

        private async Task RefreshOllamaModelsQuietlyAsync()
        {
            var models = await _service.FetchOllamaModelsAsync(TxtEndpointUrl.Text);
            if (models.Count > 0)
            {
                string prev = CmbModel.Text;
                CmbModel.Items.Clear();
                foreach (string m in models)
                    CmbModel.Items.Add(m);
                CmbModel.Text = !string.IsNullOrWhiteSpace(prev) && models.Contains(prev) ? prev : models[0];
            }
        }

        private static void CopyWithFeedback(Button button, string text, string originalLabel)
        {
            try
            {
                Clipboard.SetText(text);
                button.Content = "Скопировано";
                var timer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(1.4)
                };
                timer.Tick += (_, _) =>
                {
                    timer.Stop();
                    button.Content = originalLabel;
                };
                timer.Start();
            }
            catch { }
        }

        private void PresetRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (_isLoadingUi || !IsLoaded) return;
            var preset = GetSelectedPreset();
            ApplyPresetUiLayout(preset, keepCurrentValues: false);
            TxtSetupFeedback.Text = "";
        }

        private void BtnOpenProviderLink_Click(object sender, RoutedEventArgs e)
        {
            string url = AiAssistantService.GetProviderKeyUrl(GetSelectedPreset());
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch { }
        }

        private void BtnClearSavedKey_Click(object sender, RoutedEventArgs e)
        {
            var cfg = _service.GetSettingsCopy();
            _service.SaveSettings(cfg, clearApiKey: true);
            PwdApiKey.Clear();
            UpdateSavedKeyHint();
            UpdateHeaderStatus();
            TxtSetupFeedback.Foreground = TryRes("TextSecondaryBrush", Color.FromRgb(0x8B, 0x94, 0xA5));
            TxtSetupFeedback.Text = "Сохранённый API-ключ удалён.";
        }

        private async void BtnFetchOllamaModels_Click(object sender, RoutedEventArgs e)
        {
            BtnFetchOllamaModels.IsEnabled = false;
            TxtSetupFeedback.Foreground = TryRes("TextSecondaryBrush", Color.FromRgb(0x8B, 0x94, 0xA5));
            TxtSetupFeedback.Text = "Поиск моделей в локальной Ollama...";

            try
            {
                var models = await _service.FetchOllamaModelsAsync(TxtEndpointUrl.Text);
                if (models.Count == 0)
                {
                    TxtSetupFeedback.Foreground = TryRes("WarnAmberTextBrush", Color.FromRgb(0xF2, 0xC5, 0x7C));
                    TxtSetupFeedback.Text = "Ollama не ответила или модели ещё не скачаны (ollama pull llama3.2).";
                }
                else
                {
                    CmbModel.Items.Clear();
                    foreach (string m in models)
                        CmbModel.Items.Add(m);
                    CmbModel.Text = models[0];
                    TxtSetupFeedback.Foreground = TryRes("MetricOkBrush", Color.FromRgb(0x34, 0xD3, 0x99));
                    TxtSetupFeedback.Text = $"Найдено локальных моделей: {models.Count}.";
                }
            }
            finally
            {
                BtnFetchOllamaModels.IsEnabled = true;
            }
        }

        private void BtnSaveSetup_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                SaveCurrentUiSettings();
                TxtSetupFeedback.Foreground = TryRes("MetricOkBrush", Color.FromRgb(0x34, 0xD3, 0x99));
                TxtSetupFeedback.Text = "Настройки сохранены (ключ хранится в зашифрованном виде на этом ПК).";
            }
            catch (Exception ex)
            {
                TxtSetupFeedback.Foreground = TryRes("DangerRedTextBrush", Color.FromRgb(0xE8, 0x8B, 0x8B));
                TxtSetupFeedback.Text = $"Ошибка сохранения: {ex.Message}";
            }
        }

        private async void BtnTestConnection_Click(object sender, RoutedEventArgs e)
        {
            SaveCurrentUiSettings();
            BtnTestConnection.IsEnabled = false;
            TxtSetupFeedback.Foreground = TryRes("TextSecondaryBrush", Color.FromRgb(0x8B, 0x94, 0xA5));
            TxtSetupFeedback.Text = "Проверка соединения...";

            try
            {
                var result = await _service.TestConnectionAsync();
                TxtSetupFeedback.Foreground = result.Success
                    ? TryRes("MetricOkBrush", Color.FromRgb(0x34, 0xD3, 0x99))
                    : TryRes("DangerRedTextBrush", Color.FromRgb(0xE8, 0x8B, 0x8B));
                TxtSetupFeedback.Text = result.Message;
            }
            finally
            {
                BtnTestConnection.IsEnabled = true;
            }
        }

        private void BtnCollapseSetup_Click(object sender, RoutedEventArgs e)
        {
            PanelSetupCard.Visibility = Visibility.Collapsed;
        }

        private void BtnToggleSetup_Click(object sender, RoutedEventArgs e)
        {
            PanelSetupCard.Visibility = PanelSetupCard.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private void BtnClearChat_Click(object sender, RoutedEventArgs e)
        {
            _history.Clear();
            AddWelcomeMessage();
        }

        private void BtnRefreshContext_Click(object sender, RoutedEventArgs e)
        {
            RefreshContextBanner();
        }

        private async void QuickChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Content is string text)
            {
                await SendQuestionAsync(text);
            }
        }

        private async void BtnSend_Click(object sender, RoutedEventArgs e)
        {
            await SendQuestionAsync(TxtPrompt.Text);
        }

        private void BtnCancelRequest_Click(object sender, RoutedEventArgs e)
        {
            try { _activeCts?.Cancel(); } catch { }
        }

        private async void TxtPrompt_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
            {
                e.Handled = true;
                await SendQuestionAsync(TxtPrompt.Text);
            }
        }

        private void TxtPrompt_TextChanged(object sender, TextChangedEventArgs e)
        {
            TxtPromptPlaceholder.Visibility = string.IsNullOrEmpty(TxtPrompt.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private static Brush TryRes(string key, Color fallback)
        {
            if (Application.Current?.TryFindResource(key) is Brush b)
                return b;
            var sb = new SolidColorBrush(fallback);
            sb.Freeze();
            return sb;
        }
    }
}
