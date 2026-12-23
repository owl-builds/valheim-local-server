using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace ValheimServerPanel.Services
{
    public sealed class AutoUpdateConfig
    {
        public string Owner { get; set; } = AutoUpdateService.DefaultRepoOwner;
        public string Repo { get; set; } = AutoUpdateService.DefaultRepoName;
        public int CacheTtlHours { get; set; } = 6;
    }

    public sealed class UpdateCheckResult
    {
        public bool HasUpdate { get; set; }
        public string CurrentVersion { get; set; } = "1.0.0";
        public string LatestVersion { get; set; } = "";
        public string ReleaseTitle { get; set; } = "";
        public string ReleaseNotes { get; set; } = "";
        public string ReleasePageUrl { get; set; } = "";
        public string DownloadUrl { get; set; } = "";
        public string AssetName { get; set; } = "";
        public long AssetSizeBytes { get; set; }
        public string ExpectedSha256 { get; set; } = "";
        public string ChecksumAssetUrl { get; set; } = "";
        public string PublishedAtUtc { get; set; } = "";
        public DateTime CheckedAtUtc { get; set; } = DateTime.UtcNow;
        public bool FromCache { get; set; }
        public bool IsCheckFailedSilently { get; set; }
    }

    public sealed class UpdateApplyResult
    {
        public bool Success { get; set; }
        public bool BlockedByRunningServer { get; set; }
        public string Message { get; set; } = "";
        public bool RequiresRestart { get; set; }
    }

    /// <summary>
    /// Безопасное автообновление через GitHub Releases API.
    /// Строго по согласию пользователя, с кэшированием, проверкой SHA-256 и защитой пользовательских данных.
    /// </summary>
    public sealed class AutoUpdateService : IDisposable
    {
        public const string DefaultRepoOwner = "owl-builds";
        public const string DefaultRepoName = "valheim-local-server";
        public const string GitHubRepoUrl = "https://github.com/owl-builds/valheim-local-server";
        public const string GitHubPagesUrl = "https://owl-builds.github.io/valheim-local-server/";
        public const string ReleasesApiUrl = "https://api.github.com/repos/owl-builds/valheim-local-server/releases/latest";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        private static readonly Regex Sha256InTextRegex = new(
            @"(?:sha-?256|checksum)\s*[:=]\s*`?([a-fA-F0-9]{64})`?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AnySha256Regex = new(
            @"\b([a-fA-F0-9]{64})\b",
            RegexOptions.Compiled);

        private readonly HttpClient _http;
        private readonly string _appDataDir;
        private readonly string _configPath;
        private readonly string _cachePath;
        private readonly AutoUpdateConfig _config;
        private bool _disposed;

        public UpdateCheckResult? LastCheckResult { get; private set; }

        public event Action<UpdateCheckResult>? UpdateStatusChanged;

        public AutoUpdateService(string? appDataDirOverride = null)
        {
            _appDataDir = string.IsNullOrWhiteSpace(appDataDirOverride)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ValheimServerPanel")
                : appDataDirOverride;

            _configPath = Path.Combine(_appDataDir, "update_config.json");
            _cachePath = Path.Combine(_appDataDir, "update_cache.json");
            _config = LoadConfig();

            _http = new HttpClient
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd($"ValheimServerPanel/{GetCurrentVersionString()}");
            _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        }

        public static string GetCurrentVersionString()
        {
            var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
            var ver = asm.GetName().Version;
            if (ver == null)
                return "1.0.0";
            return ver.Build >= 0 ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : $"{ver.Major}.{ver.Minor}.0";
        }

        public static bool IsGameServerRunning()
        {
            try
            {
                return Process.GetProcessesByName("valheim_server").Length > 0;
            }
            catch
            {
                return false;
            }
        }

        public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool forceRefresh = false, CancellationToken ct = default)
        {
            string currentVer = GetCurrentVersionString();

            if (!forceRefresh)
            {
                var cached = LoadCache();
                if (cached != null)
                {
                    var age = DateTime.UtcNow - cached.CheckedAtUtc;
                    if (age >= TimeSpan.Zero && age < TimeSpan.FromHours(Math.Clamp(_config.CacheTtlHours, 1, 48)))
                    {
                        cached.FromCache = true;
                        cached.CurrentVersion = currentVer;
                        cached.HasUpdate = IsNewerVersion(cached.LatestVersion, currentVer);
                        LastCheckResult = cached;
                        UpdateStatusChanged?.Invoke(cached);
                        return cached;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(_config.Owner) || string.IsNullOrWhiteSpace(_config.Repo))
            {
                return SilentEmptyResult(currentVer);
            }

            string url = string.Equals(_config.Owner, DefaultRepoOwner, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(_config.Repo, DefaultRepoName, StringComparison.OrdinalIgnoreCase)
                ? ReleasesApiUrl
                : $"https://api.github.com/repos/{Uri.EscapeDataString(_config.Owner)}/{Uri.EscapeDataString(_config.Repo)}/releases/latest";

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            try
            {
                using var resp = await _http.GetAsync(url, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    var silent = SilentEmptyResult(currentVer);
                    SaveCache(silent);
                    LastCheckResult = silent;
                    return silent;
                }

                string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var parsed = ParseGitHubRelease(json, currentVer);
                SaveCache(parsed);
                LastCheckResult = parsed;
                UpdateStatusChanged?.Invoke(parsed);
                return parsed;
            }
            catch
            {
                var silent = SilentEmptyResult(currentVer);
                LastCheckResult = silent;
                return silent;
            }
        }

        public async Task<UpdateApplyResult> DownloadAndStageUpdateAsync(
            UpdateCheckResult info,
            string toolsRoot,
            Func<bool>? isServerRunningCheck = null,
            IProgress<(int percent, string stage)>? progress = null,
            CancellationToken ct = default)
        {
            if (info == null || !info.HasUpdate || string.IsNullOrWhiteSpace(info.DownloadUrl))
            {
                return new UpdateApplyResult
                {
                    Success = false,
                    Message = "Нет подходящего файла обновления в выбранном релизе."
                };
            }

            bool serverRunning = isServerRunningCheck?.Invoke() ?? IsGameServerRunning();
            if (serverRunning)
            {
                return new UpdateApplyResult
                {
                    Success = false,
                    BlockedByRunningServer = true,
                    Message = "Обновление заблокировано: игровой сервер valheim_server.exe сейчас работает. Сначала выполните \"Сохранить и остановить\"."
                };
            }

            string safeVersion = SanitizePathSegment(info.LatestVersion);
            string stagingRoot = Path.Combine(_appDataDir, "updates", $"staging_{safeVersion}");
            string extractDir = Path.Combine(stagingRoot, "extracted");

            try
            {
                if (Directory.Exists(stagingRoot))
                    Directory.Delete(stagingRoot, recursive: true);
                Directory.CreateDirectory(stagingRoot);
                Directory.CreateDirectory(extractDir);

                string assetFileName = string.IsNullOrWhiteSpace(info.AssetName)
                    ? $"ValheimServerPanel-{safeVersion}.zip"
                    : Path.GetFileName(info.AssetName);
                string downloadPath = Path.Combine(stagingRoot, assetFileName);

                progress?.Report((5, "Подготовка загрузки обновления..."));

                using (var req = new HttpRequestMessage(HttpMethod.Get, info.DownloadUrl))
                using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    long totalBytes = resp.Content.Headers.ContentLength ?? info.AssetSizeBytes;

                    await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var dst = new FileStream(downloadPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                    byte[] buffer = new byte[81920];
                    long readTotal = 0;
                    int read;
                    while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        readTotal += read;
                        if (totalBytes > 0)
                        {
                            int pct = (int)Math.Clamp(5 + (readTotal * 65 / totalBytes), 5, 70);
                            progress?.Report((pct, $"Скачивание архива ({readTotal / 1024 / 1024.0:0.0} МБ)..."));
                        }
                    }
                }

                // Получаем контрольную сумму SHA-256 (из тела релиза или сопутствующего файла .sha256).
                string expectedHash = info.ExpectedSha256?.Trim() ?? "";
                if (string.IsNullOrEmpty(expectedHash) && !string.IsNullOrWhiteSpace(info.ChecksumAssetUrl))
                {
                    progress?.Report((74, "Загрузка контрольной суммы SHA-256..."));
                    expectedHash = await TryFetchExpectedSha256Async(info.ChecksumAssetUrl, assetFileName, ct).ConfigureAwait(false);
                }

                if (!string.IsNullOrEmpty(expectedHash))
                {
                    progress?.Report((78, "Проверка целостности SHA-256..."));
                    string actualHash = ComputeFileSha256(downloadPath);
                    if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteDirectory(stagingRoot);
                        return new UpdateApplyResult
                        {
                            Success = false,
                            Message = "Проверка целостности не пройдена: контрольная сумма SHA-256 архива не совпадает с релизом. Файл удалён."
                        };
                    }
                }

                progress?.Report((85, "Распаковка файлов обновления..."));
                if (downloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    ZipFile.ExtractToDirectory(downloadPath, extractDir, overwriteFiles: true);
                }
                else if (downloadPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(downloadPath, Path.Combine(extractDir, "ValheimServerPanel.exe"), overwrite: true);
                }
                else
                {
                    return new UpdateApplyResult
                    {
                        Success = false,
                        Message = $"Неподдерживаемый формат файла релиза: {assetFileName}."
                    };
                }

                // Повторная проверка перед подготовкой скрипта замены.
                if (isServerRunningCheck?.Invoke() ?? IsGameServerRunning())
                {
                    return new UpdateApplyResult
                    {
                        Success = false,
                        BlockedByRunningServer = true,
                        Message = "Игровой сервер был запущен во время скачивания. Остановите его перед установкой обновления."
                    };
                }

                progress?.Report((95, "Подготовка безопасного обновления..."));
                string applyScriptPath = WriteSafeApplyScript(stagingRoot, extractDir, toolsRoot);

                // Запускаем фоновый скрипт, который дождётся закрытия панели и обновит только программные файлы.
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{applyScriptPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                Process.Start(psi);

                progress?.Report((100, "Готово. Панель перезапустится для завершения обновления."));
                return new UpdateApplyResult
                {
                    Success = true,
                    RequiresRestart = true,
                    Message = $"Обновление v{info.LatestVersion} подготовлено и проверено. Пользовательские настройки, бэкапы и .cfg сохранены."
                };
            }
            catch (OperationCanceledException)
            {
                TryDeleteDirectory(stagingRoot);
                return new UpdateApplyResult
                {
                    Success = false,
                    Message = "Загрузка обновления отменена пользователем."
                };
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(stagingRoot);
                return new UpdateApplyResult
                {
                    Success = false,
                    Message = $"Ошибка при подготовке обновления: {SanitizeText(ex.Message)}"
                };
            }
        }

        /// <summary>
        /// Открывает аккуратный диалог обновления в стиле Nordic Obsidian (строго по клику пользователя на бейдж).
        /// </summary>
        public void ShowUpdateDialog(Window? owner, string toolsRoot, Func<bool>? isServerRunningCheck = null)
        {
            var info = LastCheckResult;
            if (info == null || !info.HasUpdate)
                return;

            bool serverRunning = isServerRunningCheck?.Invoke() ?? IsGameServerRunning();
            var win = BuildUpdateDialogWindow(owner, info, toolsRoot, serverRunning, isServerRunningCheck);
            win.ShowDialog();
        }

        private Window BuildUpdateDialogWindow(
            Window? owner,
            UpdateCheckResult info,
            string toolsRoot,
            bool initialServerRunning,
            Func<bool>? isServerRunningCheck)
        {
            Brush bgMain = TryRes("BgMainBrush", Color.FromRgb(0x0B, 0x0D, 0x10));
            Brush bgTitle = TryRes("BgTitleBarBrush", Color.FromRgb(0x0D, 0x10, 0x15));
            Brush bgSurface = TryRes("BgSurfaceBrush", Color.FromRgb(0x12, 0x16, 0x1E));
            Brush borderPrimary = TryRes("BorderPrimaryBrush", Color.FromRgb(0x1F, 0x24, 0x2D));
            Brush accentGold = TryRes("AccentGoldBrush", Color.FromRgb(0xC9, 0x9A, 0x49));
            Brush textPrimary = TryRes("TextPrimaryBrush", Color.FromRgb(0xF3, 0xF4, 0xF6));
            Brush textSecondary = TryRes("TextSecondaryBrush", Color.FromRgb(0x8B, 0x94, 0xA5));
            Brush warnBg = TryRes("WarnAmberBgBrush", Color.FromRgb(0x28, 0x20, 0x12));
            Brush warnBorder = TryRes("WarnAmberBorderBrush", Color.FromRgb(0x5A, 0x44, 0x1E));
            Brush warnText = TryRes("WarnAmberTextBrush", Color.FromRgb(0xF2, 0xC5, 0x7C));
            Brush okText = TryRes("MetricOkBrush", Color.FromRgb(0x34, 0xD3, 0x99));

            var dialog = new Window
            {
                Title = $"Доступно обновление v{info.LatestVersion}",
                Width = 540,
                Height = 470,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = false,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                Owner = owner,
                Background = bgMain,
                ShowInTaskbar = false
            };

            System.Windows.Shell.WindowChrome.SetWindowChrome(dialog, new System.Windows.Shell.WindowChrome
            {
                CaptionHeight = 38,
                ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                UseAeroCaptionButtons = false
            });
            dialog.SourceInitialized += (_, _) => NativeInterop.ApplyObsidianWindowChrome(dialog, applyRoundedCorners: true);

            var root = new Border
            {
                Background = bgMain,
                BorderBrush = borderPrimary,
                BorderThickness = new Thickness(1)
            };

            var layout = new Grid();
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Шапка окна
            var header = new Border
            {
                Background = bgTitle,
                BorderBrush = borderPrimary,
                BorderThickness = new Thickness(0, 0, 0, 1)
            };
            var headerGrid = new Grid();
            headerGrid.Children.Add(new TextBlock
            {
                Text = "Обновление Панели сервера Valheim",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = textSecondary,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16, 0, 0, 0)
            });

            var btnClose = new Button
            {
                Content = "X",
                FontSize = 11.5,
                Width = 38,
                Height = 37,
                HorizontalAlignment = HorizontalAlignment.Right,
                ToolTip = "Закрыть"
            };
            if (Application.Current?.TryFindResource("ChromeCloseButton") is Style closeStyle)
                btnClose.Style = closeStyle;
            btnClose.Click += (_, _) => dialog.Close();
            headerGrid.Children.Add(btnClose);
            header.Child = headerGrid;
            Grid.SetRow(header, 0);
            layout.Children.Add(header);

            // Контент
            var body = new StackPanel { Margin = new Thickness(20, 16, 20, 14) };

            var versionRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            versionRow.Children.Add(new TextBlock
            {
                Text = $"Доступна версия v{info.LatestVersion}",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = textPrimary
            });
            versionRow.Children.Add(new Border
            {
                Background = TryRes("AccentGoldSoftBgBrush", Color.FromArgb(0x1F, 0xC9, 0x9A, 0x49)),
                BorderBrush = accentGold,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(10, 2, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = $"текущая v{info.CurrentVersion}",
                    FontSize = 11,
                    Foreground = accentGold
                }
            });
            body.Children.Add(versionRow);

            body.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(info.ReleaseTitle) ? "Список изменений релиза:" : SanitizeText(info.ReleaseTitle),
                FontSize = 12.5,
                Foreground = textSecondary,
                Margin = new Thickness(0, 0, 0, 10)
            });

            var notesBox = new Border
            {
                Background = bgSurface,
                BorderBrush = borderPrimary,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Height = 195,
                Child = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(info.ReleaseNotes)
                            ? "Описание изменений не указано в релизе GitHub."
                            : SanitizeText(info.ReleaseNotes),
                        FontSize = 12.5,
                        Foreground = textPrimary,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 19
                    }
                }
            };
            body.Children.Add(notesBox);

            var safetyNote = new TextBlock
            {
                Text = "Конфиги server_config.json, automation_config.json, backups\\ и server_bepinex\\config\\ не затрагиваются.",
                FontSize = 11.5,
                Foreground = okText,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 10, 0, 8)
            };
            body.Children.Add(safetyNote);

            var warningBanner = new Border
            {
                Background = warnBg,
                BorderBrush = warnBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 8, 10, 8),
                Visibility = initialServerRunning ? Visibility.Visible : Visibility.Collapsed,
                Child = new TextBlock
                {
                    Text = "Игровой сервер сейчас запущен. Сначала нажмите \"Сохранить и остановить\", затем повторите установку обновления.",
                    FontSize = 12,
                    Foreground = warnText,
                    TextWrapping = TextWrapping.Wrap
                }
            };
            body.Children.Add(warningBanner);

            var progressBar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Height = 6,
                Margin = new Thickness(0, 10, 0, 4),
                Visibility = Visibility.Collapsed,
                Foreground = accentGold,
                Background = bgSurface,
                BorderBrush = borderPrimary
            };
            body.Children.Add(progressBar);

            var statusText = new TextBlock
            {
                FontSize = 12,
                Foreground = textSecondary,
                TextWrapping = TextWrapping.Wrap,
                Visibility = Visibility.Collapsed
            };
            body.Children.Add(statusText);

            Grid.SetRow(body, 1);
            layout.Children.Add(body);

            // Подвал с кнопками
            var footer = new Border
            {
                Background = bgTitle,
                BorderBrush = borderPrimary,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(16, 12, 16, 12)
            };
            var footerGrid = new Grid();
            var btnOpenPage = new Button
            {
                Content = "Открыть релиз в браузере",
                HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(12, 7, 12, 7)
            };
            if (Application.Current?.TryFindResource("SecondaryButton") is Style secStyle)
                btnOpenPage.Style = secStyle;
            btnOpenPage.Click += (_, _) => OpenExternalUrl(info.ReleasePageUrl);
            footerGrid.Children.Add(btnOpenPage);

            var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var btnLater = new Button
            {
                Content = "Позже",
                Margin = new Thickness(0, 0, 8, 0),
                Padding = new Thickness(14, 7, 14, 7)
            };
            if (Application.Current?.TryFindResource("QuietOutlineButton") is Style quietStyle)
                btnLater.Style = quietStyle;
            btnLater.Click += (_, _) => dialog.Close();

            var btnInstall = new Button
            {
                Content = "Скачать и обновить",
                Padding = new Thickness(16, 7, 16, 7),
                IsEnabled = !initialServerRunning && !string.IsNullOrWhiteSpace(info.DownloadUrl)
            };
            if (Application.Current?.TryFindResource("GoldPrimaryButton") is Style goldStyle)
                btnInstall.Style = goldStyle;

            CancellationTokenSource? cts = null;
            btnInstall.Click += async (_, _) =>
            {
                if (isServerRunningCheck?.Invoke() ?? IsGameServerRunning())
                {
                    warningBanner.Visibility = Visibility.Visible;
                    btnInstall.IsEnabled = false;
                    return;
                }

                btnInstall.IsEnabled = false;
                btnLater.Content = "Отмена";
                progressBar.Visibility = Visibility.Visible;
                statusText.Visibility = Visibility.Visible;
                statusText.Foreground = textSecondary;

                cts = new CancellationTokenSource();
                var progress = new Progress<(int percent, string stage)>(p =>
                {
                    progressBar.Value = p.percent;
                    statusText.Text = p.stage;
                });

                var applyResult = await DownloadAndStageUpdateAsync(info, toolsRoot, isServerRunningCheck, progress, cts.Token);
                if (applyResult.Success && applyResult.RequiresRestart)
                {
                    statusText.Foreground = okText;
                    statusText.Text = applyResult.Message;
                    await Task.Delay(700);
                    dialog.Close();
                    Application.Current?.Shutdown(0);
                }
                else
                {
                    statusText.Foreground = warnText;
                    statusText.Text = applyResult.Message;
                    btnLater.Content = "Закрыть";
                    btnInstall.IsEnabled = !applyResult.BlockedByRunningServer && !string.IsNullOrWhiteSpace(info.DownloadUrl);
                    if (applyResult.BlockedByRunningServer)
                        warningBanner.Visibility = Visibility.Visible;
                }
            };

            dialog.Closing += (_, _) =>
            {
                try { cts?.Cancel(); } catch { }
                cts?.Dispose();
            };

            rightBtns.Children.Add(btnLater);
            rightBtns.Children.Add(btnInstall);
            footerGrid.Children.Add(rightBtns);
            footer.Child = footerGrid;
            Grid.SetRow(footer, 2);
            layout.Children.Add(footer);

            root.Child = layout;
            dialog.Content = root;
            return dialog;
        }

        private async Task<string> TryFetchExpectedSha256Async(string checksumUrl, string targetAssetName, CancellationToken ct)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                string text = await _http.GetStringAsync(checksumUrl, cts.Token).ConfigureAwait(false);
                foreach (string rawLine in text.Split('\n'))
                {
                    string line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line)) continue;
                    if (line.Contains(targetAssetName, StringComparison.OrdinalIgnoreCase))
                    {
                        var match = AnySha256Regex.Match(line);
                        if (match.Success) return match.Groups[1].Value;
                    }
                }

                var fallback = AnySha256Regex.Match(text);
                if (fallback.Success) return fallback.Groups[1].Value;
            }
            catch
            {
                // Не блокируем обновление, если сопутствующий файл хэшей временно недоступен.
            }

            return "";
        }

        private static string ComputeFileSha256(string filePath)
        {
            using var stream = File.OpenRead(filePath);
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static string WriteSafeApplyScript(string stagingRoot, string extractDir, string toolsRoot)
        {
            int currentPid = Environment.ProcessId;
            string scriptPath = Path.Combine(stagingRoot, "apply_update.ps1");
            string escapedExtract = extractDir.Replace("'", "''");
            string escapedRoot = toolsRoot.TrimEnd('\\', '/').Replace("'", "''");
            string exePath = Path.Combine(toolsRoot.TrimEnd('\\', '/'), "ValheimServerPanel.exe").Replace("'", "''");

            // Белый список файлов для обновления: пользовательские конфиги, бэкапы и .cfg гарантированно не трогаем.
            string script = $@"param()
$ErrorActionPreference = 'SilentlyContinue'
$pidToWait = {currentPid}
for ($i = 0; $i -lt 40; $i++) {{
    if (-not (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 300
}}
$srcRoot = '{escapedExtract}'
$dstRoot = '{escapedRoot}'
$allowedExact = @('ValheimServerPanel.exe', 'ValheimPanelBridge.dll', 'start_server.bat', 'help_knowledge_ru.json', 'config_catalog_ru.json')
$protectedNames = @('server_config.json', 'automation_config.json', 'ai_assistant.json', 'ui_state.json')
$files = Get-ChildItem -Path $srcRoot -Recurse -File
foreach ($f in $files) {{
    $rel = $f.FullName.Substring($srcRoot.Length).TrimStart('\', '/')
    $lowerRel = $rel.ToLowerInvariant()
    if ($lowerRel.StartsWith('backups\') -or $lowerRel.StartsWith('logs\') -or $lowerRel.StartsWith('.cache\') -or $lowerRel.StartsWith('server_bepinex\config\')) {{
        continue
    }}
    if ($protectedNames -contains $f.Name.ToLowerInvariant()) {{
        continue
    }}
    $isAllowed = ($allowedExact -contains $f.Name) -or ($f.Extension -eq '.ps1') -or ($lowerRel.StartsWith('docs\') -and $f.Extension -eq '.md')
    if (-not $isAllowed) {{
        continue
    }}
    $target = Join-Path $dstRoot $rel
    $targetDir = Split-Path -Parent $target
    if (-not (Test-Path $targetDir)) {{
        New-Item -ItemType Directory -Path $targetDir -Force | Out-Null
    }}
    Copy-Item -Path $f.FullName -Destination $target -Force
}}
if (Test-Path '{exePath}') {{
    Start-Process -FilePath '{exePath}'
}}
";
            File.WriteAllText(scriptPath, script, new UTF8Encoding(true));
            return scriptPath;
        }

        private static UpdateCheckResult ParseGitHubRelease(string json, string currentVersion)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            string latestVer = NormalizeVersionTag(tag);
            string title = root.TryGetProperty("name", out var nameEl) ? (nameEl.GetString() ?? "") : "";
            string body = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "") : "";
            string htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? (urlEl.GetString() ?? "") : "";
            string published = root.TryGetProperty("published_at", out var pubEl) ? (pubEl.GetString() ?? "") : "";

            string downloadUrl = "";
            string assetName = "";
            long assetSize = 0;
            string checksumUrl = "";

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string aName = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                    string aUrl = asset.TryGetProperty("browser_download_url", out var au) ? (au.GetString() ?? "") : "";
                    long aSize = asset.TryGetProperty("size", out var asz) && asz.TryGetInt64(out long s) ? s : 0;

                    if (aName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) ||
                        aName.Contains("checksum", StringComparison.OrdinalIgnoreCase))
                    {
                        checksumUrl = aUrl;
                        continue;
                    }

                    if (string.IsNullOrEmpty(downloadUrl) &&
                        (aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                         aName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
                    {
                        downloadUrl = aUrl;
                        assetName = aName;
                        assetSize = aSize;
                    }
                }
            }

            string shaFromNotes = "";
            var m = Sha256InTextRegex.Match(body);
            if (m.Success)
                shaFromNotes = m.Groups[1].Value;

            return new UpdateCheckResult
            {
                HasUpdate = IsNewerVersion(latestVer, currentVersion),
                CurrentVersion = currentVersion,
                LatestVersion = latestVer,
                ReleaseTitle = SanitizeText(title),
                ReleaseNotes = SanitizeText(body),
                ReleasePageUrl = htmlUrl,
                DownloadUrl = downloadUrl,
                AssetName = assetName,
                AssetSizeBytes = assetSize,
                ExpectedSha256 = shaFromNotes,
                ChecksumAssetUrl = checksumUrl,
                PublishedAtUtc = published,
                CheckedAtUtc = DateTime.UtcNow,
                FromCache = false,
                IsCheckFailedSilently = false
            };
        }

        private static string NormalizeVersionTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return "";
            string clean = tag.Trim();
            if (clean.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                clean = clean[1..];
            return clean;
        }

        private static bool IsNewerVersion(string latest, string current)
        {
            if (string.IsNullOrWhiteSpace(latest)) return false;
            if (!Version.TryParse(TrimToNumericVersion(latest), out var vLatest)) return false;
            if (!Version.TryParse(TrimToNumericVersion(current), out var vCurrent)) return false;
            return vLatest > vCurrent;
        }

        private static string TrimToNumericVersion(string v)
        {
            string clean = v.Split('-', '+')[0].Trim();
            int dots = clean.Count(c => c == '.');
            if (dots == 0) return clean + ".0.0";
            if (dots == 1) return clean + ".0";
            return clean;
        }

        private static UpdateCheckResult SilentEmptyResult(string currentVer) => new()
        {
            HasUpdate = false,
            CurrentVersion = currentVer,
            CheckedAtUtc = DateTime.UtcNow,
            IsCheckFailedSilently = true
        };

        private static string SanitizePathSegment(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return "latest";
            var chars = input.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray();
            return new string(chars);
        }

        private static string SanitizeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace('\u2014', '-').Replace('\u2013', '-').Trim();
        }

        private static void OpenExternalUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            catch { }
        }

        private static Brush TryRes(string key, Color fallback)
        {
            if (Application.Current?.TryFindResource(key) is Brush b)
                return b;
            var sb = new SolidColorBrush(fallback);
            sb.Freeze();
            return sb;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch { }
        }

        private AutoUpdateConfig LoadConfig()
        {
            try
            {
                if (File.Exists(_configPath))
                {
                    string json = File.ReadAllText(_configPath, Encoding.UTF8);
                    var cfg = JsonSerializer.Deserialize<AutoUpdateConfig>(json, JsonOptions);
                    if (cfg != null)
                    {
                        if (string.IsNullOrWhiteSpace(cfg.Owner) ||
                            string.IsNullOrWhiteSpace(cfg.Repo) ||
                            string.Equals(cfg.Owner, "valheimservertools", StringComparison.OrdinalIgnoreCase))
                        {
                            cfg.Owner = DefaultRepoOwner;
                            cfg.Repo = DefaultRepoName;
                        }
                        return cfg;
                    }
                }
            }
            catch { }

            return new AutoUpdateConfig
            {
                Owner = DefaultRepoOwner,
                Repo = DefaultRepoName,
                CacheTtlHours = 6
            };
        }

        private UpdateCheckResult? LoadCache()
        {
            try
            {
                if (!File.Exists(_cachePath))
                    return null;
                string json = File.ReadAllText(_cachePath, Encoding.UTF8);
                return JsonSerializer.Deserialize<UpdateCheckResult>(json, JsonOptions);
            }
            catch
            {
                return null;
            }
        }

        private void SaveCache(UpdateCheckResult result)
        {
            try
            {
                Directory.CreateDirectory(_appDataDir);
                string json = JsonSerializer.Serialize(result, JsonOptions);
                File.WriteAllText(_cachePath, json, new UTF8Encoding(false));
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _http.Dispose();
        }
    }
}
