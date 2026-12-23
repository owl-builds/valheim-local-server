using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ValheimServerPanel.Services;

namespace ValheimServerPanel.Views
{
    public partial class ModDiffWindow : Window
    {
        private readonly string _toolsRoot;
        private readonly string? _serverBepinexDir;
        private readonly string? _galeProfileDir;
        private readonly ModDiffService _diffService;

        private List<GaleSnapshotDescriptor> _snapshots = new();
        private ModDiffReport? _currentReport;
        private bool _suppressComboEvents;

        public ModDiffWindow(string toolsRoot, string? serverBepinexDir = null, string? galeProfileDir = null)
        {
            InitializeComponent();
            _toolsRoot = toolsRoot;
            _serverBepinexDir = serverBepinexDir;
            _galeProfileDir = galeProfileDir;
            _diffService = new ModDiffService(toolsRoot);

            SourceInitialized += (_, _) => NativeInterop.ApplyObsidianWindowChrome(this, applyRoundedCorners: true);
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    Close();
                }
            };

            Loaded += async (_, _) => await InitializeAndCompareAsync();
        }

        private async Task InitializeAndCompareAsync()
        {
            LoadSnapshotSelectors();
            await RunComparisonAsync();
        }

        private void LoadSnapshotSelectors()
        {
            _suppressComboEvents = true;
            try
            {
                _snapshots = _diffService.ListAvailableSnapshots();
                CmbOldSnapshot.ItemsSource = _snapshots;
                CmbNewSnapshot.ItemsSource = _snapshots;

                if (_snapshots.Count == 0)
                {
                    CmbOldSnapshot.SelectedIndex = -1;
                    CmbNewSnapshot.SelectedIndex = -1;
                    return;
                }

                // По умолчанию: Стало = latest (или первый), Было = previous (или второй)
                var latest = _snapshots.FirstOrDefault(s => s.IsLatest) ?? _snapshots[0];
                var prev = _snapshots.FirstOrDefault(s => s.IsPrevious)
                           ?? _snapshots.FirstOrDefault(s => !string.Equals(s.FilePath, latest.FilePath, StringComparison.OrdinalIgnoreCase));

                CmbNewSnapshot.SelectedItem = latest;
                CmbOldSnapshot.SelectedItem = prev;
            }
            finally
            {
                _suppressComboEvents = false;
            }
        }

        private async Task RunComparisonAsync()
        {
            var newDesc = CmbNewSnapshot.SelectedItem as GaleSnapshotDescriptor;
            var oldDesc = CmbOldSnapshot.SelectedItem as GaleSnapshotDescriptor;

            if (newDesc == null)
            {
                _currentReport = null;
                UpdateKpiCards(null);
                ShowEmptyState("Снимки модов пока не найдены",
                    "Выполните синхронизацию модов с Gale, чтобы сохранить первый снимок состояния сборки.");
                BannerSuspect.Visibility = Visibility.Collapsed;
                TxtStatusBar.Text = "Нет снимков для анализа.";
                return;
            }

            if (oldDesc != null && string.Equals(oldDesc.FilePath, newDesc.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                oldDesc = null;
            }

            BtnCompare.IsEnabled = false;
            BtnRescan.IsEnabled = false;
            TxtStatusBar.Text = "Сравнение снимков и проверка файлов модов...";

            try
            {
                string? oldPath = oldDesc?.FilePath;
                string newPath = newDesc.FilePath;
                string? oldLabel = oldDesc?.DisplayLabel;
                string newLabel = newDesc.DisplayLabel;

                var report = await Task.Run(() =>
                {
                    var oldSnap = ModDiffService.LoadSnapshot(oldPath);
                    var newSnap = ModDiffService.LoadSnapshot(newPath);
                    if (newSnap == null)
                        return null;

                    return _diffService.CompareSnapshots(
                        oldSnap,
                        newSnap,
                        oldLabel,
                        newLabel,
                        _serverBepinexDir,
                        _galeProfileDir);
                });

                _currentReport = report;
                if (report == null)
                {
                    ShowEmptyState("Не удалось прочитать выбранный снимок", "Попробуйте выполнить повторную синхронизацию модов в панели.");
                    TxtStatusBar.Text = "Ошибка чтения снимка.";
                    return;
                }

                UpdateKpiCards(report);
                UpdateSuspectBanner(report);

                // Если снимок пока один - сразу показываем актуальный состав
                if (report.IsSingleSnapshotBaseline && TabDiffAll.IsChecked == true)
                    TabDiffCurrent.IsChecked = true;

                RenderCurrentTab();

                string modeNote = report.IsSingleSnapshotBaseline
                    ? $"Текущий состав: {report.TotalMods} модов, важных серверных: {report.ServerSyncCount}."
                    : $"Сравнение готово: добавлено {report.AddedCount}, удалено {report.RemovedCount}, обновлено {report.UpdatedCount}, изменений настроек: {report.CfgChangedCount}, важных серверных: {report.ServerSyncCount}.";
                TxtStatusBar.Text = modeNote;
            }
            catch (Exception ex)
            {
                TxtStatusBar.Text = "Ошибка сравнения: " + ex.Message;
            }
            finally
            {
                BtnCompare.IsEnabled = true;
                BtnRescan.IsEnabled = true;
            }
        }

        private void UpdateKpiCards(ModDiffReport? report)
        {
            TxtKpiTotal.Text = report?.TotalMods.ToString() ?? "0";
            TxtKpiAdded.Text = report?.AddedCount.ToString() ?? "0";
            TxtKpiRemoved.Text = report?.RemovedCount.ToString() ?? "0";
            TxtKpiUpdated.Text = report != null
                ? (report.MajorBumpCount > 0 ? $"{report.UpdatedCount} ({report.MajorBumpCount}!)" : report.UpdatedCount.ToString())
                : "0";
            TxtKpiCfg.Text = report?.CfgChangedCount.ToString() ?? "0";
            TxtKpiServerSync.Text = report?.ServerSyncCount.ToString() ?? "0";
        }

        private void UpdateSuspectBanner(ModDiffReport report)
        {
            if (!string.IsNullOrWhiteSpace(report.PrimarySuspectPackageId) && report.LatestCrashCard != null)
            {
                ApplyBannerStyle(
                    bg: ResBrush("DangerRedBgBrush", "#291316"),
                    border: ResBrush("DangerRedBorderBrush", "#59242A"),
                    badgeBg: new SolidColorBrush(Color.FromArgb(0x3D, 0xC9, 0x4A, 0x4A)),
                    badgeFg: ResBrush("DangerRedTextBrush", "#E88B8B"));
                TxtBannerBadge.Text = "ВОЗМОЖНАЯ ПРИЧИНА СБОЯ";
                TxtBannerTitle.Text = $"{report.PrimarySuspectTitleRu}: недавно изменён и обнаружен в свежем логе ошибок";
                TxtBannerDesc.Text = report.LatestCrashCard.PlainExplanationRu;
                BannerSuspect.Visibility = Visibility.Visible;
                return;
            }

            if (report.IsSingleSnapshotBaseline)
            {
                ApplyBannerStyle(
                    bg: ResBrush("AccentGoldSoftBgBrush", "#1FC99A49"),
                    border: ResBrush("AccentGoldSoftBorderBrush", "#66C99A49"),
                    badgeBg: new SolidColorBrush(Color.FromArgb(0x30, 0xC9, 0x9A, 0x49)),
                    badgeFg: ResBrush("AccentGoldHoverBrush", "#D8AD5E"));
                TxtBannerBadge.Text = "БАЗОВЫЙ СНИМОК";
                TxtBannerTitle.Text = "Пока сохранён только один снимок сборки";
                TxtBannerDesc.Text = "После следующего обновления модов в Gale и синхронизации здесь появится понятное сравнение версий и настроек.";
                BannerSuspect.Visibility = Visibility.Visible;
                return;
            }

            int serverChangedCount = report.Added
                .Concat(report.Removed)
                .Concat(report.Updated)
                .Concat(report.AllEntries.Where(e => e.ChangeKind == "HashChanged"))
                .Select(e => e)
                .Distinct()
                .Count(e => e.HasServerSync || !string.Equals(e.Scope, "ClientOnly", StringComparison.OrdinalIgnoreCase));

            if (serverChangedCount > 0)
            {
                ApplyBannerStyle(
                    bg: ResBrush("WarnAmberBgBrush", "#282012"),
                    border: ResBrush("WarnAmberBorderBrush", "#5A441E"),
                    badgeBg: new SolidColorBrush(Color.FromArgb(0x33, 0xE0, 0x9F, 0x3E)),
                    badgeFg: ResBrush("WarnAmberTextBrush", "#F2C57C"));
                TxtBannerBadge.Text = "НУЖНО ОБНОВЛЕНИЕ У ДРУЗЕЙ";
                TxtBannerTitle.Text = $"Друзьям нужно обновить профиль в Gale (изменилось {serverChangedCount} важных серверных модов)";
                TxtBannerDesc.Text = "Эти моды влияют на игру на сервере: без обновления у друзей возможна ошибка входа или рассинхронизация.";
                BannerSuspect.Visibility = Visibility.Visible;
                return;
            }

            bool anyOtherChanges = report.AddedCount > 0
                                   || report.UpdatedCount > 0
                                   || report.RemovedCount > 0
                                   || report.HashOnlyChangedCount > 0
                                   || report.CfgChangedCount > 0;

            if (anyOtherChanges)
            {
                ApplyBannerStyle(
                    bg: new SolidColorBrush(Color.FromRgb(0x13, 0x1B, 0x26)),
                    border: new SolidColorBrush(Color.FromRgb(0x28, 0x3B, 0x56)),
                    badgeBg: new SolidColorBrush(Color.FromArgb(0x33, 0x60, 0xA5, 0xFA)),
                    badgeFg: new SolidColorBrush(Color.FromRgb(0x93, 0xC5, 0xFD)));
                TxtBannerBadge.Text = "МОЖНО ЗАХОДИТЬ";
                TxtBannerTitle.Text = "Серверная часть не менялась - друзья смогут зайти, но лучше обновить профиль в Gale для синхронизации настроек";
                TxtBannerDesc.Text = "Изменения затронули только клиентские моды или параметры конфигурации.";
                BannerSuspect.Visibility = Visibility.Visible;
                return;
            }

            ApplyBannerStyle(
                bg: ResBrush("OnlineGreenBgBrush", "#10281B"),
                border: ResBrush("OnlineGreenBorderBrush", "#1E4D33"),
                badgeBg: new SolidColorBrush(Color.FromArgb(0x33, 0x22, 0xC5, 0x5E)),
                badgeFg: ResBrush("OnlineGreenTextBrush", "#4ADE80"));
            TxtBannerBadge.Text = "БЕЗ ИЗМЕНЕНИЙ";
            TxtBannerTitle.Text = "Состав модов не менялся - друзьям ничего обновлять не нужно";
            TxtBannerDesc.Text = "Версии модов и настройки между выбранными снимками полностью совпадают.";
            BannerSuspect.Visibility = Visibility.Visible;
        }

        private void ApplyBannerStyle(Brush bg, Brush border, Brush badgeBg, Brush badgeFg)
        {
            BannerSuspect.Background = bg;
            BannerSuspect.BorderBrush = border;
            BadgeSuspectBorder.Background = badgeBg;
            BadgeSuspectBorder.BorderBrush = border;
            TxtBannerBadge.Foreground = badgeFg;
        }

        private void RenderCurrentTab()
        {
            PanelResults.Children.Clear();
            if (_currentReport == null)
                return;

            List<ModDiffEntry> items;
            string emptyTitle;
            string emptyBody;

            if (TabDiffVersions.IsChecked == true)
            {
                items = _currentReport.Added
                    .Concat(_currentReport.Updated)
                    .Concat(_currentReport.Removed)
                    .OrderByDescending(e => e.IsPrimarySuspect)
                    .ThenByDescending(e => e.IsMajorBump)
                    .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                emptyTitle = "Изменений версий и состава нет";
                emptyBody = "Между выбранными снимками все моды совпадают по версиям и составу.";
            }
            else if (TabDiffCfg.IsChecked == true)
            {
                items = _currentReport.CfgChanges
                    .OrderByDescending(e => e.IsPrimarySuspect)
                    .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                emptyTitle = "Настройки не изменились";
                emptyBody = "В файлах настроек не появилось новых параметров и не пропало старых.";
            }
            else if (TabDiffServerSync.IsChecked == true)
            {
                items = _currentReport.AllEntries
                    .Where(e => e.ChangeKind != "Removed" && e.DllAudit != null)
                    .OrderByDescending(e => e.HasServerSync)
                    .ThenByDescending(e => e.IsPrimarySuspect)
                    .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                emptyTitle = "Файлы модов для проверки не найдены";
                emptyBody = "Убедитесь, что в настройках указаны верные пути к серверу и профилю Gale.";
            }
            else if (TabDiffCurrent.IsChecked == true)
            {
                items = _currentReport.AllEntries
                    .Where(e => e.ChangeKind != "Removed")
                    .OrderByDescending(e => e.IsPrimarySuspect)
                    .ThenByDescending(e => e.HasServerSync)
                    .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                emptyTitle = "Список модов пуст";
                emptyBody = "В выбранном снимке нет активных модов.";
            }
            else
            {
                items = _currentReport.AllEntries
                    .Where(e => e.ChangeKind != "Unchanged" || e.HasCfgChanges || e.IsPrimarySuspect)
                    .OrderByDescending(e => e.IsPrimarySuspect)
                    .ThenByDescending(e => e.IsMajorBump)
                    .ThenBy(e => ChangeSortOrder(e.ChangeKind))
                    .ThenBy(e => e.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                emptyTitle = _currentReport.IsSingleSnapshotBaseline
                    ? "Снимок пока один: изменений нет"
                    : "Отличий между снимками не найдено";
                emptyBody = _currentReport.IsSingleSnapshotBaseline
                    ? "Переключитесь на вкладку \"Текущий состав\" или \"Важные серверные\", чтобы просмотреть моды сборки."
                    : "Состав, версии и настройки полностью совпадают.";
            }

            if (items.Count == 0)
            {
                ShowEmptyState(emptyTitle, emptyBody);
                return;
            }

            foreach (var entry in items)
                PanelResults.Children.Add(BuildEntryCard(entry));
        }

        private Border BuildEntryCard(ModDiffEntry entry)
        {
            var borderBrush = entry.IsPrimarySuspect
                ? ResBrush("DangerRedBorderBrush", "#59242A")
                : entry.IsMajorBump
                    ? ResBrush("WarnAmberBorderBrush", "#5A441E")
                    : ResBrush("BorderPrimaryBrush", "#1F242D");

            var bgBrush = entry.IsPrimarySuspect
                ? ResBrush("DangerRedBgBrush", "#291316")
                : ResBrush("BgSurfaceBrush", "#12161E");

            var card = new Border
            {
                Background = bgBrush,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 11, 14, 11),
                Margin = new Thickness(0, 0, 0, 8)
            };

            var stack = new StackPanel();

            // Первая строка: имя мода + бейджи + версия
            var headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleWrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            titleWrap.Children.Add(new TextBlock
            {
                Text = entry.DisplayName,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = ResBrush("TextPrimaryBrush", "#F3F4F6"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            });

            if (entry.IsPrimarySuspect)
                titleWrap.Children.Add(MakeBadge("Возможная причина сбоя", "#3DC94A4A", "DangerRedTextBrush", "DangerRedBorderBrush"));

            switch (entry.ChangeKind)
            {
                case "Added":
                    titleWrap.Children.Add(MakeBadge("Добавлен", "#10281B", "OnlineGreenTextBrush", "OnlineGreenBorderBrush"));
                    break;
                case "Removed":
                    titleWrap.Children.Add(MakeBadge("Удалён", "#291316", "DangerRedTextBrush", "DangerRedBorderBrush"));
                    break;
                case "Updated":
                    titleWrap.Children.Add(entry.IsMajorBump
                        ? MakeBadge("Крупное обновление", "#3A280D", "WarnAmberTextBrush", "WarnAmberBorderBrush")
                        : entry.IsDowngrade
                            ? MakeBadge("Откат версии", "#291316", "DangerRedTextBrush", "DangerRedBorderBrush")
                            : MakeBadge("Обновлён", "#1FC99A49", "AccentGoldHoverBrush", "AccentGoldSoftBorderBrush"));
                    break;
                case "HashChanged":
                    titleWrap.Children.Add(MakeBadge("Обновлён файл мода", "#282012", "WarnAmberTextBrush", "WarnAmberBorderBrush"));
                    break;
            }

            if (entry.HasServerSync)
                titleWrap.Children.Add(MakeBadge("Важный серверный", "#1FC99A49", "AccentGoldBrush", "AccentGoldSoftBorderBrush"));

            Grid.SetColumn(titleWrap, 0);
            headerGrid.Children.Add(titleWrap);

            string versionText = entry.ChangeKind switch
            {
                "Updated" => $"{entry.OldVersion} -> {entry.NewVersion}",
                "Removed" => $"v{entry.OldVersion}",
                _ => !string.IsNullOrWhiteSpace(entry.NewVersion) ? $"v{entry.NewVersion}" : "-"
            };

            var verBlock = new TextBlock
            {
                Text = versionText,
                FontFamily = (FontFamily)FindResource("MonoFontFamily"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = entry.IsMajorBump
                    ? ResBrush("WarnAmberTextBrush", "#F2C57C")
                    : entry.ChangeKind == "Updated"
                        ? ResBrush("AccentGoldHoverBrush", "#D8AD5E")
                        : ResBrush("TextSecondaryBrush", "#8B94A5"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            };
            Grid.SetColumn(verBlock, 1);
            headerGrid.Children.Add(verBlock);
            stack.Children.Add(headerGrid);

            // Вторая строка: понятные метаданные без технического шума
            var metaParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(entry.ScopeRu))
                metaParts.Add(entry.ScopeRu);
            if (!string.IsNullOrWhiteSpace(entry.Source))
                metaParts.Add(entry.Source == "Local" ? "Локальный" : entry.Source);

            var techParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(entry.PackageId))
                techParts.Add($"Пакет: {entry.PackageId}");
            if (!string.IsNullOrWhiteSpace(entry.PrimaryDll))
                techParts.Add($"Файл: {entry.PrimaryDll}");
            if (entry.DllAudit != null && entry.DllAudit.Ok && !string.IsNullOrWhiteSpace(entry.DllAudit.AssemblyVersion))
                techParts.Add($"Версия сборки: {entry.DllAudit.AssemblyVersion}");
            if (!string.IsNullOrWhiteSpace(entry.TargetFramework) && entry.TargetFramework != "Не определён")
                techParts.Add($"Платформа: {entry.TargetFramework}");
            if (entry.ReferencesAssemblyValheim)
                techParts.Add("Использует ядро игры (assembly_valheim)");

            if (techParts.Count > 0)
                card.ToolTip = string.Join("\n", techParts);

            if (metaParts.Count > 0)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = string.Join("  |  ", metaParts),
                    FontSize = 11.2,
                    Foreground = ResBrush("TextMutedBrush", "#596273"),
                    Margin = new Thickness(0, 4, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            if (!string.IsNullOrWhiteSpace(entry.SuspectReasonRu))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = entry.SuspectReasonRu,
                    FontSize = 11.5,
                    Foreground = ResBrush("DangerRedTextBrush", "#E88B8B"),
                    Margin = new Thickness(0, 5, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            // Изменения настроек (свёрнуто по умолчанию)
            if (entry.HasCfgChanges)
            {
                int totalChanged = entry.AddedCfgKeys.Count + entry.RemovedCfgKeys.Count;
                var cfgBox = new Border
                {
                    Background = ResBrush("BgInputBrush", "#0E1219"),
                    BorderBrush = ResBrush("BorderSubtleBrush", "#171B22"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 6, 0, 0)
                };
                var cfgStack = new StackPanel();
                if (!string.IsNullOrWhiteSpace(entry.ConfigFileName))
                {
                    cfgStack.Children.Add(new TextBlock
                    {
                        Text = $"Файл настроек: {entry.ConfigFileName}",
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = ResBrush("TextSecondaryBrush", "#8B94A5"),
                        Margin = new Thickness(0, 0, 0, 4)
                    });
                }

                foreach (string k in entry.AddedCfgKeys.Take(12))
                {
                    cfgStack.Children.Add(new TextBlock
                    {
                        Text = $"+ {k}",
                        FontFamily = (FontFamily)FindResource("MonoFontFamily"),
                        FontSize = 11,
                        Foreground = ResBrush("OnlineGreenTextBrush", "#4ADE80")
                    });
                }
                if (entry.AddedCfgKeys.Count > 12)
                {
                    cfgStack.Children.Add(new TextBlock
                    {
                        Text = $"... и ещё {entry.AddedCfgKeys.Count - 12} новых параметров",
                        FontSize = 10.8,
                        Foreground = ResBrush("TextMutedBrush", "#596273")
                    });
                }

                foreach (string k in entry.RemovedCfgKeys.Take(12))
                {
                    cfgStack.Children.Add(new TextBlock
                    {
                        Text = $"- {k}",
                        FontFamily = (FontFamily)FindResource("MonoFontFamily"),
                        FontSize = 11,
                        Foreground = ResBrush("DangerRedTextBrush", "#E88B8B")
                    });
                }
                if (entry.RemovedCfgKeys.Count > 12)
                {
                    cfgStack.Children.Add(new TextBlock
                    {
                        Text = $"... и ещё {entry.RemovedCfgKeys.Count - 12} удалённых параметров",
                        FontSize = 10.8,
                        Foreground = ResBrush("TextMutedBrush", "#596273")
                    });
                }

                cfgBox.Child = cfgStack;
                var cfgExpander = new Expander
                {
                    Header = $"Изменились настройки ({totalChanged} параметров) - показать подробности",
                    IsExpanded = false,
                    FontSize = 11.5,
                    Foreground = ResBrush("TextSecondaryBrush", "#8B94A5"),
                    Margin = new Thickness(0, 8, 0, 0),
                    Content = cfgBox
                };
                stack.Children.Add(cfgExpander);
            }

            if (techParts.Count > 0)
            {
                var techText = new TextBlock
                {
                    Text = string.Join("  |  ", techParts),
                    FontSize = 10.8,
                    Foreground = ResBrush("TextMutedBrush", "#596273"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(12, 4, 0, 0)
                };
                var techExpander = new Expander
                {
                    Header = "Технические детали",
                    IsExpanded = false,
                    FontSize = 10.8,
                    Foreground = ResBrush("TextMutedBrush", "#596273"),
                    Margin = new Thickness(0, 6, 0, 0),
                    Content = techText
                };
                stack.Children.Add(techExpander);
            }

            card.Child = stack;
            return card;
        }

        private Border MakeBadge(string text, string bgHex, string fgResKey, string borderResKey)
        {
            return new Border
            {
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bgHex)),
                BorderBrush = ResBrush(borderResKey, "#252D3A"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ResBrush(fgResKey, "#F3F4F6")
                }
            };
        }

        private void ShowEmptyState(string title, string body)
        {
            PanelResults.Children.Clear();
            PanelResults.Children.Add(new Border
            {
                Background = ResBrush("BgSurfaceBrush", "#12161E"),
                BorderBrush = ResBrush("BorderPrimaryBrush", "#1F242D"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(24),
                Margin = new Thickness(0, 18, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                MaxWidth = 560,
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock
                        {
                            Text = title,
                            FontSize = 15,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = ResBrush("TextPrimaryBrush", "#F3F4F6"),
                            HorizontalAlignment = HorizontalAlignment.Center
                        },
                        new TextBlock
                        {
                            Text = body,
                            FontSize = 12,
                            Foreground = ResBrush("TextSecondaryBrush", "#8B94A5"),
                            TextWrapping = TextWrapping.Wrap,
                            TextAlignment = TextAlignment.Center,
                            Margin = new Thickness(0, 6, 0, 0)
                        }
                    }
                }
            });
        }

        private static int ChangeSortOrder(string kind) => kind switch
        {
            "Updated" => 0,
            "HashChanged" => 1,
            "Added" => 2,
            "Removed" => 3,
            _ => 4
        };

        private Brush ResBrush(string key, string fallbackHex)
        {
            if (TryFindResource(key) is Brush b)
                return b;
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallbackHex));
        }

        public void RenderPreviewToPng(string outputPath)
        {
            UpdateLayout();
            int width = Math.Max(1, (int)ActualWidth);
            int height = Math.Max(1, (int)ActualHeight);
            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(this);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            using var fs = File.Create(outputPath);
            encoder.Save(fs);
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.LeftButton == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        }

        private async void SnapshotCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressComboEvents || !IsLoaded)
                return;
            await RunComparisonAsync();
        }

        private async void BtnCompare_Click(object sender, RoutedEventArgs e)
        {
            await RunComparisonAsync();
        }

        private async void BtnRescan_Click(object sender, RoutedEventArgs e)
        {
            LoadSnapshotSelectors();
            await RunComparisonAsync();
        }

        private void FilterTab_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded)
                return;
            RenderCurrentTab();
        }

        private void BtnOpenSnapshotsDir_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(_diffService.SnapshotsDir);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_diffService.SnapshotsDir}\"") { UseShellExecute = true });
            }
            catch { }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
