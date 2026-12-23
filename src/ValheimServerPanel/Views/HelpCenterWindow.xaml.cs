using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ValheimServerPanel.Services;

namespace ValheimServerPanel.Views
{
    public partial class HelpCenterWindow : Window
    {
        private readonly string _toolsRoot;
        private readonly string _serverName;
        private readonly string _serverAddress;
        private readonly Action<string>? _sendCommandCallback;
        private readonly Action? _requestStartTourCallback;

        private HelpKnowledgeRoot _knowledge = new();
        private List<CuratedModItem> _catalogMods = new();
        private bool _catalogFileExists;
        private bool _suppressCatalogFilterEvent;
        private string _activeSectionTag = "quickstart";
        private string _knowledgeSourceNote = "";

        public HelpCenterWindow(
            string toolsRoot,
            string? serverName = null,
            string? serverAddress = null,
            Action<string>? sendCommandCallback = null,
            Action? requestStartTourCallback = null,
            string initialSection = "quickstart")
        {
            InitializeComponent();
            _toolsRoot = string.IsNullOrWhiteSpace(toolsRoot) ? AppContext.BaseDirectory : toolsRoot;
            _serverName = string.IsNullOrWhiteSpace(serverName) ? "Valheim Server" : serverName;
            _serverAddress = string.IsNullOrWhiteSpace(serverAddress) ? "IP_ZEROTIER:2456" : serverAddress;
            _sendCommandCallback = sendCommandCallback;
            _requestStartTourCallback = requestStartTourCallback;

            SourceInitialized += (_, _) => NativeInterop.ApplyObsidianWindowChrome(this, applyRoundedCorners: true);

            LoadKnowledgeFile();
            LoadCuratedModsCatalog();
            TxtKnowledgeStatus.Text = _knowledgeSourceNote;

            SelectInitialSection(initialSection);
        }

        public int CatalogModsCount => _catalogMods.Count;

        public void SelectSectionForSelfTest(string tag) => SelectInitialSection(tag);

        private void SelectInitialSection(string tag)
        {
            switch (tag)
            {
                case "friends":
                    NavFriends.IsChecked = true;
                    break;
                case "commands":
                    NavCommands.IsChecked = true;
                    break;
                case "mods_cfg":
                    NavModsCfg.IsChecked = true;
                    break;
                case "faq":
                    NavFaq.IsChecked = true;
                    break;
                case "catalog":
                    NavCatalog.IsChecked = true;
                    break;
                default:
                    NavQuickstart.IsChecked = true;
                    break;
            }
            _activeSectionTag = string.IsNullOrWhiteSpace(tag) ? "quickstart" : tag;
            RenderCurrentView();
        }

        private void LoadKnowledgeFile()
        {
            string[] candidates =
            {
                Path.Combine(_toolsRoot, "help_knowledge_ru.json"),
                Path.Combine(AppContext.BaseDirectory, "help_knowledge_ru.json")
            };

            foreach (string path in candidates)
            {
                if (!File.Exists(path)) continue;
                try
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    var parsed = JsonSerializer.Deserialize<HelpKnowledgeRoot>(json, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                    if (parsed != null && parsed.Sections.Count > 0)
                    {
                        _knowledge = parsed;
                        _knowledgeSourceNote = $"База знаний v{parsed.Version} загружена ({parsed.Sections.Count} разделов).";
                        return;
                    }
                }
                catch
                {
                    // Переходим к встроенному запасному варианту.
                }
            }

            _knowledge = BuildFallbackKnowledge();
            _knowledgeSourceNote = "Используется встроенная базовая справка.";
        }

        private void LoadCuratedModsCatalog()
        {
            _catalogMods = new List<CuratedModItem>();
            _catalogFileExists = false;

            string[] candidates =
            {
                Path.Combine(_toolsRoot, "data", "curated_mods_catalog_ru.json"),
                Path.Combine(AppContext.BaseDirectory, "data", "curated_mods_catalog_ru.json")
            };

            string? foundPath = candidates.FirstOrDefault(File.Exists);
            if (string.IsNullOrEmpty(foundPath))
            {
                PopulateCatalogFilterDropdowns();
                return;
            }

            _catalogFileExists = true;
            try
            {
                string json = File.ReadAllText(foundPath, Encoding.UTF8);
                using var doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;

                JsonElement listEl = default;
                bool hasList = false;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    listEl = root;
                    hasList = true;
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    foreach (string key in new[] { "mods", "items", "catalog", "entries" })
                    {
                        if (root.TryGetProperty(key, out JsonElement candidate) && candidate.ValueKind == JsonValueKind.Array)
                        {
                            listEl = candidate;
                            hasList = true;
                            break;
                        }
                    }

                    // Поддержка формата categories -> mods/items
                    if (!hasList && root.TryGetProperty("categories", out JsonElement cats) && cats.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var cat in cats.EnumerateArray())
                        {
                            string catName = ReadString(cat, "title", "name", "label", "id");
                            foreach (string innerKey in new[] { "mods", "items", "entries" })
                            {
                                if (cat.TryGetProperty(innerKey, out JsonElement innerArr) && innerArr.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var modEl in innerArr.EnumerateArray())
                                    {
                                        var item = ParseModElement(modEl, catName);
                                        if (!string.IsNullOrWhiteSpace(item.Name))
                                            _catalogMods.Add(item);
                                    }
                                }
                            }
                        }
                    }
                }

                if (hasList)
                {
                    foreach (var el in listEl.EnumerateArray())
                    {
                        var item = ParseModElement(el, "");
                        if (!string.IsNullOrWhiteSpace(item.Name))
                            _catalogMods.Add(item);
                    }
                }
            }
            catch
            {
                _catalogMods.Clear();
            }

            PopulateCatalogFilterDropdowns();
        }

        private static CuratedModItem ParseModElement(JsonElement el, string fallbackCategory)
        {
            if (el.ValueKind != JsonValueKind.Object)
                return new CuratedModItem();

            string name = ReadString(el, "displayName", "name", "title", "packageName", "packageId", "fullName");
            string author = ReadString(el, "author", "owner");
            string category = ReadString(el, "categoryRu", "category", "section", "group");
            if (string.IsNullOrWhiteSpace(category)) category = string.IsNullOrWhiteSpace(fallbackCategory) ? "Общее" : fallbackCategory;

            string impact = ReadString(el, "impactLabelRu", "impact", "changeLevel", "level", "tier");
            if (string.IsNullOrWhiteSpace(impact) && el.TryGetProperty("impactLevel", out JsonElement impNum) && impNum.ValueKind == JsonValueKind.Number)
            {
                impact = $"Уровень {impNum.GetInt32()}";
            }

            string scope = ReadString(el, "sideRu", "scope", "side", "installSide", "target");
            string desc = ReadString(el, "descriptionRu", "summaryRu", "description", "summary", "notes");
            string compat = ReadString(el, "compatibilityNoteRu");
            if (!string.IsNullOrWhiteSpace(compat))
            {
                desc = string.IsNullOrWhiteSpace(desc) ? $"Совместимость: {compat}" : $"{desc}\nСовместимость: {compat}";
            }
            string url = ReadString(el, "thunderstoreUrl", "hexiumUrl", "url", "pageUrl", "link");

            var tags = new List<string>();
            if (el.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tagsEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String)
                    {
                        string tv = t.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(tv)) tags.Add(tv);
                    }
                }
            }
            if (el.TryGetProperty("isTopPick", out JsonElement topEl) && topEl.ValueKind == JsonValueKind.True)
            {
                tags.Add("ТОП-25");
            }
            string platform = ReadString(el, "platform");
            if (!string.IsNullOrWhiteSpace(platform)) tags.Add(platform);
            string version = ReadString(el, "version");
            if (!string.IsNullOrWhiteSpace(version)) tags.Add("v" + version.TrimStart('v', 'V'));
            if (el.TryGetProperty("existingWorldSafe", out JsonElement safeEl) && (safeEl.ValueKind == JsonValueKind.True || safeEl.ValueKind == JsonValueKind.False))
            {
                tags.Add(safeEl.GetBoolean() ? "Безопасен для текущего мира" : "Только новый мир");
            }
            string ruSupport = ReadString(el, "russianSupportRu");
            if (!string.IsNullOrWhiteSpace(ruSupport)) tags.Add(ruSupport);

            return new CuratedModItem
            {
                Name = CleanDashes(name),
                Author = CleanDashes(author),
                Category = CleanDashes(category),
                Impact = CleanDashes(impact),
                Scope = CleanDashes(scope),
                Description = CleanDashes(desc),
                Url = url.Trim(),
                Tags = tags
            };
        }

        private static string ReadString(JsonElement el, params string[] keys)
        {
            foreach (string key in keys)
            {
                if (el.TryGetProperty(key, out JsonElement prop))
                {
                    if (prop.ValueKind == JsonValueKind.String)
                    {
                        string val = prop.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(val)) return val;
                    }
                }
                else
                {
                    foreach (var p in el.EnumerateObject())
                    {
                        if (string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase) &&
                            p.Value.ValueKind == JsonValueKind.String)
                        {
                            string val = p.Value.GetString() ?? "";
                            if (!string.IsNullOrWhiteSpace(val)) return val;
                        }
                    }
                }
            }
            return "";
        }

        private void PopulateCatalogFilterDropdowns()
        {
            _suppressCatalogFilterEvent = true;
            try
            {
                string prevCat = CmbCatalogCategory.SelectedItem as string ?? "Все разделы";
                string prevImp = CmbCatalogImpact.SelectedItem as string ?? "Любой уровень";

                CmbCatalogCategory.Items.Clear();
                CmbCatalogCategory.Items.Add("Все разделы");
                foreach (string c in _catalogMods.Select(m => m.Category).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s))
                    CmbCatalogCategory.Items.Add(c);
                CmbCatalogCategory.SelectedItem = CmbCatalogCategory.Items.Contains(prevCat) ? prevCat : "Все разделы";

                CmbCatalogImpact.Items.Clear();
                CmbCatalogImpact.Items.Add("Любой уровень");
                foreach (string imp in _catalogMods.Select(m => m.Impact).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s))
                    CmbCatalogImpact.Items.Add(imp);
                CmbCatalogImpact.SelectedItem = CmbCatalogImpact.Items.Contains(prevImp) ? prevImp : "Любой уровень";
            }
            finally
            {
                _suppressCatalogFilterEvent = false;
            }
        }

        private void RenderCurrentView()
        {
            string query = TxtSearch.Text.Trim();
            TxtSearchPlaceholder.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;

            PanelContent.Children.Clear();
            PanelCommandFilters.Visibility = Visibility.Collapsed;
            PanelCatalogFilters.Visibility = Visibility.Collapsed;
            BtnCopyFriendMemo.Visibility = Visibility.Collapsed;

            // Глобальный поиск по всем разделам, командам и модам
            if (!string.IsNullOrEmpty(query) && _activeSectionTag != "catalog" && _activeSectionTag != "commands")
            {
                RenderGlobalSearchResults(query);
                return;
            }

            if (_activeSectionTag == "catalog")
            {
                TxtSectionTitle.Text = "Каталог рекомендованных модов";
                TxtSectionSubtitle.Text = "Проверенные моды с фильтром по разделам и уровнем изменений.";
                PanelCatalogFilters.Visibility = Visibility.Visible;
                RenderCatalogView(query);
                return;
            }

            var section = _knowledge.Sections.FirstOrDefault(s => string.Equals(s.Id, _activeSectionTag, StringComparison.OrdinalIgnoreCase))
                          ?? _knowledge.Sections.FirstOrDefault();
            if (section == null) return;

            TxtSectionTitle.Text = CleanDashes(section.Title);
            TxtSectionSubtitle.Text = CleanDashes(section.Subtitle);

            if (string.Equals(section.Id, "friends", StringComparison.OrdinalIgnoreCase))
                BtnCopyFriendMemo.Visibility = Visibility.Visible;

            if (string.Equals(section.Id, "commands", StringComparison.OrdinalIgnoreCase))
            {
                PanelCommandFilters.Visibility = Visibility.Visible;
                foreach (var item in section.Items)
                    PanelContent.Children.Add(CreateArticleCard(item.Tag, item.Title, item.Body));
                RenderCommandsTable(section.Commands, query);
                return;
            }

            foreach (var item in section.Items)
                PanelContent.Children.Add(CreateArticleCard(item.Tag, item.Title, item.Body));
        }

        private void RenderGlobalSearchResults(string query)
        {
            TxtSectionTitle.Text = $"Поиск: \"{query}\"";
            int matches = 0;

            foreach (var section in _knowledge.Sections)
            {
                foreach (var item in section.Items)
                {
                    if (ContainsIgnoreCase(item.Title, query) || ContainsIgnoreCase(item.Body, query) || ContainsIgnoreCase(item.Tag, query))
                    {
                        PanelContent.Children.Add(CreateArticleCard($"{section.Title} / {item.Tag}", item.Title, item.Body));
                        matches++;
                    }
                }

                if (section.Commands.Count > 0)
                {
                    var foundCmds = section.Commands.Where(c =>
                        ContainsIgnoreCase(c.Command, query) ||
                        ContainsIgnoreCase(c.Description, query) ||
                        ContainsIgnoreCase(c.Example, query)).ToList();
                    if (foundCmds.Count > 0)
                    {
                        RenderCommandsTable(foundCmds, "");
                        matches += foundCmds.Count;
                    }
                }
            }

            var foundMods = _catalogMods.Where(m =>
                ContainsIgnoreCase(m.Name, query) ||
                ContainsIgnoreCase(m.Description, query) ||
                ContainsIgnoreCase(m.Category, query)).ToList();
            if (foundMods.Count > 0)
            {
                foreach (var m in foundMods)
                    PanelContent.Children.Add(CreateModCard(m));
                matches += foundMods.Count;
            }

            TxtSectionSubtitle.Text = matches > 0
                ? $"Найдено совпадений: {matches}"
                : "По этому запросу ничего не найдено. Попробуйте другое ключевое слово.";
        }

        private void RenderCommandsTable(List<HelpCommandItem> commands, string query)
        {
            string scopeFilter = RbCmdServer.IsChecked == true ? "server"
                : RbCmdAdmin.IsChecked == true ? "admin"
                : "all";

            var filtered = commands.Where(c =>
            {
                if (scopeFilter != "all" && !string.Equals(c.Scope, scopeFilter, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!string.IsNullOrEmpty(query))
                {
                    return ContainsIgnoreCase(c.Command, query) ||
                           ContainsIgnoreCase(c.Description, query) ||
                           ContainsIgnoreCase(c.Example, query) ||
                           ContainsIgnoreCase(c.ScopeLabel, query);
                }
                return true;
            }).ToList();

            if (filtered.Count == 0)
            {
                PanelContent.Children.Add(CreateInfoPlaceholder("Команды не найдены", "Сбросьте фильтр или измените поисковый запрос."));
                return;
            }

            Brush bgSurface = TryRes("BgSurfaceBrush", Color.FromRgb(0x12, 0x16, 0x1E));
            Brush borderPrimary = TryRes("BorderPrimaryBrush", Color.FromRgb(0x1F, 0x24, 0x2D));
            Brush gold = TryRes("AccentGoldBrush", Color.FromRgb(0xC9, 0x9A, 0x49));
            Brush emerald = TryRes("MetricOkBrush", Color.FromRgb(0x34, 0xD3, 0x99));
            Brush textPrimary = TryRes("TextPrimaryBrush", Color.FromRgb(0xF3, 0xF4, 0xF6));
            Brush textSecondary = TryRes("TextSecondaryBrush", Color.FromRgb(0x8B, 0x94, 0xA5));
            FontFamily mono = Application.Current?.TryFindResource("MonoFontFamily") as FontFamily ?? new FontFamily("Consolas");

            foreach (var cmd in filtered)
            {
                bool isServer = string.Equals(cmd.Scope, "server", StringComparison.OrdinalIgnoreCase);

                var card = new Border
                {
                    Background = bgSurface,
                    BorderBrush = borderPrimary,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(14, 10, 12, 10),
                    Margin = new Thickness(0, 0, 0, 8)
                };

                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(175) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(new TextBlock
                {
                    Text = CleanDashes(cmd.Command),
                    FontFamily = mono,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = gold
                });
                left.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(cmd.ScopeLabel) ? (isServer ? "Серверная консоль" : "Админ F5") : CleanDashes(cmd.ScopeLabel),
                    FontSize = 10.5,
                    Foreground = isServer ? emerald : textSecondary,
                    Margin = new Thickness(0, 2, 0, 0)
                });
                Grid.SetColumn(left, 0);
                grid.Children.Add(left);

                var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 12, 0) };
                middle.Children.Add(new TextBlock
                {
                    Text = CleanDashes(cmd.Description),
                    FontSize = 12.4,
                    Foreground = textPrimary,
                    TextWrapping = TextWrapping.Wrap
                });
                if (!string.IsNullOrWhiteSpace(cmd.Example) && !string.Equals(cmd.Example, cmd.Command, StringComparison.OrdinalIgnoreCase))
                {
                    middle.Children.Add(new TextBlock
                    {
                        Text = $"Пример: {CleanDashes(cmd.Example)}",
                        FontFamily = mono,
                        FontSize = 11,
                        Foreground = textSecondary,
                        Margin = new Thickness(0, 3, 0, 0)
                    });
                }
                Grid.SetColumn(middle, 1);
                grid.Children.Add(middle);

                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                string copyValue = string.IsNullOrWhiteSpace(cmd.Example) ? cmd.Command : cmd.Example;

                var btnCopy = new Button
                {
                    Content = "Копировать",
                    Padding = new Thickness(9, 4, 9, 4),
                    FontSize = 11
                };
                if (Application.Current?.TryFindResource("TableActionButton") is Style tblStyle)
                    btnCopy.Style = tblStyle;
                btnCopy.Click += (_, _) => CopyWithFeedback(btnCopy, copyValue, "Копировать");
                actions.Children.Add(btnCopy);

                if (isServer && _sendCommandCallback != null)
                {
                    var btnSend = new Button
                    {
                        Content = "В консоль",
                        Margin = new Thickness(6, 0, 0, 0),
                        Padding = new Thickness(9, 4, 9, 4),
                        FontSize = 11
                    };
                    if (Application.Current?.TryFindResource("TableActionButton") is Style tblStyle2)
                        btnSend.Style = tblStyle2;
                    btnSend.Click += (_, _) => _sendCommandCallback(cmd.Command);
                    actions.Children.Add(btnSend);
                }

                Grid.SetColumn(actions, 2);
                grid.Children.Add(actions);

                card.Child = grid;
                PanelContent.Children.Add(card);
            }
        }

        private void RenderCatalogView(string query)
        {
            if (!_catalogFileExists)
            {
                TxtCatalogCount.Text = "Файл не найден";
                PanelContent.Children.Add(CreateInfoPlaceholder(
                    "Каталог рекомендованных модов пока формируется",
                    "Каталог рекомендованных модов ещё не загружен. Как только данные появятся, нажмите \"Обновить каталог\" - здесь отобразится удобный список с поиском, фильтрами и ссылками на источники."));
                return;
            }

            if (_catalogMods.Count == 0)
            {
                TxtCatalogCount.Text = "0 записей";
                PanelContent.Children.Add(CreateInfoPlaceholder(
                    "Каталог пуст",
                    "Каталог рекомендованных модов пока не содержит записей."));
                return;
            }

            string selectedCategory = CmbCatalogCategory.SelectedItem as string ?? "Все разделы";
            string selectedImpact = CmbCatalogImpact.SelectedItem as string ?? "Любой уровень";

            var filtered = _catalogMods.Where(m =>
            {
                if (selectedCategory != "Все разделы" && !string.Equals(m.Category, selectedCategory, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (selectedImpact != "Любой уровень" && !string.Equals(m.Impact, selectedImpact, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!string.IsNullOrEmpty(query))
                {
                    return ContainsIgnoreCase(m.Name, query) ||
                           ContainsIgnoreCase(m.Author, query) ||
                           ContainsIgnoreCase(m.Description, query) ||
                           ContainsIgnoreCase(m.Category, query) ||
                           m.Tags.Any(t => ContainsIgnoreCase(t, query));
                }
                return true;
            }).ToList();

            TxtCatalogCount.Text = $"Показано: {filtered.Count} из {_catalogMods.Count}";
            if (filtered.Count == 0)
            {
                PanelContent.Children.Add(CreateInfoPlaceholder("Нет модов по выбранному фильтру", "Сбросьте поиск или выберите \"Все разделы\"."));
                return;
            }

            foreach (var mod in filtered)
                PanelContent.Children.Add(CreateModCard(mod));
        }

        private Border CreateArticleCard(string tag, string title, string body)
        {
            var card = new Border
            {
                Background = TryRes("BgSurfaceBrush", Color.FromRgb(0x12, 0x16, 0x1E)),
                BorderBrush = TryRes("BorderPrimaryBrush", Color.FromRgb(0x1F, 0x24, 0x2D)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(17, 14, 17, 14),
                Margin = new Thickness(0, 0, 0, 10)
            };

            var stack = new StackPanel();
            if (!string.IsNullOrWhiteSpace(tag))
            {
                stack.Children.Add(new Border
                {
                    Background = TryRes("AccentGoldSoftBgBrush", Color.FromArgb(0x1F, 0xC9, 0x9A, 0x49)),
                    BorderBrush = TryRes("AccentGoldSoftBorderBrush", Color.FromArgb(0x66, 0xC9, 0x9A, 0x49)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(7, 2, 7, 2),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 0, 0, 7),
                    Child = new TextBlock
                    {
                        Text = CleanDashes(tag),
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = TryRes("AccentGoldBrush", Color.FromRgb(0xC9, 0x9A, 0x49))
                    }
                });
            }

            stack.Children.Add(new TextBlock
            {
                Text = CleanDashes(title),
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = TryRes("TextPrimaryBrush", Color.FromRgb(0xF3, 0xF4, 0xF6)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 5)
            });

            stack.Children.Add(new TextBlock
            {
                Text = CleanDashes(body),
                FontSize = 12.6,
                Foreground = TryRes("TextSecondaryBrush", Color.FromRgb(0x8B, 0x94, 0xA5)),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 19.5
            });

            card.Child = stack;
            return card;
        }

        private Border CreateModCard(CuratedModItem mod)
        {
            var card = new Border
            {
                Background = TryRes("BgSurfaceBrush", Color.FromRgb(0x12, 0x16, 0x1E)),
                BorderBrush = TryRes("BorderPrimaryBrush", Color.FromRgb(0x1F, 0x24, 0x2D)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(16, 13, 14, 13),
                Margin = new Thickness(0, 0, 0, 9)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var stack = new StackPanel();
            var titleRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 5) };
            titleRow.Children.Add(new TextBlock
            {
                Text = mod.Name,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = TryRes("TextPrimaryBrush", Color.FromRgb(0xF3, 0xF4, 0xF6)),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            if (!string.IsNullOrWhiteSpace(mod.Author))
            {
                titleRow.Children.Add(new TextBlock
                {
                    Text = $"от {mod.Author}",
                    FontSize = 11.5,
                    Foreground = TryRes("TextMutedBrush", Color.FromRgb(0x59, 0x62, 0x73)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                });
            }
            if (!string.IsNullOrWhiteSpace(mod.Category))
                titleRow.Children.Add(CreatePill(mod.Category, isGold: true));
            if (!string.IsNullOrWhiteSpace(mod.Impact))
                titleRow.Children.Add(CreatePill(mod.Impact, isGold: false));
            if (!string.IsNullOrWhiteSpace(mod.Scope))
                titleRow.Children.Add(CreatePill(mod.Scope, isGold: false));

            stack.Children.Add(titleRow);

            if (!string.IsNullOrWhiteSpace(mod.Description))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = mod.Description,
                    FontSize = 12.4,
                    Foreground = TryRes("TextSecondaryBrush", Color.FromRgb(0x8B, 0x94, 0xA5)),
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 18.5
                });
            }

            Grid.SetColumn(stack, 0);
            grid.Children.Add(stack);

            if (!string.IsNullOrWhiteSpace(mod.Url) && mod.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                var btnOpen = new Button
                {
                    Content = "Открыть страницу",
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(14, 0, 0, 0),
                    Padding = new Thickness(11, 6, 11, 6),
                    FontSize = 11.5
                };
                if (Application.Current?.TryFindResource("TableActionButton") is Style tblStyle)
                    btnOpen.Style = tblStyle;
                string url = mod.Url;
                btnOpen.Click += (_, _) =>
                {
                    try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); } catch { }
                };
                Grid.SetColumn(btnOpen, 1);
                grid.Children.Add(btnOpen);
            }

            card.Child = grid;
            return card;
        }

        private static Border CreatePill(string text, bool isGold)
        {
            return new Border
            {
                Background = isGold
                    ? TryRes("AccentGoldSoftBgBrush", Color.FromArgb(0x1F, 0xC9, 0x9A, 0x49))
                    : TryRes("BgInputBrush", Color.FromRgb(0x0E, 0x12, 0x19)),
                BorderBrush = isGold
                    ? TryRes("AccentGoldSoftBorderBrush", Color.FromArgb(0x66, 0xC9, 0x9A, 0x49))
                    : TryRes("BorderControlBrush", Color.FromRgb(0x25, 0x2D, 0x3A)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 10.2,
                    Foreground = isGold
                        ? TryRes("AccentGoldBrush", Color.FromRgb(0xC9, 0x9A, 0x49))
                        : TryRes("TextSecondaryBrush", Color.FromRgb(0x8B, 0x94, 0xA5))
                }
            };
        }

        private static Border CreateInfoPlaceholder(string title, string body)
        {
            return new Border
            {
                Background = TryRes("BgSurfaceBrush", Color.FromRgb(0x12, 0x16, 0x1E)),
                BorderBrush = TryRes("BorderControlBrush", Color.FromRgb(0x25, 0x2D, 0x3A)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(24, 22, 24, 22),
                Margin = new Thickness(0, 8, 0, 0),
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock
                        {
                            Text = title,
                            FontSize = 15,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = TryRes("TextPrimaryBrush", Color.FromRgb(0xF3, 0xF4, 0xF6)),
                            Margin = new Thickness(0, 0, 0, 6)
                        },
                        new TextBlock
                        {
                            Text = body,
                            FontSize = 12.6,
                            Foreground = TryRes("TextSecondaryBrush", Color.FromRgb(0x8B, 0x94, 0xA5)),
                            TextWrapping = TextWrapping.Wrap,
                            LineHeight = 19
                        }
                    }
                }
            };
        }

        private void HelpNav_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            if (sender is RadioButton rb)
            {
                _activeSectionTag = rb == NavFriends ? "friends"
                    : rb == NavCommands ? "commands"
                    : rb == NavModsCfg ? "mods_cfg"
                    : rb == NavFaq ? "faq"
                    : rb == NavCatalog ? "catalog"
                    : "quickstart";
                RenderCurrentView();
                ScrollContent.ScrollToTop();
            }
        }

        private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!IsLoaded) return;
            RenderCurrentView();
        }

        private void CmdFilter_Checked(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;
            RenderCurrentView();
        }

        private void CatalogFilter_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || _suppressCatalogFilterEvent) return;
            RenderCurrentView();
        }

        private void BtnReloadCatalog_Click(object sender, RoutedEventArgs e)
        {
            LoadCuratedModsCatalog();
            RenderCurrentView();
        }

        private void BtnCopyFriendMemo_Click(object sender, RoutedEventArgs e)
        {
            string template = string.IsNullOrWhiteSpace(_knowledge.FriendMemoClipboardText)
                ? "Инструкция для входа на наш сервер Valheim ({SERVER_NAME}):\n1. Установите ZeroTier и войдите в нашу сеть.\n2. Установите Gale Mod Manager и импортируйте профиль от хоста.\n3. Запускайте игру ТОЛЬКО через Gale (не напрямую из Steam).\n4. Подключайтесь по адресу: {ADDRESS}"
                : _knowledge.FriendMemoClipboardText;

            string memo = CleanDashes(template
                .Replace("{SERVER_NAME}", _serverName)
                .Replace("{ADDRESS}", _serverAddress));

            CopyWithFeedback(BtnCopyFriendMemo, memo, "Скопировать памятку для друзей (Telegram/Discord)");
        }

        private void BtnStartTour_Click(object sender, RoutedEventArgs e)
        {
            _requestStartTourCallback?.Invoke();
            Close();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void BtnOpenGitHub_Click(object sender, RoutedEventArgs e)
        {
            OpenExternalUrl(AutoUpdateService.GitHubRepoUrl);
        }

        private void BtnOpenSite_Click(object sender, RoutedEventArgs e)
        {
            OpenExternalUrl(AutoUpdateService.GitHubPagesUrl);
        }

        private static void OpenExternalUrl(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch { }
        }

        private static void CopyWithFeedback(Button button, string text, string originalLabel)
        {
            try
            {
                Clipboard.SetText(text);
                button.Content = "Скопировано!";
                var timer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(1.5)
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

        private static bool ContainsIgnoreCase(string source, string query)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(query)) return false;
            return source.Contains(query, StringComparison.OrdinalIgnoreCase);
        }

        private static string CleanDashes(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace('\u2014', '-').Replace('\u2013', '-');
        }

        private static Brush TryRes(string key, Color fallback)
        {
            if (Application.Current?.TryFindResource(key) is Brush b)
                return b;
            var sb = new SolidColorBrush(fallback);
            sb.Freeze();
            return sb;
        }

        private static HelpKnowledgeRoot BuildFallbackKnowledge()
        {
            return new HelpKnowledgeRoot
            {
                Version = "1.0.0",
                Sections = new List<HelpSectionItem>
                {
                    new()
                    {
                        Id = "quickstart",
                        Title = "Быстрый старт для хоста",
                        Subtitle = "Краткая памятка по запуску сервера.",
                        Items = new List<HelpArticleItem>
                        {
                            new()
                            {
                                Tag = "ШАГ 1",
                                Title = "Проверьте пути и запустите сервер",
                                Body = "Укажите папку Valheim dedicated server и профиль Gale в разделе Настройки, затем нажмите \"Запустить сервер\"."
                            }
                        }
                    }
                }
            };
        }

        private sealed class HelpKnowledgeRoot
        {
            public string Version { get; set; } = "1.0.0";
            public string FriendMemoClipboardText { get; set; } = "";
            public List<HelpSectionItem> Sections { get; set; } = new();
        }

        private sealed class HelpSectionItem
        {
            public string Id { get; set; } = "";
            public string Title { get; set; } = "";
            public string Subtitle { get; set; } = "";
            public List<HelpArticleItem> Items { get; set; } = new();
            public List<HelpCommandItem> Commands { get; set; } = new();
        }

        private sealed class HelpArticleItem
        {
            public string Tag { get; set; } = "";
            public string Title { get; set; } = "";
            public string Body { get; set; } = "";
        }

        private sealed class HelpCommandItem
        {
            public string Command { get; set; } = "";
            public string Scope { get; set; } = "server";
            public string ScopeLabel { get; set; } = "";
            public string Description { get; set; } = "";
            public string Example { get; set; } = "";
        }

        private sealed class CuratedModItem
        {
            public string Name { get; set; } = "";
            public string Author { get; set; } = "";
            public string Category { get; set; } = "";
            public string Impact { get; set; } = "";
            public string Scope { get; set; } = "";
            public string Description { get; set; } = "";
            public string Url { get; set; } = "";
            public List<string> Tags { get; set; } = new();
        }
    }
}
