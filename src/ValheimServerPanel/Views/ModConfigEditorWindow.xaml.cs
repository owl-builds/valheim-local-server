using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ValheimServerPanel.Models;
using ValheimServerPanel.Services;

namespace ValheimServerPanel.Views
{
    public partial class ModConfigEditorWindow : Window
    {
        private static readonly Brush RecAppliedBg = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x20, 0x18)));
        private static readonly Brush RecAppliedBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x1E, 0x4A, 0x34)));
        private static readonly Brush RecAppliedFg = Freeze(new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)));
        private static readonly Brush RecDiffBg = Freeze(new SolidColorBrush(Color.FromRgb(0x1F, 0x1A, 0x10)));
        private static readonly Brush RecDiffBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x54, 0x42, 0x21)));
        private static readonly Brush RecDiffFg = Freeze(new SolidColorBrush(Color.FromRgb(0xE8, 0xC4, 0x7C)));

        private static readonly Brush SyncBadgeBg = Freeze(new SolidColorBrush(Color.FromRgb(0x13, 0x22, 0x1B)));
        private static readonly Brush SyncBadgeBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x21, 0x42, 0x33)));
        private static readonly Brush SyncBadgeFg = Freeze(new SolidColorBrush(Color.FromRgb(0x6E, 0xD0, 0x99)));

        private static readonly Brush LocalBadgeBg = Freeze(new SolidColorBrush(Color.FromRgb(0x17, 0x1B, 0x23)));
        private static readonly Brush LocalBadgeBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x28, 0x31, 0x40)));
        private static readonly Brush LocalBadgeFg = Freeze(new SolidColorBrush(Color.FromRgb(0x8B, 0x94, 0xA5)));

        private static readonly Brush ErrorBorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xC9, 0x4A, 0x4A)));

        public static readonly IMultiValueConverter SidebarSubtitleConverterInstance = new SidebarSubtitleConverter();
        private static HashSet<string> _activeHiddenFiles = new(StringComparer.OrdinalIgnoreCase);

        private readonly string _configDir;
        private readonly HashSet<string> _hiddenFiles;
        private readonly List<BepInExConfigFile> _allLoadedFiles;
        private readonly List<BepInExConfigFile> _gameFiles;
        private readonly List<BepInExConfigFile> _systemFiles;
        private readonly BepInExConfigFile _pinnedSummaryItem;
        private readonly ModConfigCatalogService _catalog;
        private BepInExConfigFile? _selectedFile;
        private bool _forceClose;
        private bool _showSystemConfigs;

        public bool AnySaved { get; private set; }
        public bool CatalogLoaded => _catalog.IsLoaded;

        private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        public ModConfigEditorWindow(string configDir, string? initialFileName = null)
        {
            _configDir = configDir;
            InitializeComponent();

            SourceInitialized += (_, _) => NativeInterop.ApplyObsidianWindowChrome(this, applyRoundedCorners: true);
            Closing += ModConfigEditorWindow_Closing;
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    BtnClose_Click(this, new RoutedEventArgs());
                }
            };

            string? toolsRoot = Directory.GetParent(configDir)?.Parent?.FullName;
            _hiddenFiles = BepInExConfigParser.LoadHiddenConfigFiles(toolsRoot);
            _activeHiddenFiles = _hiddenFiles;
            _catalog = ModConfigCatalogService.Load(toolsRoot);

            _allLoadedFiles = BepInExConfigParser.LoadAllConfigs(configDir, includeSystem: true, _hiddenFiles);
            _catalog.ApplyCatalog(_allLoadedFiles);

            // Разделяем игровые и системные конфиги, сортируем по русскому названию
            _gameFiles = _allLoadedFiles
                .Where(f => !BepInExConfigParser.IsSystemConfigFile(f.FileName, _hiddenFiles))
                .OrderBy(f => f.DisplayTitle, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            _systemFiles = _allLoadedFiles
                .Where(f => BepInExConfigParser.IsSystemConfigFile(f.FileName, _hiddenFiles))
                .OrderBy(f => f.DisplayTitle, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            if (_systemFiles.Count > 0)
            {
                ChkShowSystemConfigs.Content = $"Показать системные ({_systemFiles.Count})";
                ChkShowSystemConfigs.Visibility = Visibility.Visible;
            }
            else
            {
                ChkShowSystemConfigs.Visibility = Visibility.Collapsed;
            }

            int totalPinned = _gameFiles.Sum(f => f.PinnedCount);
            _pinnedSummaryItem = new BepInExConfigFile
            {
                FileName = "__pinned_overview__",
                DisplayTitleRu = $"Главные настройки сборки ({totalPinned})",
                SummaryRu = "Ключевые балансные параметры всех модов сервера под честный кооп на 5 игроков",
                IsPinnedSummaryVirtual = true,
                VirtualPinnedCount = totalPinned
            };

            foreach (var f in _allLoadedFiles)
            {
                foreach (var s in f.Sections)
                {
                    foreach (var entry in s.Entries)
                    {
                        entry.PropertyChanged += (_, args) =>
                        {
                            if (args.PropertyName == nameof(BepInExConfigEntry.Value))
                            {
                                f.NotifyDirtyChanged();
                                _pinnedSummaryItem.NotifyDirtyChanged();
                                UpdateDirtyUi();
                            }
                        };
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(initialFileName) &&
                _systemFiles.Any(f => string.Equals(f.FileName, initialFileName, StringComparison.OrdinalIgnoreCase)))
            {
                _showSystemConfigs = true;
                ChkShowSystemConfigs.IsChecked = true;
            }

            BtnApplyAllRecommended.IsEnabled = _gameFiles
                .SelectMany(f => f.Sections)
                .SelectMany(s => s.Entries)
                .Any(e => e.HasRecommendation);

            ApplyModFilter(initialFileName);
            UpdateDirtyUi();
        }

        private void ChkShowSystemConfigs_Changed(object sender, RoutedEventArgs e)
        {
            _showSystemConfigs = ChkShowSystemConfigs.IsChecked == true;
            ApplyModFilter(_selectedFile?.FileName);
        }

        private void ApplyModFilter(string? selectFileName = null)
        {
            string q = (TxtSearchMod.Text ?? "").Trim();
            var filtered = new List<BepInExConfigFile>();
            var pool = _showSystemConfigs
                ? _gameFiles.Concat(_systemFiles).ToList()
                : _gameFiles;

            if (q.Length == 0 && _pinnedSummaryItem.VirtualPinnedCount > 0)
            {
                filtered.Add(_pinnedSummaryItem);
            }

            foreach (var f in pool)
            {
                if (q.Length == 0)
                {
                    filtered.Add(f);
                    continue;
                }
                if (f.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    f.FileName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    f.SummaryRu.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    f.Sections.Any(s =>
                        s.EffectiveName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        s.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        s.Entries.Any(e =>
                            e.EffectiveLabel.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            e.Key.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            e.EffectiveDescription.Contains(q, StringComparison.OrdinalIgnoreCase))))
                {
                    filtered.Add(f);
                }
            }

            LstConfigFiles.ItemsSource = filtered;
            TxtEmptyConfigs.Visibility = pool.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (filtered.Count == 0)
            {
                _selectedFile = null;
                PanelSections.Children.Clear();
                TxtSelectedTitle.Text = "Ничего не найдено";
                TxtSelectedSummary.Text = "";
                TxtSelectedMeta.Text = "";
                BtnApplyRecommended.IsEnabled = false;
                return;
            }

            BepInExConfigFile? target = null;
            if (!string.IsNullOrWhiteSpace(selectFileName))
                target = filtered.FirstOrDefault(x => string.Equals(x.FileName, selectFileName, StringComparison.OrdinalIgnoreCase));
            if (target == null && _selectedFile != null && filtered.Contains(_selectedFile))
                target = _selectedFile;
            target ??= filtered[0];

            LstConfigFiles.SelectedItem = target;
        }

        private void LstConfigFiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _selectedFile = LstConfigFiles.SelectedItem as BepInExConfigFile;
            RebuildContent();
        }

        private void TxtSearchMod_TextChanged(object sender, TextChangedEventArgs e)
        {
            TxtSearchModPlaceholder.Visibility = string.IsNullOrEmpty(TxtSearchMod.Text) ? Visibility.Visible : Visibility.Collapsed;
            ApplyModFilter();
        }

        private void TxtFilterParam_TextChanged(object sender, TextChangedEventArgs e)
        {
            TxtFilterParamPlaceholder.Visibility = string.IsNullOrEmpty(TxtFilterParam.Text) ? Visibility.Visible : Visibility.Collapsed;
            RebuildContent();
        }

        private void RebuildContent()
        {
            PanelSections.Children.Clear();
            if (_selectedFile == null) return;

            string q = (TxtFilterParam.Text ?? "").Trim();
            if (_selectedFile.IsPinnedSummaryVirtual)
            {
                BuildPinnedOverview(q);
            }
            else
            {
                BuildSingleModView(_selectedFile, q);
            }

            ScrollSections.ScrollToTop();
        }

        private void BuildPinnedOverview(string query)
        {
            TxtSelectedTitle.Text = _pinnedSummaryItem.DisplayTitle;
            TxtSelectedSummary.Text = _pinnedSummaryItem.SummaryRu;
            TxtSelectedSummary.Visibility = Visibility.Visible;

            var recs = GetCurrentRecommendedEntries();
            int matchedCount = recs.Count(e => e.MatchesRecommended);
            TxtSelectedMeta.Text = $"Ключевых параметров: {_pinnedSummaryItem.VirtualPinnedCount}  |  рекомендаций: {recs.Count} (оптимально: {matchedCount})";
            BtnApplyRecommended.Content = "Применить на этом экране";
            BtnApplyRecommended.IsEnabled = recs.Count > 0;

            var cardBg = (Brush)FindResource("BgSurfaceBrush");
            var cardBorder = (Brush)FindResource("BorderPrimaryBrush");
            var textMuted = (Brush)FindResource("TextMutedBrush");
            var goldBrush = (Brush)FindResource("AccentGoldHoverBrush");

            int renderedMods = 0;
            foreach (var file in _gameFiles)
            {
                var pinnedEntries = file.Sections
                    .SelectMany(s => s.Entries)
                    .Where(e => e.IsPinned && EntryMatchesQuery(e, file.DisplayTitle, query))
                    .ToList();
                if (pinnedEntries.Count == 0) continue;
                renderedMods++;

                var card = CreateCard(cardBg, cardBorder);
                var stack = new StackPanel();

                var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var titleStack = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
                titleStack.Children.Add(new TextBlock
                {
                    Text = file.DisplayTitle,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = goldBrush,
                    TextWrapping = TextWrapping.Wrap
                });
                if (!string.IsNullOrWhiteSpace(file.SummaryRu))
                {
                    titleStack.Children.Add(new TextBlock
                    {
                        Text = file.SummaryRu,
                        FontSize = 11.5,
                        Foreground = (Brush)FindResource("TextSecondaryBrush"),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 1, 0, 0)
                    });
                }
                Grid.SetColumn(titleStack, 0);
                headerGrid.Children.Add(titleStack);

                var btnOpenMod = new Button
                {
                    Content = "Все параметры",
                    Style = (Style)FindResource("TableActionButton"),
                    Padding = new Thickness(10, 4, 10, 4),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var targetFile = file;
                btnOpenMod.Click += (_, _) => { LstConfigFiles.SelectedItem = targetFile; };
                Grid.SetColumn(btnOpenMod, 1);
                headerGrid.Children.Add(btnOpenMod);

                stack.Children.Add(headerGrid);

                for (int i = 0; i < pinnedEntries.Count; i++)
                {
                    stack.Children.Add(BuildEntryRow(pinnedEntries[i], i < pinnedEntries.Count - 1));
                }

                card.Child = stack;
                PanelSections.Children.Add(card);
            }

            if (renderedMods == 0)
            {
                PanelSections.Children.Add(new TextBlock
                {
                    Text = "По заданному фильтру главные параметры не найдены.",
                    FontSize = 12.5,
                    Foreground = textMuted,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 48, 0, 0)
                });
            }
        }

        private void BuildSingleModView(BepInExConfigFile file, string query)
        {
            TxtSelectedTitle.Text = file.DisplayTitle;
            if (!string.IsNullOrWhiteSpace(file.SummaryRu))
            {
                TxtSelectedSummary.Text = file.SummaryRu;
                TxtSelectedSummary.Visibility = Visibility.Visible;
            }
            else
            {
                TxtSelectedSummary.Text = "";
                TxtSelectedSummary.Visibility = Visibility.Collapsed;
            }

            string verPart = string.IsNullOrWhiteSpace(file.PluginVersion) ? "" : $"Версия {file.PluginVersion}  |  ";
            TxtSelectedMeta.Text = $"{verPart}{file.FileName}  |  параметров: {file.TotalEntries}";

            var modRecs = file.Sections.SelectMany(s => s.Entries).Where(e => e.HasRecommendation).ToList();
            BtnApplyRecommended.Content = "Применить рекомендуемые для мода";
            BtnApplyRecommended.IsEnabled = modRecs.Count > 0;

            var cardBg = (Brush)FindResource("BgSurfaceBrush");
            var cardBorder = (Brush)FindResource("BorderPrimaryBrush");
            var goldBorder = (Brush)FindResource("AccentGoldBrush");
            var goldText = (Brush)FindResource("AccentGoldHoverBrush");
            var textMuted = (Brush)FindResource("TextMutedBrush");

            // 1. Закреплённые главные параметры мода сверху
            var pinnedEntries = file.Sections
                .SelectMany(s => s.Entries)
                .Where(e => e.IsPinned && EntryMatchesQuery(e, "", query))
                .ToList();

            if (pinnedEntries.Count > 0)
            {
                var pinnedCard = new Border
                {
                    Background = cardBg,
                    BorderBrush = goldBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(18, 14, 18, 12),
                    Margin = new Thickness(0, 0, 0, 14)
                };
                var pStack = new StackPanel();
                pStack.Children.Add(new TextBlock
                {
                    Text = $"ГЛАВНЫЕ ПАРАМЕТРЫ МОДА ({pinnedEntries.Count})",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = goldText,
                    Margin = new Thickness(0, 0, 0, 6)
                });

                for (int i = 0; i < pinnedEntries.Count; i++)
                    pStack.Children.Add(BuildEntryRow(pinnedEntries[i], i < pinnedEntries.Count - 1));

                pinnedCard.Child = pStack;
                PanelSections.Children.Add(pinnedCard);
            }

            // 2. Второстепенные / дополнительные параметры (в Expander с ленивым построением)
            var extraSections = new List<(BepInExConfigSection Section, List<BepInExConfigEntry> Entries)>();
            int extraCount = 0;
            foreach (var sec in file.Sections)
            {
                var entries = sec.Entries
                    .Where(e => !e.IsPinned && EntryMatchesQuery(e, "", query))
                    .ToList();
                if (entries.Count == 0) continue;
                extraSections.Add((sec, entries));
                extraCount += entries.Count;
            }

            if (extraCount > 0)
            {
                bool autoExpand = pinnedEntries.Count == 0 || query.Length > 0;
                var exp = new Expander
                {
                    Header = $"Остальные и детальные параметры ({extraCount})",
                    IsExpanded = autoExpand,
                    Margin = new Thickness(0, 0, 0, 12)
                };

                var host = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
                bool populated = false;
                void PopulateExtra()
                {
                    if (populated) return;
                    populated = true;
                    foreach (var (sec, entries) in extraSections)
                    {
                        var secCard = CreateCard(cardBg, cardBorder);
                        var secStack = new StackPanel();
                        secStack.Children.Add(new TextBlock
                        {
                            Text = sec.EffectiveName.ToUpperInvariant(),
                            Style = (Style)FindResource("SectionCaption"),
                            Margin = new Thickness(0, 0, 0, 6)
                        });
                        for (int i = 0; i < entries.Count; i++)
                            secStack.Children.Add(BuildEntryRow(entries[i], i < entries.Count - 1));
                        secCard.Child = secStack;
                        host.Children.Add(secCard);
                    }
                }

                if (autoExpand)
                {
                    PopulateExtra();
                }
                else
                {
                    exp.Expanded += (_, _) => PopulateExtra();
                }

                exp.Content = host;
                PanelSections.Children.Add(exp);
            }

            if (pinnedEntries.Count == 0 && extraCount == 0)
            {
                PanelSections.Children.Add(new TextBlock
                {
                    Text = file.TotalEntries == 0
                        ? "У этого мода нет пользовательских настроек."
                        : "По заданному фильтру параметры не найдены.",
                    FontSize = 12.5,
                    Foreground = textMuted,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 48, 0, 0)
                });
            }
        }

        private static bool EntryMatchesQuery(BepInExConfigEntry e, string modTitle, string query)
        {
            if (string.IsNullOrEmpty(query)) return true;
            return e.EffectiveLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
                || e.EffectiveDescription.Contains(query, StringComparison.OrdinalIgnoreCase)
                || e.SectionLabelRu.Contains(query, StringComparison.OrdinalIgnoreCase)
                || e.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                || e.Section.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrEmpty(modTitle) && modTitle.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        private static Border CreateCard(Brush bg, Brush border)
        {
            return new Border
            {
                Background = bg,
                BorderBrush = border,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 12, 16, 10),
                Margin = new Thickness(0, 0, 0, 12)
            };
        }

        private Border BuildEntryRow(BepInExConfigEntry entry, bool drawBottomSeparator)
        {
            var subtleBorder = (Brush)FindResource("BorderSubtleBrush");
            var textPrimary = (Brush)FindResource("TextPrimaryBrush");
            var textSecondary = (Brush)FindResource("TextSecondaryBrush");
            var textMuted = (Brush)FindResource("TextMutedBrush");
            var monoFont = (FontFamily)FindResource("MonoFontFamily");

            var rowBorder = new Border
            {
                BorderBrush = subtleBorder,
                BorderThickness = drawBottomSeparator ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                Padding = new Thickness(0, 8, 0, 9)
            };

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(195) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (entry.HasRecommendation)
            {
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
            }

            // Левая часть: русское название + бейдж синхронизации + описание + стандарт мода
            var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            var titleWrap = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleWrap.Children.Add(new TextBlock
            {
                Text = entry.EffectiveLabel,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
                Foreground = textPrimary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 6, 0)
            });

            if (!string.IsNullOrWhiteSpace(entry.SyncScope))
            {
                bool isSynced = string.Equals(entry.SyncScope, "Synced", StringComparison.OrdinalIgnoreCase);
                titleWrap.Children.Add(new Border
                {
                    Background = isSynced ? SyncBadgeBg : LocalBadgeBg,
                    BorderBrush = isSynced ? SyncBadgeBorder : LocalBadgeBorder,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = isSynced ? "Синхр. с игроками" : "Только сервер",
                        FontSize = 9.5,
                        Foreground = isSynced ? SyncBadgeFg : LocalBadgeFg
                    }
                });
            }
            infoStack.Children.Add(titleWrap);

            if (entry.HasDescription)
            {
                infoStack.Children.Add(new TextBlock
                {
                    Text = entry.EffectiveDescription,
                    FontSize = 11.2,
                    Foreground = textSecondary,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 15,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }

            if (entry.HasDefault)
            {
                infoStack.Children.Add(new TextBlock
                {
                    Text = entry.DefaultHint,
                    FontSize = 10.5,
                    Foreground = textMuted,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            Grid.SetColumn(infoStack, 0);
            rowGrid.Children.Add(infoStack);

            // Средняя часть: контрол ввода
            FrameworkElement editor = BuildEditorControl(entry, monoFont);
            editor.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(editor, 2);
            rowGrid.Children.Add(editor);

            // Кнопка сброса к стандарту мода
            var btnReset = new Button
            {
                Content = "Сброс",
                Style = (Style)FindResource("TableActionButton"),
                Margin = new Thickness(6, 0, 0, 0),
                Padding = new Thickness(8, 4, 8, 4),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = entry.HasDefault ? $"Сбросить к стандарту мода ({entry.FormatValueRu(entry.DefaultValue)})" : "Стандарт не указан"
            };
            btnReset.SetBinding(IsEnabledProperty, new Binding(nameof(BepInExConfigEntry.CanResetToDefault)) { Source = entry, Mode = BindingMode.OneWay });
            btnReset.Click += (_, _) =>
            {
                if (entry.HasDefault) entry.Value = entry.DefaultValue;
            };
            Grid.SetColumn(btnReset, 3);
            rowGrid.Children.Add(btnReset);

            // Правая часть: блок рекомендации с кнопкой "Применить"
            if (entry.HasRecommendation)
            {
                var recCard = BuildRecommendationBox(entry);
                Grid.SetColumn(recCard, 5);
                rowGrid.Children.Add(recCard);
            }

            rowBorder.Child = rowGrid;
            return rowBorder;
        }

        private Border BuildRecommendationBox(BepInExConfigEntry entry)
        {
            var box = new Border
            {
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 6, 9, 6),
                VerticalAlignment = VerticalAlignment.Center
            };

            var stack = new StackPanel();
            var topGrid = new Grid();
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var lblRec = new TextBlock
            {
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(lblRec, 0);
            topGrid.Children.Add(lblRec);

            var btnApply = new Button
            {
                Content = "Применить",
                Style = (Style)FindResource("TableActionButton"),
                Padding = new Thickness(7, 2, 7, 2),
                FontSize = 10.5,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            btnApply.Click += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(entry.RecommendedValue))
                    entry.Value = entry.RecommendedValue;
            };
            Grid.SetColumn(btnApply, 1);
            topGrid.Children.Add(btnApply);

            stack.Children.Add(topGrid);

            if (!string.IsNullOrWhiteSpace(entry.RecommendationNoteRu))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = entry.RecommendationNoteRu,
                    FontSize = 10.3,
                    Foreground = (Brush)FindResource("TextSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 13.5,
                    Margin = new Thickness(0, 2, 0, 0)
                });
            }

            void RefreshRecState()
            {
                bool matched = entry.MatchesRecommended;
                box.Background = matched ? RecAppliedBg : RecDiffBg;
                box.BorderBrush = matched ? RecAppliedBorder : RecDiffBorder;
                lblRec.Foreground = matched ? RecAppliedFg : RecDiffFg;
                lblRec.Text = matched
                    ? "✓ Оптимально"
                    : $"Рекомендуется: {entry.RecommendedValueLabelRu}";
                btnApply.Visibility = matched ? Visibility.Collapsed : Visibility.Visible;
            }

            RefreshRecState();
            entry.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(BepInExConfigEntry.Value) or nameof(BepInExConfigEntry.MatchesRecommended))
                {
                    RefreshRecState();
                }
            };

            box.Child = stack;
            return box;
        }

        private static FrameworkElement BuildEditorControl(BepInExConfigEntry entry, FontFamily monoFont)
        {
            switch (entry.EditorKind)
            {
                case ConfigEditorKind.Bool:
                {
                    var chk = new CheckBox
                    {
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 0, 4, 0)
                    };
                    chk.SetBinding(ToggleButton.IsCheckedProperty, new Binding(nameof(BepInExConfigEntry.BoolValue))
                    {
                        Source = entry,
                        Mode = BindingMode.TwoWay
                    });
                    chk.SetBinding(ContentControl.ContentProperty, new Binding(nameof(BepInExConfigEntry.BoolValue))
                    {
                        Source = entry,
                        Converter = BoolLabelConverter.Instance
                    });
                    return chk;
                }

                case ConfigEditorKind.EnumDropdown:
                {
                    var items = entry.AcceptableValues
                        .Select(raw => new EnumChoiceItem(raw, entry.FormatValueRu(raw)))
                        .ToList();
                    var cmb = new ComboBox
                    {
                        ItemsSource = items,
                        SelectedValuePath = nameof(EnumChoiceItem.RawValue),
                        DisplayMemberPath = nameof(EnumChoiceItem.LabelRu),
                        FontSize = 11.5,
                        Height = 30,
                        Padding = new Thickness(8, 2, 8, 2)
                    };
                    VirtualizingPanel.SetIsVirtualizing(cmb, true);
                    cmb.SetBinding(Selector.SelectedValueProperty, new Binding(nameof(BepInExConfigEntry.Value))
                    {
                        Source = entry,
                        Mode = BindingMode.TwoWay
                    });
                    return cmb;
                }

                case ConfigEditorKind.NumberRange:
                {
                    var grid = new Grid();
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
                    grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });

                    var slider = new Slider
                    {
                        Minimum = entry.RangeMin ?? 0,
                        Maximum = entry.RangeMax ?? 1,
                        TickFrequency = entry.RangeStep,
                        IsSnapToTickEnabled = true
                    };
                    slider.SetBinding(RangeBase.ValueProperty, new Binding(nameof(BepInExConfigEntry.NumericValue))
                    {
                        Source = entry,
                        Mode = BindingMode.TwoWay
                    });
                    Grid.SetColumn(slider, 0);
                    grid.Children.Add(slider);

                    var defaultBorder = (Brush)Application.Current.FindResource("BorderControlBrush");
                    var tb = new TextBox
                    {
                        FontFamily = monoFont,
                        FontSize = 11.5,
                        Height = 28,
                        Padding = new Thickness(6, 2, 6, 2),
                        HorizontalContentAlignment = HorizontalAlignment.Right,
                        Text = entry.Value
                    };
                    bool updatingFromEntry = false;
                    void ValidateRangeText(bool commitOrRevert)
                    {
                        string raw = (tb.Text ?? "").Trim();
                        string norm = raw.Replace(',', '.');
                        bool ok = entry.IsIntegerRange
                            ? int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv) &&
                              (!entry.RangeMin.HasValue || iv >= entry.RangeMin.Value) &&
                              (!entry.RangeMax.HasValue || iv <= entry.RangeMax.Value)
                            : double.TryParse(norm, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) &&
                              (!entry.RangeMin.HasValue || dv >= entry.RangeMin.Value) &&
                              (!entry.RangeMax.HasValue || dv <= entry.RangeMax.Value);

                        if (ok)
                        {
                            tb.BorderBrush = defaultBorder;
                            tb.ToolTip = entry.RangeMin.HasValue && entry.RangeMax.HasValue
                                ? $"Диапазон: {entry.RangeMin.Value}..{entry.RangeMax.Value}"
                                : null;
                            if (commitOrRevert && !string.Equals(entry.Value, raw, StringComparison.Ordinal))
                                entry.Value = raw;
                        }
                        else
                        {
                            tb.BorderBrush = ErrorBorderBrush;
                            tb.ToolTip = entry.RangeMin.HasValue && entry.RangeMax.HasValue
                                ? $"Введите {(entry.IsIntegerRange ? "целое" : "")} число от {entry.RangeMin.Value} до {entry.RangeMax.Value}"
                                : $"Введите корректное {(entry.IsIntegerRange ? "целое " : "")}число";
                            if (commitOrRevert)
                            {
                                updatingFromEntry = true;
                                tb.Text = entry.Value;
                                updatingFromEntry = false;
                                tb.BorderBrush = defaultBorder;
                            }
                        }
                    }
                    tb.PreviewTextInput += (_, e) =>
                    {
                        foreach (char ch in e.Text)
                        {
                            bool valid = char.IsDigit(ch) || ch == '-' || (!entry.IsIntegerRange && (ch == '.' || ch == ','));
                            if (!valid) { e.Handled = true; return; }
                        }
                    };
                    tb.TextChanged += (_, _) => { if (!updatingFromEntry) ValidateRangeText(false); };
                    tb.LostFocus += (_, _) => ValidateRangeText(true);
                    entry.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(BepInExConfigEntry.Value) && !string.Equals(tb.Text, entry.Value, StringComparison.Ordinal))
                        {
                            updatingFromEntry = true;
                            tb.Text = entry.Value;
                            tb.BorderBrush = defaultBorder;
                            updatingFromEntry = false;
                        }
                    };
                    Grid.SetColumn(tb, 2);
                    grid.Children.Add(tb);
                    return grid;
                }

                case ConfigEditorKind.Number:
                {
                    var defaultBorder = (Brush)Application.Current.FindResource("BorderControlBrush");
                    var tb = new TextBox
                    {
                        FontFamily = monoFont,
                        FontSize = 11.5,
                        Height = 30,
                        Padding = new Thickness(8, 3, 8, 3),
                        Text = entry.Value
                    };
                    bool updatingFromEntry = false;
                    void ValidateNum(bool revertOnFail)
                    {
                        string raw = (tb.Text ?? "").Trim();
                        string norm = raw.Replace(',', '.');
                        bool ok = entry.IsIntegerRange
                            ? long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                            : double.TryParse(norm, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
                        if (ok)
                        {
                            tb.BorderBrush = defaultBorder;
                            tb.ToolTip = null;
                            if (!string.Equals(entry.Value, raw, StringComparison.Ordinal))
                                entry.Value = raw;
                        }
                        else
                        {
                            tb.BorderBrush = ErrorBorderBrush;
                            tb.ToolTip = entry.IsIntegerRange ? "Введите целое число" : "Введите корректное число";
                            if (revertOnFail)
                            {
                                updatingFromEntry = true;
                                tb.Text = entry.Value;
                                updatingFromEntry = false;
                                tb.BorderBrush = defaultBorder;
                            }
                        }
                    }
                    tb.PreviewTextInput += (_, e) =>
                    {
                        foreach (char ch in e.Text)
                        {
                            bool valid = char.IsDigit(ch) || ch == '-' || (!entry.IsIntegerRange && (ch == '.' || ch == ','));
                            if (!valid) { e.Handled = true; return; }
                        }
                    };
                    tb.TextChanged += (_, _) => { if (!updatingFromEntry) ValidateNum(false); };
                    tb.LostFocus += (_, _) => ValidateNum(true);
                    entry.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(BepInExConfigEntry.Value) && !string.Equals(tb.Text, entry.Value, StringComparison.Ordinal))
                        {
                            updatingFromEntry = true;
                            tb.Text = entry.Value;
                            tb.BorderBrush = defaultBorder;
                            updatingFromEntry = false;
                        }
                    };
                    return tb;
                }

                default:
                {
                    var tb = new TextBox
                    {
                        FontFamily = monoFont,
                        FontSize = 11.5,
                        Height = 30,
                        Padding = new Thickness(8, 3, 8, 3)
                    };
                    tb.SetBinding(TextBox.TextProperty, new Binding(nameof(BepInExConfigEntry.Value))
                    {
                        Source = entry,
                        Mode = BindingMode.TwoWay,
                        UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
                    });
                    return tb;
                }
            }
        }

        private List<BepInExConfigEntry> GetCurrentRecommendedEntries()
        {
            if (_selectedFile == null) return new List<BepInExConfigEntry>();
            if (_selectedFile.IsPinnedSummaryVirtual)
            {
                return _gameFiles
                    .SelectMany(f => f.Sections)
                    .SelectMany(s => s.Entries)
                    .Where(e => e.IsPinned && e.HasRecommendation)
                    .ToList();
            }
            return _selectedFile.Sections
                .SelectMany(s => s.Entries)
                .Where(e => e.HasRecommendation)
                .ToList();
        }

        private void BtnApplyRecommended_Click(object sender, RoutedEventArgs e)
        {
            var targets = GetCurrentRecommendedEntries();
            int changed = 0;
            foreach (var entry in targets)
            {
                if (!string.IsNullOrWhiteSpace(entry.RecommendedValue) && !entry.MatchesRecommended)
                {
                    entry.Value = entry.RecommendedValue;
                    changed++;
                }
            }

            if (changed > 0)
            {
                TxtStatusHint.Text = $"Применено рекомендаций: {changed}. Нажмите \"Сохранить изменения\" для записи на диск.";
                TxtStatusHint.Foreground = (Brush)FindResource("AccentGoldHoverBrush");
            }
            else
            {
                TxtStatusHint.Text = "Все рекомендуемые значения на этом экране уже применены.";
                TxtStatusHint.Foreground = (Brush)FindResource("MetricOkBrush");
            }
        }

        private void BtnApplyAllRecommended_Click(object sender, RoutedEventArgs e)
        {
            var pending = new List<(BepInExConfigFile File, BepInExConfigEntry Entry)>();
            foreach (var f in _gameFiles)
            {
                foreach (var s in f.Sections)
                {
                    foreach (var entry in s.Entries)
                    {
                        if (entry.HasRecommendation && !entry.MatchesRecommended)
                            pending.Add((f, entry));
                    }
                }
            }

            if (pending.Count == 0)
            {
                TxtStatusHint.Text = "Все рекомендуемые параметры баланса по сборке уже применены.";
                TxtStatusHint.Foreground = (Brush)FindResource("MetricOkBrush");
                return;
            }

            int affectedFiles = pending.Select(x => x.File).Distinct().Count();
            var dlg = new ConfirmDialog(
                "Применить рекомендуемый баланс",
                $"Будет обновлено параметров: {pending.Count} (в файлах: {affectedFiles}) под честную около-ваниллу для коопа на 5 игроков. После этого нажмите \"Сохранить изменения\" для записи на диск.",
                "Применить баланс",
                isDanger: false,
                cancelText: "Отмена")
            { Owner = this };

            if (dlg.ShowDialog() != true || dlg.Choice != ConfirmChoice.Primary)
                return;

            foreach (var (_, entry) in pending)
            {
                if (!string.IsNullOrWhiteSpace(entry.RecommendedValue))
                    entry.Value = entry.RecommendedValue;
            }

            TxtStatusHint.Text = $"Применено рекомендаций по сборке: {pending.Count} (файлов: {affectedFiles}). Нажмите \"Сохранить изменения\".";
            TxtStatusHint.Foreground = (Brush)FindResource("AccentGoldHoverBrush");
        }

        private void UpdateDirtyUi()
        {
            int dirtyFiles = _allLoadedFiles.Count(f => f.HasUnsavedChanges);
            BtnSaveChanges.IsEnabled = dirtyFiles > 0;
            TxtStatusHint.Text = dirtyFiles > 0
                ? $"Несохранённых файлов: {dirtyFiles}. Нажмите \"Сохранить изменения\"."
                : "Изменения вступят в силу после перезапуска сервера";
            TxtStatusHint.Foreground = dirtyFiles > 0
                ? (Brush)FindResource("AccentGoldHoverBrush")
                : (Brush)FindResource("TextSecondaryBrush");
        }

        private void BtnSaveChanges_Click(object sender, RoutedEventArgs e)
        {
            int savedCount = 0;
            try
            {
                foreach (var f in _allLoadedFiles.Where(x => x.HasUnsavedChanges))
                {
                    BepInExConfigParser.SaveFile(f);
                    savedCount++;
                }
                AnySaved = AnySaved || savedCount > 0;
                UpdateDirtyUi();
                TxtStatusHint.Text = $"Сохранено файлов: {savedCount}. Изменения применятся при следующем старте сервера.";
                TxtStatusHint.Foreground = (Brush)FindResource("MetricOkBrush");
            }
            catch (Exception ex)
            {
                TxtStatusHint.Text = "Ошибка сохранения: " + ex.Message;
                TxtStatusHint.Foreground = (Brush)FindResource("MetricCritBrush");
            }
        }

        private void BtnOpenConfigFolder_Click(object sender, RoutedEventArgs e)
        {
            if (Directory.Exists(_configDir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_configDir}\"") { UseShellExecute = true });
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

        private void ModConfigEditorWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_forceClose) return;
            if (_allLoadedFiles.Any(f => f.HasUnsavedChanges))
            {
                var dlg = new ConfirmDialog(
                    "Несохранённые изменения",
                    "В файлах конфигурации модов есть несохранённые изменения. Закрыть редактор без сохранения?",
                    "Закрыть без сохранения",
                    isDanger: true,
                    cancelText: "Вернуться")
                { Owner = this };
                if (dlg.ShowDialog() != true || dlg.Choice != ConfirmChoice.Primary)
                {
                    e.Cancel = true;
                }
            }
        }

        public void SelectPinnedOverviewForSelfTest()
        {
            if (_pinnedSummaryItem.VirtualPinnedCount > 0)
            {
                LstConfigFiles.SelectedItem = _pinnedSummaryItem;
                UpdateLayout();
            }
        }

        public void SelectModForSelfTest(string fileNamePart)
        {
            var match = _allLoadedFiles.FirstOrDefault(f => f.FileName.Contains(fileNamePart, StringComparison.OrdinalIgnoreCase));
            if (match != null)
            {
                if (BepInExConfigParser.IsSystemConfigFile(match.FileName, _hiddenFiles) && !_showSystemConfigs)
                {
                    _showSystemConfigs = true;
                    ChkShowSystemConfigs.IsChecked = true;
                }
                LstConfigFiles.SelectedItem = match;
                UpdateLayout();
            }
        }

        public bool RenderPreviewToPng(string outputPath)
        {
            try
            {
                UpdateLayout();
                var dpi = VisualTreeHelper.GetDpi(this);
                int w = Math.Max(1, (int)Math.Round(ActualWidth * dpi.DpiScaleX));
                int h = Math.Max(1, (int)Math.Round(ActualHeight * dpi.DpiScaleY));
                var rtb = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                rtb.Render(RootBorder);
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

        public void ForceCloseForSelfTest()
        {
            _forceClose = true;
            Close();
        }

        private sealed class EnumChoiceItem
        {
            public string RawValue { get; }
            public string LabelRu { get; }
            public EnumChoiceItem(string rawValue, string labelRu)
            {
                RawValue = rawValue;
                LabelRu = labelRu;
            }
            public override string ToString() => LabelRu;
        }

        private sealed class BoolLabelConverter : IValueConverter
        {
            public static readonly BoolLabelConverter Instance = new();
            public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
                value is true ? "Включено" : "Выключено";
            public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
                Binding.DoNothing;
        }

        private sealed class SidebarSubtitleConverter : IMultiValueConverter
        {
            public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
            {
                if (values.Length < 3) return "";
                bool isPinnedSummary = values[0] is true;
                int totalEntries = values[1] is int c ? c : 0;
                string fileName = values[2] as string ?? "";

                if (isPinnedSummary)
                    return "Ключевые параметры всех модов";
                string countText = FormatParamCount(totalEntries);
                if (BepInExConfigParser.IsSystemConfigFile(fileName, _activeHiddenFiles))
                    return $"Системный - {countText}";
                return countText;
            }

            private static string FormatParamCount(int count)
            {
                int abs = Math.Abs(count) % 100;
                int mod10 = abs % 10;
                string word = (abs is >= 11 and <= 14) ? "параметров"
                    : mod10 == 1 ? "параметр"
                    : (mod10 is >= 2 and <= 4) ? "параметра"
                    : "параметров";
                return $"{count} {word}";
            }

            public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
                throw new NotSupportedException();
        }
    }
}
