using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ValheimRuCloudBridge
{
    /// <summary>
    /// Событийные Harmony-патчи для перевода зашитых UI-строк и исправления UX без нагрузки в Update().
    /// Все внешние моды подключаются мягко через reflection без жёстких зависимостей.
    /// </summary>
    internal static class UiPatcher
    {
        private sealed class RegexReplacement
        {
            public readonly Regex Pattern;
            public readonly string Replacement;

            public RegexReplacement(Regex pattern, string replacement)
            {
                Pattern = pattern;
                Replacement = replacement;
            }
        }

        private const string ReplacementsFileName = "ui_replacements_ru.json";
        private static readonly Color ShortageCoralColor = new Color(1f, 0.42f, 0.42f, 1f);
        private static readonly Regex OuterRichTagRegex = new Regex(@"^(<size=[^>]+>)(.*)(</size>)$", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
        private static readonly Regex StripTagsRegex = new Regex(@"<[^>]+>", RegexOptions.Compiled);

        private static readonly string[] ExtraSnapHintFieldNames = new[]
        {
            "CycleSnapsHintInfo",
            "AltPlaceHintInfo",
            "ReverseCyclingDirectionHintInfo",
            "CycleGridPrecisionHintInfo",
            "ToggleSnapModeHintInfo",
            "CurrentSnapModeHintInfo",
            "GridPrecisionHintInfo"
        };

        private static readonly string[] DefaultFuzzyTimesEn = new[]
        {
            "Midnight", "Early Morning", "Before Dawn", "Dawn",
            "Morning", "Late Morning", "Midday", "Early Afternoon",
            "Afternoon", "Evening", "Night", "Late Night"
        };

        private static Dictionary<string, string> _replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        private static List<RegexReplacement> _regexReplacements = new List<RegexReplacement>();
        private static ManualLogSource _log;

        private static bool _corePatchesApplied;
        private static bool _clockPatched;
        private static bool _extraSnapsPatched;
        private static bool _hoverStatsPatched;
        private static bool _aaaTutorialPatched;
        private static bool _aaaMaxCraftPatched;
        private static bool _vneiPatched;
        private static bool _pinnaclePatched;
        private static bool _quickPingPatched;
        private static bool _betterSplitPatched;
        private static bool _zenRedecorateHintsPatched;
        private static bool _boatAnchorPatched;
        private static bool _backpackHintsPatched;
        private static bool _buildCameraHudPatched;
        private static bool _aaaSearchPatched;
        private static bool _vneiSearchPatched;
        private static bool _hoverStatsPiecePatched;
        private static bool _terrainToolsPatched;
        private static bool _xportalPatched;

        // Кэшированные reflection-члены
        private static MethodInfo _clockGetTextMethod;
        private static FieldInfo _clockFuzzyField;
        private static Text _lastClockTextObj;
        private static string _lastClockTextValue;

        private static Type _extraSnapsKeyHintPatchesType;
        private static FieldInfo _extraSnapsHintTextField;
        private static FieldInfo _extraSnapsModeNamesField;
        private static FieldInfo _extraSnapsBoundObjectField;
        private static FieldInfo _extraSnapsPreferredWidthField;

        private static FieldInfo _hoverStatsComfortTmpField;
        private static FieldInfo _hoverStatsComfortGoField;
        private static GameObject _cachedComfortGo;
        private static TMP_Text _cachedComfortTmp;
        private static int _cachedComfortHudId;
        private static int _expandedHoverStatsHudId;
        private static TMP_Text _cachedHoverHealthTmp;
        private static TMP_Text _cachedHoverIntegrityTmp;

        private static FieldInfo _aaaTutorialInstanceField;
        private static FieldInfo _aaaTutorialActiveField;
        private static FieldInfo _aaaTutorialOverlayImageField;
        private static FieldInfo _aaaTutorialTextPanelField;
        private static FieldInfo _aaaMaxCraftTextField;
        private static FieldInfo _aaaSearchInputField;

        private static FieldInfo _vneiInfoNameField;
        private static FieldInfo _vneiInfoInternalNameField;
        private static FieldInfo _vneiInfoModNameField;
        private static FieldInfo _vneiInfoDescriptionField;
        private static FieldInfo _vneiFavoriteField;
        private static FieldInfo _vneiSearchInputField;
        private static int _cleanedVneiUiId;
        private static int _cleanedInvSearchId;

        private static FieldInfo _bcHudPanelField;
        private static FieldInfo _bcHudPanelRectField;
        private static FieldInfo _bcHudTitleField;
        private static FieldInfo _bcHudBodyField;

        private static FieldInfo _xportalCustomNetworksActiveField;
        private static FieldInfo _xportalMainPanelField;
        private static FieldInfo _xportalDestDropdownField;
        private static FieldInfo _xportalPrivateToggleField;
        private static bool _xportalLayoutCompacted;
        private static bool _xportalErrorLogged;
        private static readonly Dictionary<string, Vector2> _xportalOrigPositions = new Dictionary<string, Vector2>(StringComparer.Ordinal);
        private static float _xportalOrigPanelHeight = -1f;

        private static readonly Dictionary<string, string> TerrainToolDescriptionsRu = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "Levels ground based on player position. Use shift + click to level ground based on where you are pointing (this will smooth the terrain).", "Выравнивает землю по высоте игрока. Зажми Shift при нажатии, чтобы выровнять её по точке прицела (так земля сглаживается)." },
            { "Raise grounds up to a maximum of 8 m above it's original height.", "Поднимает землю максимум на 8 м выше исходного уровня." },
            { "Creates a paved path and levels ground based on player position. Use shift + click to level ground based on where you are pointing (this will smooth the terrain).", "Прокладывает мощёную дорогу и выравнивает землю по высоте игрока. Зажми Shift при нажатии, чтобы выровнять её по точке прицела (так земля сглаживается)." },
            { "Cultivates ground and levels ground based on player position. Use shift + click to level ground based on where you are pointing (this will smooth the terrain).", "Вспахивает и выравнивает землю по высоте игрока. Зажми Shift при нажатии, чтобы выровнять её по точке прицела (так земля сглаживается)." },
            { "Replants terrain without affecting ground height.", "Восстанавливает природный покров, не меняя высоту земли." }
        };

        private static int _fixedBuildHintsId;
        private static TMP_Text _copyKeyHintTmp;
        private static TMP_Text _zenMoveKeyTmp;
        private static TMP_Text _zenMoveLabelTmp;
        private static GameObject _zenMoveHintGo;
        private static readonly List<TMP_Text> _snapLabelTmps = new List<TMP_Text>();
        private static FieldInfo _hudHoverNameField;
        private static FieldInfo _hudHoveredPieceField;
        private static int _fixedQuickPingId;
        private static FieldInfo _minimapNameInputField;

        public static void Init(Harmony harmony, ManualLogSource log)
        {
            _log = log;
            if (harmony == null)
            {
                return;
            }

            TryHookCorePatches(harmony, log);
            TryHookModPatches(harmony, log);
            RefreshStaticModTables();
        }

        public static void LoadReplacements(ManualLogSource log)
        {
            _log = log ?? _log;
            Dictionary<string, string> next = BuildDefaultReplacements();

            try
            {
                string path = Path.Combine(Paths.ConfigPath, "ru_overrides", ReplacementsFileName);
                if (File.Exists(path))
                {
                    string content = File.ReadAllText(path, Encoding.UTF8);
                    Dictionary<string, string> fromFile = DictParser.ParseJsonDictionary(content);
                    foreach (KeyValuePair<string, string> kv in fromFile)
                    {
                        next[kv.Key] = kv.Value;
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("UiPatcher load replacements warning: " + ex.Message);
                }
            }

            _replacements = next;
            _regexReplacements = CompileRegexReplacements(next);
            _lastClockTextValue = null;
        }

        private static List<RegexReplacement> CompileRegexReplacements(Dictionary<string, string> source)
        {
            var list = new List<RegexReplacement>();
            foreach (KeyValuePair<string, string> kv in source)
            {
                if (string.IsNullOrEmpty(kv.Key) || !kv.Key.StartsWith("regex:", StringComparison.Ordinal))
                {
                    continue;
                }

                string patternText = kv.Key.Substring(6);
                if (string.IsNullOrEmpty(patternText))
                {
                    continue;
                }

                try
                {
                    var rx = new Regex(patternText, RegexOptions.Compiled | RegexOptions.CultureInvariant);
                    list.Add(new RegexReplacement(rx, kv.Value ?? string.Empty));
                }
                catch (Exception ex)
                {
                    if (_log != null)
                    {
                        _log.LogWarning("Invalid regex replacement '" + patternText + "': " + ex.Message);
                    }
                }
            }

            return list;
        }

        private static Dictionary<string, string> BuildDefaultReplacements()
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "Day", "День" },
                { "Midnight", "Полночь" },
                { "Early Morning", "Раннее утро" },
                { "Before Dawn", "Перед рассветом" },
                { "Dawn", "Рассвет" },
                { "Morning", "Утро" },
                { "Late Morning", "Позднее утро" },
                { "Midday", "Полдень" },
                { "Early Afternoon", "Начало дня" },
                { "Afternoon", "День" },
                { "Evening", "Вечер" },
                { "Night", "Ночь" },
                { "Late Night", "Поздняя ночь" },
                { "Cycle snap point<br>Placing / Target", "Точка стыка<br>Деталь / Цель" },
                { "Disable<br>snapping", "Без<br>привязки" },
                { "Reverse<br>Cycling", "Обратный<br>перебор" },
                { "Cycle<br>Precision", "Шаг<br>сетки" },
                { "Toggle snap mode<br>Manual/Manual+/Grid", "Привязка<br>F6/F7/F11" },
                { "Snap<br>Mode", "Привязка" },
                { "Grid<br>Precision", "Шаг сетки [F8]" },
                { "Auto", "Авто" },
                { "Manual", "Ручная" },
                { "Manual+", "Доп. точки" },
                { "Grid", "Сетка" },
                { "Snap Mode: ", "Привязка: " },
                { "Grid Precision: ", "Шаг сетки: " },
                { "Search...", "Поиск..." },
                { "No snap points on source piece!", "Нет точек стыка у детали!" },
                { "No snap points on target piece!", "Нет точек стыка у цели!" },
                { "Placing Snap Point: ", "Точка детали: " },
                { "Target Snap Point: ", "Точка цели: " },
                { "Copy", "Копия" },
                { "Копировать", "Копия" },
                { "Comfort Level:", "Уют:" },
                { "Comfort Group:", "Группа уюта:" },
                { "ComfortGroup.None", "Нет" },
                { "ComfortGroup.Fire", "Огонь" },
                { "ComfortGroup.Bed", "Кровать" },
                { "ComfortGroup.Banner", "Знамя" },
                { "ComfortGroup.Chair", "Сиденье" },
                { "ComfortGroup.Table", "Стол" },
                { "ComfortGroup.Carpet", "Ковёр" },
                { "ComfortGroup.Display", "Стенд" },
                { "ComfortGroup.Decor", "Декор" },
                { "ComfortGroup.Garland", "Гирлянда" },
                { "ComfortGroup.Lantern", "Фонарь" },
                { "ComfortGroup.Leisure", "Досуг" },
                { "ComfortGroup.HotTub", "Купель" },
                { "ItemType.None", "Нет" },
                { "ItemType.Material", "Материал" },
                { "ItemType.Consumable", "Расходник" },
                { "ItemType.OneHandedWeapon", "Одноручное оружие" },
                { "ItemType.TwoHandedWeapon", "Двуручное оружие" },
                { "ItemType.TwoHandedWeaponLeft", "Двуручное оружие" },
                { "ItemType.Bow", "Лук" },
                { "ItemType.Shield", "Щит" },
                { "ItemType.Helmet", "Шлем" },
                { "ItemType.Chest", "Нагрудник" },
                { "ItemType.Legs", "Поножи" },
                { "ItemType.Hands", "Перчатки" },
                { "ItemType.Shoulder", "Плащ" },
                { "ItemType.Utility", "Аксессуар" },
                { "ItemType.Tool", "Инструмент" },
                { "ItemType.Attach_Atgeir", "Древковое" },
                { "ItemType.Ammo", "Боеприпасы" },
                { "ItemType.AmmoNonEquipable", "Боеприпасы" },
                { "ItemType.Trophy", "Трофей" },
                { "ItemType.Fish", "Рыба" },
                { "ItemType.Torch", "Факел" },
                { "ItemType.Misc", "Разное" },
                { "ItemType.Trinket", "Амулет" },
                { "ItemType.Customization", "Внешность" },
                { "ItemType.56", "Поясной слот" },
                { "MoveHintLabel", "Перенос" },
                { "CameraHintLabel", "Камера" },
                { "GizmoHintLabel", "Наклон" },
                { "GizmoResetHintLabel", "Сброс" },
                { "GizmoHintKey", "Ctrl/Alt+Колесо" },
                { "GizmoResetHintKey", "Shift+V" },
                { "Snap: Auto", "Привязка: Авто" },
                { "Snap: Manual", "Привязка: Ручн" },
                { "Snap: Manual+", "Привязка: Ручн+" },
                { "Snap: Grid", "Привязка: Сетка" },
                { "Min", "Мин" },
                { "Max", "Макс" },
                { "Anchor Boat", "Бросить якорь" },
                { "Raise Anchor", "Поднять якорь" },
                { "Close Backpack", "Закрыть рюкзак" },
                { "Drop Backpack", "Сбросить рюкзак" },
                { "Switch Container", "Сменить сундук" },
                { "No torch to toggle", "Нет факела под прицелом" },
                { "Cannot toggle (not owner)", "Нельзя переключить (чужая постройка)" },
                { "Undo rollback was incomplete. One or more resources could not be returned to inventory.", "Откат разборки неполный: часть ресурсов не поместилась в инвентарь." },
                { "Group name cannot be empty", "Имя группы не может быть пустым" },
                { "Count must be between 1 and 99", "Количество должно быть от 1 до 99" },
                { "No Recipes Pinned", "Нет закреплённых рецептов" },
                { "Gathering List Opened", "Список сбора открыт" },
                { "Gathering List Closed", "Список сбора закрыт" },
                { "At least 2 ungrouped pins are needed to create a group", "Нужно минимум 2 закреплённых рецепта для группы" },
                { "Select pins to group", "Выберите рецепты для группы" },
                { "Select at least 2 pins", "Выберите минимум 2 рецепта" },
                { "Group could not be created", "Не удалось создать группу" },
                { "List Full!", "Список заполнен!" },
                { "Clear-all armed - press again to confirm", "Очистка всех меток: нажмите ещё раз для подтверждения" },
                { "Adventure Backpacks: Game restart required for model changes to take effect.", "Рюкзаки: перезапустите игру для применения модели." },
                { "Adventure Backpacks: Game restart required for texture pack changes to take effect.", "Рюкзаки: перезапустите игру для применения текстур." },
                { "Repaired Pieces: 0", "Починено деталей: 0" },
                { "Repaired Pieces: x1", "Починено деталей: 1" },
                { "regex:^Sneak attack for (\\d+(?:[.,]\\d+)?)X \\(([\\d.,]+)\\) damage!$", "Скрытая атака x$1 ($2 урона)!" },
                { "regex:^Repaired (\\d+) items?\\.$", "Отремонтировано предметов: $1." },
                { "regex:^Snap divisions increased to (\\d+)\\.?$", "Делений вращения: $1" },
                { "regex:^Snap divisions decreased to (\\d+)\\.?$", "Делений вращения: $1" },
                { "regex:^Placing Snap Point: Point (\\d+)$", "Точка детали: №$1" },
                { "regex:^Target Snap Point: Point (\\d+)$", "Точка цели: №$1" },
                { "regex:^Grid Precision: ([\\d.,]+)$", "Шаг сетки: $1" },
                { "regex:^Can not move (.+)$", "Нельзя переместить: $1" },
                { "regex:^The (.+) provides support for anything on it\\.\\s*Are you sure you want to pick it up\\?$", "$1 служит опорой для других деталей. Точно переместить?" },
                { "regex:^(.+) cannot be placed in (.+)$", "$1 нельзя положить в $2" },
                { "regex:^(.+) is blocked via ExcludeLists\\.yml file \\[inventory excludes\\]$", "$1 защищён от разборки списком исключений." },
                { "regex:^Group Created: (.+)$", "Группа создана: $1" },
                { "regex:^Group Disbanded: (.+)$", "Группа распущена: $1" },
                { "regex:^Group '(.+)' already exists$", "Группа '$1' уже существует" },
                { "regex:^Cleared (\\d+) pinned recipes and (\\d+) groups$", "Очищено рецептов: $1, групп: $2" },
                { "regex:^TeleportCreatures: (.+) has an error; default settings are active\\. See LogOutput\\.log\\.$", "TeleportCreatures: ошибка в $1, применены настройки по умолчанию." },
                { "regex:^Repaired Pieces:\\s*(.+)$", "Починено деталей: $1" },
                { "Pinnacle.Name", "Имя" },
                { "Pinnacle.Icon", "Значок" },
                { "Pinnacle.Type", "Тип" },
                { "Pinnacle.Modifier", "Флаги" },
                { "Pinnacle.Checked", "Отмечено" },
                { "Pinnacle.Shared", "Общая" },
                { "Pinnacle.Position", "Координаты" },
                { "Pinnacle.Refresh", "Обновить" },
                { "Pin Name", "Название метки" },
                { "Remember this name", "Запомнить название" },
                { "VNEI", "Рецепты" }
            };
            return d;
        }

        private static string GetRep(string key, string fallback)
        {
            string val;
            if (!string.IsNullOrEmpty(key) && _replacements.TryGetValue(key, out val) && val != null)
            {
                return val;
            }

            return fallback;
        }

        private static void TryHookCorePatches(Harmony harmony, ManualLogSource log)
        {
            if (_corePatchesApplied)
            {
                return;
            }

            try
            {
                // 1) KeyHints: короткое "Копия" + компактные плашки реальных клавиш стройки (Priority.Last)
                MethodInfo khStart = AccessTools.Method(typeof(KeyHints), "Start");
                if (khStart != null)
                {
                    var p = new HarmonyMethod(typeof(UiPatcher), nameof(PostfixKeyHintsStart));
                    p.priority = Priority.Last;
                    harmony.Patch(khStart, postfix: p);
                }

                MethodInfo khUpdate = AccessTools.Method(typeof(KeyHints), "UpdateHints");
                if (khUpdate != null)
                {
                    var p = new HarmonyMethod(typeof(UiPatcher), nameof(PostfixKeyHintsUpdate));
                    p.priority = Priority.Last;
                    harmony.Patch(khUpdate, postfix: p);
                }

                // 1б) Hud.SetupPieceInfo: очистка/скрытие залипающего блока ComfortSelectedInfo на Ремонте и Сундуке
                MethodInfo setupPieceInfo = AccessTools.Method(typeof(Hud), "SetupPieceInfo", new[] { typeof(Piece) });
                if (setupPieceInfo != null)
                {
                    var p = new HarmonyMethod(typeof(UiPatcher), nameof(PostfixHudSetupPieceInfo));
                    p.priority = Priority.Last;
                    harmony.Patch(setupPieceInfo, postfix: p);
                }

                // 2) MessageHud.ShowMessage: перевод зашитых HUD-уведомлений модов
                MethodInfo showMsg = AccessTools.Method(
                    typeof(MessageHud),
                    nameof(MessageHud.ShowMessage),
                    new[] { typeof(MessageHud.MessageType), typeof(string), typeof(int), typeof(Sprite), typeof(bool), typeof(bool) });
                if (showMsg != null)
                {
                    harmony.Patch(showMsg, prefix: new HarmonyMethod(typeof(UiPatcher), nameof(PrefixShowMessage)));
                }

                // 3) ItemDrop.ItemData.GetTooltip: очистка числового "Тип предмета: 56" и "Уровень инструмента: 0"
                MethodInfo getTooltip = AccessTools.Method(
                    typeof(ItemDrop.ItemData),
                    nameof(ItemDrop.ItemData.GetTooltip),
                    new[] { typeof(ItemDrop.ItemData), typeof(int), typeof(bool), typeof(float), typeof(int), typeof(bool) });
                if (getTooltip != null)
                {
                    HarmonyMethod tooltipPostfix = new HarmonyMethod(typeof(UiPatcher), nameof(PostfixGetTooltip));
                    tooltipPostfix.priority = Priority.Last;
                    harmony.Patch(getTooltip, postfix: tooltipPostfix);
                }

                // 4) InventoryGui.Hide: страховка закрытия зависшей маски туториала AAA_Crafting
                MethodInfo invHide = AccessTools.Method(typeof(InventoryGui), nameof(InventoryGui.Hide));
                if (invHide != null)
                {
                    harmony.Patch(invHide, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixInventoryGuiHide)));
                }

                // 4б) InventoryGui.Show: перевод плейсхолдеров "Search..." -> "Поиск..." (AAA_Crafting и др.)
                MethodInfo invShow = AccessTools.Method(typeof(InventoryGui), nameof(InventoryGui.Show));
                if (invShow != null)
                {
                    harmony.Patch(invShow, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixInventoryGuiShow)));
                }

                // 5) InventoryGui.SetupRequirement: отключаем 4px кашу названий поверх иконки и осветляем красный цвет
                MethodInfo setupReq = AccessTools.Method(
                    typeof(InventoryGui),
                    nameof(InventoryGui.SetupRequirement),
                    new[] { typeof(Transform), typeof(Piece.Requirement), typeof(Player), typeof(bool), typeof(int), typeof(int) });
                if (setupReq != null)
                {
                    HarmonyMethod reqPostfix = new HarmonyMethod(typeof(UiPatcher), nameof(PostfixSetupRequirement));
                    reqPostfix.priority = Priority.Last;
                    harmony.Patch(setupReq, postfix: reqPostfix);
                }

                // 6) InventoryGui.ShowSplitDialog: локализация кнопок Min/Max у BetterSplitDialog (Priority.Last)
                MethodInfo showSplit = AccessTools.Method(
                    typeof(InventoryGui),
                    "ShowSplitDialog",
                    new[] { typeof(ItemDrop.ItemData), typeof(Inventory) });
                if (showSplit != null)
                {
                    var p = new HarmonyMethod(typeof(UiPatcher), nameof(PostfixShowSplitDialog));
                    p.priority = Priority.Last;
                    harmony.Patch(showSplit, postfix: p);
                }

                _corePatchesApplied = true;
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogWarning("Core UI patches error: " + ex.Message);
                }
            }
        }

        public static void TryHookModPatches(Harmony harmony, ManualLogSource log)
        {
            if (harmony == null)
            {
                return;
            }

            _log = log ?? _log;
            HookValheimClock(harmony);
            HookExtraSnaps(harmony);
            HookAzuHoverStats(harmony);
            HookAaaCrafting(harmony);
            HookVnei(harmony);
            HookPinnacle(harmony);
            HookQuickPing(harmony);
            HookBetterSplitDialog(harmony);
            HookZenRedecorateHints(harmony);
            HookBoatAnchor(harmony);
            HookBackpackHints(harmony);
            HookBuildCameraHud(harmony);
            HookTerrainTools(harmony);
            HookXPortalNetworks(harmony);
        }

        private static void HookValheimClock(Harmony harmony)
        {
            if (_clockPatched)
            {
                return;
            }

            try
            {
                Type minimapPatches = Plugin.FindTypeAcrossAssemblies("ClockMod.MinimapPatches");
                Type clockUi = Plugin.FindTypeAcrossAssemblies("ClockMod.ClockUI");
                if (minimapPatches == null || clockUi == null)
                {
                    return;
                }

                _clockGetTextMethod = clockUi.GetMethod("get_ClockText", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _clockFuzzyField = minimapPatches.GetField("FuzzyTimeStrings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

                MethodInfo weatherMethod = minimapPatches.GetMethod("TranslateWeather", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (weatherMethod != null)
                {
                    harmony.Patch(weatherMethod, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixClockTranslateWeather)));
                }

                MethodInfo updateMethod = minimapPatches.GetMethod("Update_Postfix", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (updateMethod != null)
                {
                    harmony.Patch(updateMethod, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixClockUpdate)));
                }

                _clockPatched = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked ValheimClock UI patches.");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("ValheimClock hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookExtraSnaps(Harmony harmony)
        {
            if (_extraSnapsPatched)
            {
                return;
            }

            try
            {
                _extraSnapsKeyHintPatchesType = Plugin.FindTypeAcrossAssemblies("ExtraSnapsMadeEasy.SnapKeyHints.KeyHintPatches");
                Type keyHintInfoType = Plugin.FindTypeAcrossAssemblies("ExtraSnapsMadeEasy.SnapKeyHints.KeyHintInfo");
                Type snapModesType = Plugin.FindTypeAcrossAssemblies("ExtraSnapsMadeEasy.Models.SnapModes");
                if (_extraSnapsKeyHintPatchesType == null && snapModesType == null)
                {
                    return;
                }

                if (keyHintInfoType != null)
                {
                    _extraSnapsHintTextField = keyHintInfoType.GetField("HintText", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _extraSnapsBoundObjectField = keyHintInfoType.GetField("BoundObject", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    _extraSnapsPreferredWidthField = keyHintInfoType.GetField("PreferredTextWidth", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    MethodInfo updateHintUi = keyHintInfoType.GetMethod("UpdateKeyHintUI", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (updateHintUi != null)
                    {
                        harmony.Patch(
                            updateHintUi,
                            prefix: new HarmonyMethod(typeof(UiPatcher), nameof(PrefixExtraSnapsUpdateHint)),
                            postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixExtraSnapsUpdateHint)));
                    }
                }

                if (_extraSnapsKeyHintPatchesType != null)
                {
                    MethodInfo awakePostfix = _extraSnapsKeyHintPatchesType.GetMethod("KeyHints_Awake_Postfix", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (awakePostfix != null)
                    {
                        harmony.Patch(awakePostfix, prefix: new HarmonyMethod(typeof(UiPatcher), nameof(PrefixExtraSnapsKeyHintsAwake)));
                    }
                }

                if (snapModesType != null)
                {
                    _extraSnapsModeNamesField = snapModesType.GetField("SnapModeNames", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                }

                _extraSnapsPatched = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked ExtraSnapsMadeEasy UI patches.");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("ExtraSnaps hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookAzuHoverStats(Harmony harmony)
        {
            if (_hoverStatsPatched)
            {
                return;
            }

            try
            {
                Type playerGetPiece = Plugin.FindTypeAcrossAssemblies("AzuHoverStats.HoverTextPatches+PlayerGetPiecePatch");
                Type hudAwake = Plugin.FindTypeAcrossAssemblies("AzuHoverStats.HoverTextPatches+HudAwakePatch");
                if (playerGetPiece == null || hudAwake == null)
                {
                    return;
                }

                _hoverStatsComfortTmpField = hudAwake.GetField("ClonedSelectedInfoTmp", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                _hoverStatsComfortGoField = hudAwake.GetField("ClonedSelectedInfoGo", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo postfix = playerGetPiece.GetMethod("Postfix", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (postfix != null && _hoverStatsComfortTmpField != null)
                {
                    var p = new HarmonyMethod(typeof(UiPatcher), nameof(PostfixAzuHoverComfort));
                    p.priority = Priority.Last;
                    harmony.Patch(postfix, postfix: p);
                    _hoverStatsPatched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked AzuHoverStats Comfort UI patch.");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("AzuHoverStats hook skipped: " + ex.Message);
                }
            }

            if (_hoverStatsPiecePatched)
            {
                return;
            }

            try
            {
                Type utilType = Plugin.FindTypeAcrossAssemblies("AzuHoverStats.Utilities");
                if (utilType == null)
                {
                    return;
                }

                BindingFlags sFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                MethodInfo getPiece = utilType.GetMethod("GetPieceString", sFlags, null, new[] { typeof(Piece) }, null);
                if (getPiece != null)
                {
                    harmony.Patch(getPiece, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixAzuHoverPieceString)));
                }

                MethodInfo getBeehive = utilType.GetMethod("GetBeehiveString", sFlags);
                if (getBeehive != null)
                {
                    harmony.Patch(getBeehive, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixAzuHoverBeehiveString)));
                }

                MethodInfo timeCalc = utilType.GetMethod("TimeCalc", sFlags);
                if (timeCalc != null)
                {
                    harmony.Patch(timeCalc, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixAzuHoverTimeCalc)));
                }

                _hoverStatsPiecePatched = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked AzuHoverStats overflow and beehive RU patches.");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("AzuHoverStats piece/beehive hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookAaaCrafting(Harmony harmony)
        {
            try
            {
                if (!_aaaTutorialPatched)
                {
                    Type tutType = Plugin.FindTypeAcrossAssemblies("TutorialOverlay");
                    if (tutType != null)
                    {
                        _aaaTutorialInstanceField = tutType.GetField("instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        _aaaTutorialActiveField = tutType.GetField("tutorialActive", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _aaaTutorialOverlayImageField = tutType.GetField("overlayImage", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _aaaTutorialTextPanelField = tutType.GetField("tutorialTextPanel", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                        HarmonyMethod skipPrefix = new HarmonyMethod(typeof(UiPatcher), nameof(PrefixSkipAaaTutorial));
                        MethodInfo startCrafting = tutType.GetMethod("StartCraftingTutorial", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        if (startCrafting != null)
                        {
                            harmony.Patch(startCrafting, prefix: skipPrefix);
                        }

                        MethodInfo startTut = tutType.GetMethod("StartTutorial", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (startTut != null)
                        {
                            harmony.Patch(startTut, prefix: skipPrefix);
                        }

                        _aaaTutorialPatched = true;
                        if (_log != null)
                        {
                            _log.LogInfo("Hooked AAA_Crafting tutorial suppression.");
                        }
                    }
                }

                if (!_aaaMaxCraftPatched)
                {
                    Type maxType = Plugin.FindTypeAcrossAssemblies("AzuAntiArthriticCrafting.MaxCraftAmount");
                    if (maxType != null)
                    {
                        _aaaMaxCraftTextField = maxType.GetField("_maxCraftAmountText", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        MethodInfo update = maxType.GetMethod("Update", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (update != null && _aaaMaxCraftTextField != null)
                        {
                            harmony.Patch(update, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixAaaMaxCraftUpdate)));
                            _aaaMaxCraftPatched = true;
                            if (_log != null)
                            {
                                _log.LogInfo("Hooked AAA_Crafting MaxCraftAmount fix.");
                            }
                        }
                    }
                }

                if (!_aaaSearchPatched)
                {
                    Type pagType = Plugin.FindTypeAcrossAssemblies("AzuAntiArthriticCrafting.Patches.PaginatorPatches");
                    Type utilType = Plugin.FindTypeAcrossAssemblies("AzuAntiArthriticCrafting.Utilities.Utilities");
                    if (pagType != null && utilType != null)
                    {
                        _aaaSearchInputField = pagType.GetField("CraftingWindowInputField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        MethodInfo createPag = utilType.GetMethod("CreatePaginator", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                        if (createPag != null)
                        {
                            harmony.Patch(createPag, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixAaaCreatePaginator)));
                            _aaaSearchPatched = true;
                            if (_log != null)
                            {
                                _log.LogInfo("Hooked AAA_Crafting Search placeholder RU patch.");
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("AAA_Crafting hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookVnei(Harmony harmony)
        {
            if (_vneiPatched)
            {
                return;
            }

            try
            {
                Type recipeUiType = Plugin.FindTypeAcrossAssemblies("VNEI.UI.RecipeUI");
                if (recipeUiType == null)
                {
                    return;
                }

                _vneiInfoNameField = recipeUiType.GetField("infoName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _vneiInfoInternalNameField = recipeUiType.GetField("infoInternalName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _vneiInfoModNameField = recipeUiType.GetField("infoModName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _vneiInfoDescriptionField = recipeUiType.GetField("infoDescription", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                _vneiFavoriteField = recipeUiType.GetField("favorite", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                HarmonyMethod cleanPostfix = new HarmonyMethod(typeof(UiPatcher), nameof(PostfixVneiRecipeUi));
                MethodInfo awake = recipeUiType.GetMethod("Awake", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (awake != null)
                {
                    harmony.Patch(awake, postfix: cleanPostfix);
                }

                MethodInfo setItem = recipeUiType.GetMethod("SetItem", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (setItem != null)
                {
                    harmony.Patch(setItem, postfix: cleanPostfix);
                }

                _vneiPatched = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked VNEI RecipeUI cleanup.");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("VNEI hook skipped: " + ex.Message);
                }
            }

            if (_vneiSearchPatched)
            {
                return;
            }

            try
            {
                Type searchUiType = Plugin.FindTypeAcrossAssemblies("VNEI.UI.SearchUI");
                if (searchUiType == null)
                {
                    return;
                }

                _vneiSearchInputField = searchUiType.GetField("searchField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo initMethod = searchUiType.GetMethod("Init", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo awakeMethod = searchUiType.GetMethod("Awake", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                HarmonyMethod searchPostfix = new HarmonyMethod(typeof(UiPatcher), nameof(PostfixVneiSearchUi));
                if (initMethod != null)
                {
                    harmony.Patch(initMethod, postfix: searchPostfix);
                    _vneiSearchPatched = true;
                }
                else if (awakeMethod != null)
                {
                    harmony.Patch(awakeMethod, postfix: searchPostfix);
                    _vneiSearchPatched = true;
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("VNEI SearchUI hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookPinnacle(Harmony harmony)
        {
            if (_pinnaclePatched)
            {
                return;
            }

            try
            {
                Type editPanel = Plugin.FindTypeAcrossAssemblies("Pinnacle.PinEditPanel");
                Type listPanel = Plugin.FindTypeAcrossAssemblies("Pinnacle.PinListPanel");
                if (editPanel == null && listPanel == null)
                {
                    return;
                }

                bool patchedAny = false;
                if (editPanel != null)
                {
                    MethodInfo createEdit = editPanel.GetMethod("CreatePanel", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (createEdit != null)
                    {
                        harmony.Patch(createEdit, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixPinnacleEditPanel)));
                        patchedAny = true;
                    }
                }

                if (listPanel != null)
                {
                    MethodInfo createRefresh = listPanel.GetMethod("CreateRefreshButton", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (createRefresh != null)
                    {
                        harmony.Patch(createRefresh, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixPinnacleRefreshButton)));
                        patchedAny = true;
                    }
                }

                if (patchedAny)
                {
                    _pinnaclePatched = true;
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("Pinnacle hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookQuickPing(Harmony harmony)
        {
            if (_quickPingPatched)
            {
                return;
            }

            try
            {
                Type mmPatch = Plugin.FindTypeAcrossAssemblies("QuickPing.Patches.Minimap_Patch");
                if (mmPatch == null)
                {
                    return;
                }

                MethodInfo initInput = mmPatch.GetMethod("InitNameInput", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (initInput != null)
                {
                    harmony.Patch(initInput, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixQuickPingInitNameInput)));
                    _quickPingPatched = true;
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("QuickPing hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookBetterSplitDialog(Harmony harmony)
        {
            if (_betterSplitPatched)
            {
                return;
            }

            try
            {
                Type patchType = Plugin.FindTypeAcrossAssemblies("BetterSplitDialog.Dialog.SplitDialogExtraButtonsUpdatePatch");
                if (patchType == null)
                {
                    return;
                }

                MethodInfo postfix = patchType.GetMethod("Postfix", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (postfix != null)
                {
                    var p = new HarmonyMethod(typeof(UiPatcher), nameof(PostfixBetterSplitButtonsUpdate));
                    p.priority = Priority.Last;
                    harmony.Patch(postfix, postfix: p);
                    _betterSplitPatched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked BetterSplitDialog button localization.");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("BetterSplitDialog hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookZenRedecorateHints(Harmony harmony)
        {
            if (_zenRedecorateHintsPatched)
            {
                return;
            }

            try
            {
                Type inputsType = Plugin.FindTypeAcrossAssemblies("ZenRedecorate.Inputs");
                if (inputsType == null)
                {
                    return;
                }

                MethodInfo updateHints = inputsType.GetMethod("UpdateHints", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (updateHints != null)
                {
                    var p = new HarmonyMethod(typeof(UiPatcher), nameof(PostfixZenRedecorateUpdateHints));
                    p.priority = Priority.Last;
                    harmony.Patch(updateHints, postfix: p);
                    _zenRedecorateHintsPatched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked ZenRedecorate UpdateHints localization.");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("ZenRedecorate hints hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookBoatAnchor(Harmony harmony)
        {
            if (_boatAnchorPatched)
            {
                return;
            }

            try
            {
                Type patchType = Plugin.FindTypeAcrossAssemblies("BoatAnchor.Hud_UpdateCrosshair_Patch");
                if (patchType == null)
                {
                    return;
                }

                MethodInfo postfix = patchType.GetMethod("Postfix", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (postfix != null)
                {
                    harmony.Patch(postfix, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixBoatAnchorHover)));
                    _boatAnchorPatched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked BoatAnchor hover localization.");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("BoatAnchor hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookBackpackHints(Harmony harmony)
        {
            if (_backpackHintsPatched)
            {
                return;
            }

            try
            {
                Type hintsType = Plugin.FindTypeAcrossAssemblies("AdventureBackpacks.UI.BackpackKeyHints");
                if (hintsType == null)
                {
                    hintsType = Plugin.FindTypeAcrossAssemblies("AdventureBackpacks.Patches.BackpackKeyHints");
                }
                if (hintsType == null)
                {
                    // Поиск по короткому имени среди загруженных сборок
                    Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                    for (int i = 0; i < asms.Length && hintsType == null; i++)
                    {
                        string an = asms[i].GetName().Name;
                        if (an == null || an.IndexOf("AdventureBackpacks", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            continue;
                        }

                        Type[] types = asms[i].GetTypes();
                        for (int j = 0; j < types.Length; j++)
                        {
                            if (string.Equals(types[j].Name, "BackpackKeyHints", StringComparison.Ordinal))
                            {
                                hintsType = types[j];
                                break;
                            }
                        }
                    }
                }

                if (hintsType == null)
                {
                    return;
                }

                MethodInfo upd = hintsType.GetMethod("UpdateHints", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
                if (upd != null)
                {
                    harmony.Patch(upd, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixBackpackUpdateHints)));
                    _backpackHintsPatched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked AdventureBackpacks key hints localization.");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("AdventureBackpacks hints hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookBuildCameraHud(Harmony harmony)
        {
            if (_buildCameraHudPatched)
            {
                return;
            }

            try
            {
                Type hudType = Plugin.FindTypeAcrossAssemblies("Valheim_Build_Camera.PickupBlockedHud");
                if (hudType == null)
                {
                    return;
                }

                BindingFlags sFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                _bcHudPanelField = hudType.GetField("_panel", sFlags);
                _bcHudPanelRectField = hudType.GetField("_panelRect", sFlags);
                _bcHudTitleField = hudType.GetField("_titleText", sFlags);
                _bcHudBodyField = hudType.GetField("_bodyText", sFlags);

                MethodInfo refresh = hudType.GetMethod("RefreshPanel", sFlags);
                if (refresh != null)
                {
                    harmony.Patch(refresh, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixBuildCameraRefreshPanel)));
                    _buildCameraHudPatched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked BuildCamera PickupBlockedHud layout rebuild fix.");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("BuildCamera HUD hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookTerrainTools(Harmony harmony)
        {
            if (_terrainToolsPatched)
            {
                return;
            }

            try
            {
                Type initMgr = Plugin.FindTypeAcrossAssemblies("TerrainTools.Core.InitManager");
                if (initMgr == null)
                {
                    return;
                }

                BindingFlags sFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                MethodInfo setDesc = initMgr.GetMethod("SetDescription", sFlags, null, new[] { typeof(string), typeof(string) }, null);
                if (setDesc != null)
                {
                    harmony.Patch(setDesc, prefix: new HarmonyMethod(typeof(UiPatcher), nameof(PrefixTerrainToolsSetDescription)));
                }

                MethodInfo fixVanilla = initMgr.GetMethod("FixVanillaToolDescriptions", sFlags);
                if (fixVanilla != null)
                {
                    harmony.Patch(fixVanilla, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixTerrainToolsFixVanilla)));
                }

                TranslateExistingTerrainPieces();
                _terrainToolsPatched = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked AdvancedTerrainModifiers tool descriptions RU patch.");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("TerrainTools hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookXPortalNetworks(Harmony harmony)
        {
            if (_xportalPatched)
            {
                return;
            }

            try
            {
                Type panelType = Plugin.FindTypeAcrossAssemblies("XPortalNetworks.UI.PortalConfigurationPanel");
                if (panelType == null)
                {
                    return;
                }

                Type customNetType = Plugin.FindTypeAcrossAssemblies("XPortalNetworks.CustomNetworks");
                if (customNetType != null)
                {
                    _xportalCustomNetworksActiveField = customNetType.GetField("ActiveById", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                }

                BindingFlags iFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                _xportalMainPanelField = panelType.GetField("mainPanel", iFlags);
                _xportalDestDropdownField = panelType.GetField("targetPortalDropdown", iFlags)
                    ?? panelType.GetField("destinationDropdown", iFlags);
                _xportalPrivateToggleField = panelType.GetField("privatePortalToggle", iFlags);

                MethodInfo initUi = panelType.GetMethod("InitialiseUI", iFlags);
                if (initUi != null)
                {
                    harmony.Patch(initUi, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixXPortalInitUi)));
                }

                MethodInfo configure = panelType.GetMethod("ConfigurePortal", iFlags);
                if (configure != null)
                {
                    harmony.Patch(configure, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixXPortalConfigure)));
                }

                MethodInfo show = panelType.GetMethod("Show", iFlags);
                if (show != null)
                {
                    harmony.Patch(show, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixXPortalShow)));
                }

                MethodInfo populate = panelType.GetMethod("PopulateDestinationPortalDropdown", iFlags);
                if (populate != null)
                {
                    harmony.Patch(populate, postfix: new HarmonyMethod(typeof(UiPatcher), nameof(PostfixXPortalPopulateDropdown)));
                }

                _xportalPatched = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked XPortalNetworks UI cleanup & RU patch.");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("XPortalNetworks hook skipped: " + ex.Message);
                }
            }
        }

        public static void RefreshStaticModTables()
        {
            if (!Plugin.IsRussian())
            {
                return;
            }

            try
            {
                // ValheimClock FuzzyTimeStrings
                if (_clockFuzzyField != null)
                {
                    string[] arr = _clockFuzzyField.GetValue(null) as string[];
                    if (arr != null)
                    {
                        for (int i = 0; i < arr.Length && i < DefaultFuzzyTimesEn.Length; i++)
                        {
                            string en = DefaultFuzzyTimesEn[i];
                            arr[i] = GetRep(en, arr[i]);
                        }
                    }
                }

                // ExtraSnapsMadeEasy SnapModeNames
                if (_extraSnapsModeNamesField != null)
                {
                    IDictionary dict = _extraSnapsModeNamesField.GetValue(null) as IDictionary;
                    if (dict != null)
                    {
                        ArrayList keys = new ArrayList(dict.Keys);
                        for (int i = 0; i < keys.Count; i++)
                        {
                            object k = keys[i];
                            string val = dict[k] as string;
                            string ru;
                            if (!string.IsNullOrEmpty(val) && _replacements.TryGetValue(val, out ru))
                            {
                                dict[k] = ru;
                            }
                        }
                    }
                }

                TranslateExtraSnapsKeyHints();
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("RefreshStaticModTables warning: " + ex.Message);
                }
            }
        }

        private static void TranslateExtraSnapsKeyHints()
        {
            if (_extraSnapsKeyHintPatchesType == null || _extraSnapsHintTextField == null)
            {
                return;
            }

            for (int i = 0; i < ExtraSnapHintFieldNames.Length; i++)
            {
                FieldInfo f = _extraSnapsKeyHintPatchesType.GetField(ExtraSnapHintFieldNames[i], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (f == null)
                {
                    continue;
                }

                object infoObj = f.GetValue(null);
                TranslateHintInfoObject(infoObj);
            }
        }

        private static void TranslateHintInfoObject(object infoObj)
        {
            if (infoObj == null || _extraSnapsHintTextField == null)
            {
                return;
            }

            Dictionary<string, string> hintDict = _extraSnapsHintTextField.GetValue(infoObj) as Dictionary<string, string>;
            if (hintDict == null || hintDict.Count == 0)
            {
                return;
            }

            List<string> keys = new List<string>(hintDict.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                string key = keys[i];
                string val = hintDict[key];
                string ru;
                if (!string.IsNullOrEmpty(val) && _replacements.TryGetValue(val, out ru))
                {
                    hintDict[key] = ru;
                }
            }
        }

        // ==================== ValheimClock ====================

        private static void PostfixClockTranslateWeather(ref string __result)
        {
            if (string.IsNullOrEmpty(__result) || !Plugin.IsRussian())
            {
                return;
            }

            string ru;
            if (_replacements.TryGetValue(__result, out ru))
            {
                __result = ru;
            }
        }

        private static void PostfixClockUpdate()
        {
            if (_clockGetTextMethod == null || !Plugin.IsRussian())
            {
                return;
            }

            Text txt = _clockGetTextMethod.Invoke(null, null) as Text;
            if (txt == null)
            {
                return;
            }

            string current = txt.text;
            if (ReferenceEquals(txt, _lastClockTextObj) && string.Equals(current, _lastClockTextValue, StringComparison.Ordinal))
            {
                return;
            }

            if (!string.IsNullOrEmpty(current))
            {
                string dayWord = GetRep("Day", "День");
                string replaced = current;
                if (replaced.IndexOf(">Day ", StringComparison.Ordinal) >= 0)
                {
                    replaced = replaced.Replace(">Day ", ">" + dayWord + " ");
                }
                else if (replaced.StartsWith("Day ", StringComparison.Ordinal))
                {
                    replaced = dayWord + replaced.Substring(3);
                }

                if (!string.Equals(replaced, current, StringComparison.Ordinal))
                {
                    txt.text = replaced;
                    current = replaced;
                }
            }

            _lastClockTextObj = txt;
            _lastClockTextValue = current;
        }

        // ==================== ExtraSnaps & KeyHints ====================

        private static void PrefixExtraSnapsKeyHintsAwake()
        {
            if (!Plugin.IsRussian())
            {
                return;
            }

            TranslateExtraSnapsKeyHints();
        }

        private static void PrefixExtraSnapsUpdateHint(object __instance)
        {
            if (!Plugin.IsRussian())
            {
                return;
            }

            TranslateHintInfoObject(__instance);
        }

        private static void PostfixExtraSnapsUpdateHint(object __instance)
        {
            if (__instance == null || !Plugin.IsRussian())
            {
                return;
            }

            try
            {
                GameObject bound = _extraSnapsBoundObjectField != null ? _extraSnapsBoundObjectField.GetValue(__instance) as GameObject : null;
                if (bound == null)
                {
                    return;
                }

                TMP_Text[] tmps = bound.GetComponentsInChildren<TMP_Text>(true);
                bool isGridHint = false;
                for (int i = 0; i < tmps.Length; i++)
                {
                    TMP_Text t = tmps[i];
                    if (t == null) continue;
                    string s = t.text ?? string.Empty;
                    if (s.IndexOf("Шаг сетки", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("Точность", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        isGridHint = true;
                    }
                    if (s.IndexOf("Привязк", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("Шаг сетки", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        t.textWrappingMode = TextWrappingModes.NoWrap;
                        t.overflowMode = TextOverflowModes.Overflow;
                    }
                }

                if (isGridHint)
                {
                    string step = ExtraSnapsFixPatch.GetCurrentGridPrecisionFormatted();
                    Transform keyTr = bound.transform.Find("key_bkg/Key");
                    Transform txtTr = bound.transform.Find("Text");
                    if (keyTr != null)
                    {
                        TMP_Text kt = keyTr.GetComponent<TMP_Text>();
                        if (kt != null)
                        {
                            kt.text = "F8: " + step;
                            kt.textWrappingMode = TextWrappingModes.NoWrap;
                            kt.overflowMode = TextOverflowModes.Overflow;
                            float prefW = kt.GetPreferredValues(kt.text).x + 12f;
                            RectTransform keyRt = keyTr.parent as RectTransform;
                            if (keyRt != null && keyRt.sizeDelta.x < prefW)
                            {
                                keyRt.sizeDelta = new Vector2(prefW, keyRt.sizeDelta.y);
                            }
                            LayoutElement keyLe = keyTr.parent != null ? keyTr.parent.GetComponent<LayoutElement>() : null;
                            if (keyLe != null)
                            {
                                keyLe.minWidth = Mathf.Max(keyLe.minWidth, prefW);
                                keyLe.preferredWidth = Mathf.Max(keyLe.preferredWidth, prefW);
                            }
                        }
                    }
                    if (txtTr != null)
                    {
                        TMP_Text tt = txtTr.GetComponent<TMP_Text>();
                        if (tt != null)
                        {
                            tt.text = "Шаг сетки";
                            tt.textWrappingMode = TextWrappingModes.NoWrap;
                            tt.overflowMode = TextOverflowModes.Overflow;
                        }
                    }
                }

                if (_extraSnapsPreferredWidthField != null)
                {
                    int pw = (int)_extraSnapsPreferredWidthField.GetValue(__instance);
                    if (pw > 0 && pw < 130)
                    {
                        _extraSnapsPreferredWidthField.SetValue(__instance, 130);
                    }
                }

                RectTransform rt = bound.transform as RectTransform;
                if (rt != null)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(rt);
                }
            }
            catch
            {
                // Не прерываем отрисовку подсказок
            }
        }

        private static void PostfixKeyHintsStart(KeyHints __instance)
        {
            SyncBuildKeyHints(__instance);
        }

        private static void PostfixKeyHintsUpdate(KeyHints __instance)
        {
            SyncBuildKeyHints(__instance);
        }

        private static void PostfixZenRedecorateUpdateHints()
        {
            if (KeyHints.instance != null && KeyHints.instance.m_buildHints != null)
            {
                Transform kb = KeyHints.instance.m_buildHints.transform.Find("Keyboard");
                if (kb != null)
                {
                    CleanupDuplicateMoveHints(kb);
                }
            }
            ApplyZenMoveHintText();
        }

        private static void CleanupDuplicateMoveHints(Transform kb)
        {
            if (kb == null)
            {
                return;
            }

            for (int i = 0; i < kb.childCount; i++)
            {
                Transform row = kb.GetChild(i);
                if (row == null)
                {
                    continue;
                }

                string rName = row.name ?? string.Empty;
                if (string.Equals(rName, "VRCB_Hint_Move", StringComparison.Ordinal))
                {
                    continue;
                }

                Transform txtTr = row.Find("Text");
                TMP_Text rowTxt = txtTr != null ? txtTr.GetComponent<TMP_Text>() : null;
                string txtVal = rowTxt != null ? (rowTxt.text ?? string.Empty) : string.Empty;

                bool isNativeMove =
                    rName.IndexOf("inventory_move", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    rName.IndexOf("HoldKey", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    rName.IndexOf("Redecorate", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    txtVal.IndexOf("Переместить", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    txtVal.IndexOf("Передвинуть", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    string.Equals(txtVal, "Move", StringComparison.OrdinalIgnoreCase);

                if (isNativeMove && row.gameObject.activeSelf)
                {
                    row.gameObject.SetActive(false);
                }
            }

            if (_zenMoveHintGo != null && !_zenMoveHintGo.activeSelf)
            {
                _zenMoveHintGo.SetActive(true);
            }
        }

        private static void FixCopyHintRow(Transform kb)
        {
            if (kb == null)
            {
                return;
            }

            for (int i = 0; i < kb.childCount; i++)
            {
                Transform row = kb.GetChild(i);
                if (row == null) continue;
                string rName = row.name ?? string.Empty;
                if (rName.StartsWith("VRCB_Hint_", StringComparison.Ordinal)) continue;

                TMP_Text[] tmps = row.GetComponentsInChildren<TMP_Text>(true);
                bool isCopy = string.Equals(rName, "Copy", StringComparison.OrdinalIgnoreCase);
                for (int j = 0; !isCopy && j < tmps.Length; j++)
                {
                    string s = tmps[j] != null ? (tmps[j].text ?? string.Empty) : string.Empty;
                    if (s.IndexOf("Копир", StringComparison.OrdinalIgnoreCase) >= 0 || string.Equals(s, "Copy", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "Копия", StringComparison.OrdinalIgnoreCase))
                    {
                        isCopy = true;
                    }
                }

                if (!isCopy) continue;

                // Скрываем лишние дубликаты key_bkg (1) и промежуточные тексты вроде "+"/"к"
                for (int j = 0; j < row.childCount; j++)
                {
                    Transform ch = row.GetChild(j);
                    if (ch == null) continue;
                    string cn = ch.name ?? string.Empty;
                    if (cn.StartsWith("key_bkg (", StringComparison.Ordinal) || cn.StartsWith("Text (", StringComparison.Ordinal))
                    {
                        ch.gameObject.SetActive(false);
                    }
                }

                Transform keyBkg = row.Find("key_bkg");
                Transform keyTr = keyBkg != null ? keyBkg.Find("Key") : null;
                Transform txtTr = row.Find("Text");

                if (keyTr != null)
                {
                    TMP_Text kt = keyTr.GetComponent<TMP_Text>();
                    if (kt != null)
                    {
                        string keyLabel = "Shift+СКМ";
                        kt.text = keyLabel;
                        kt.textWrappingMode = TextWrappingModes.NoWrap;
                        kt.overflowMode = TextOverflowModes.Overflow;
                        float prefKeyW = kt.GetPreferredValues(keyLabel).x + 12f;
                        RectTransform keyRt = keyBkg as RectTransform;
                        if (keyRt != null)
                        {
                            keyRt.sizeDelta = new Vector2(Mathf.Max(keyRt.sizeDelta.x, prefKeyW), keyRt.sizeDelta.y);
                        }
                        LayoutElement keyLe = keyBkg.GetComponent<LayoutElement>() ?? keyBkg.gameObject.AddComponent<LayoutElement>();
                        keyLe.minWidth = Mathf.Max(keyLe.minWidth, prefKeyW);
                        keyLe.preferredWidth = Mathf.Max(keyLe.preferredWidth, prefKeyW);
                    }
                }

                if (txtTr != null)
                {
                    TMP_Text tt = txtTr.GetComponent<TMP_Text>();
                    if (tt != null)
                    {
                        tt.text = GetRep("Copy", "Копия");
                        tt.textWrappingMode = TextWrappingModes.NoWrap;
                        tt.overflowMode = TextOverflowModes.Overflow;
                        _copyKeyHintTmp = tt;
                        LayoutElement lblLe = txtTr.GetComponent<LayoutElement>();
                        if (lblLe != null)
                        {
                            float pw = tt.GetPreferredValues(tt.text).x + 8f;
                            lblLe.preferredWidth = Mathf.Max(lblLe.preferredWidth, pw);
                        }
                    }
                }

                break;
            }
        }

        private static void ApplyZenMoveHintText()
        {
            if (!Plugin.IsRussian())
            {
                return;
            }

            string keyLabel = BuildControlsPatcher.GetZenRedecorateHoldKeyLabel();
            string moveLabel = GetRep("MoveHintLabel", "Перенос");
            if (_zenMoveKeyTmp != null && _zenMoveKeyTmp.text != keyLabel)
            {
                _zenMoveKeyTmp.text = keyLabel;
                _zenMoveKeyTmp.textWrappingMode = TextWrappingModes.NoWrap;
            }
            if (_zenMoveLabelTmp != null && _zenMoveLabelTmp.text != moveLabel)
            {
                _zenMoveLabelTmp.text = moveLabel;
                _zenMoveLabelTmp.textWrappingMode = TextWrappingModes.NoWrap;
            }
        }

        private static void SyncBuildKeyHints(KeyHints kh)
        {
            if (kh == null || kh.m_buildHints == null || !Plugin.IsRussian())
            {
                return;
            }

            int id = kh.m_buildHints.GetInstanceID();
            if (_fixedBuildHintsId == id)
            {
                // Быстрый путь O(1) на каждый вызов UpdateHints (0.00 мс, без обхода дерева)
                if (_copyKeyHintTmp != null)
                {
                    string cur = _copyKeyHintTmp.text;
                    if (cur == "Копировать" || cur == "Copy" || cur == "Копир")
                    {
                        _copyKeyHintTmp.text = GetRep("Copy", "Копия");
                        _copyKeyHintTmp.textWrappingMode = TextWrappingModes.NoWrap;
                        _copyKeyHintTmp.overflowMode = TextOverflowModes.Overflow;
                    }
                }

                Transform kbFast = kh.m_buildHints.transform.Find("Keyboard");
                if (kbFast != null)
                {
                    CleanupDuplicateMoveHints(kbFast);
                }

                ApplyZenMoveHintText();

                for (int i = 0; i < _snapLabelTmps.Count; i++)
                {
                    TMP_Text st = _snapLabelTmps[i];
                    if (st == null)
                    {
                        continue;
                    }

                    string sv = st.text;
                    if (!string.IsNullOrEmpty(sv))
                    {
                        string tr = TranslateSnapHintString(sv);
                        if (!string.Equals(tr, sv, StringComparison.Ordinal))
                        {
                            st.text = tr;
                        }
                        if (st.text.IndexOf("Привязк", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            st.textWrappingMode = TextWrappingModes.NoWrap;
                            st.overflowMode = TextOverflowModes.Overflow;
                        }
                    }
                }

                return;
            }

            _copyKeyHintTmp = null;
            _zenMoveKeyTmp = null;
            _zenMoveLabelTmp = null;
            _zenMoveHintGo = null;
            _snapLabelTmps.Clear();

            Transform buildRoot = kh.m_buildHints.transform;
            TMP_Text[] texts = kh.m_buildHints.GetComponentsInChildren<TMP_Text>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                TMP_Text t = texts[i];
                if (t == null)
                {
                    continue;
                }

                string val = t.text;
                if (string.IsNullOrEmpty(val))
                {
                    continue;
                }

                if (val == "Копировать" || val == "Copy" || val == "Копир" || string.Equals(t.transform.parent != null ? t.transform.parent.name : string.Empty, "Copy", StringComparison.OrdinalIgnoreCase))
                {
                    t.text = GetRep("Copy", "Копия");
                    t.textWrappingMode = TextWrappingModes.NoWrap;
                    t.overflowMode = TextOverflowModes.Overflow;
                    _copyKeyHintTmp = t;
                }
                else if (val.IndexOf("Snap", StringComparison.OrdinalIgnoreCase) >= 0 || val == "Auto" || val == "Manual" || val == "Manual+" || val == "Grid" || val.IndexOf("Привязк", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    t.text = TranslateSnapHintString(val);
                    t.textWrappingMode = TextWrappingModes.NoWrap;
                    t.overflowMode = TextOverflowModes.Overflow;
                    _snapLabelTmps.Add(t);
                }
            }

            Transform kb = buildRoot.Find("Keyboard");
            if (kb != null)
            {
                FixCopyHintRow(kb);

                // Скрываем любые нативные строки ZenRedecorate, оставляя одну чистую плашку VRCB_Hint_Move
                for (int i = 0; i < kb.childCount; i++)
                {
                    Transform row = kb.GetChild(i);
                    if (row == null)
                    {
                        continue;
                    }

                    string rName = row.name ?? string.Empty;
                    if (rName.StartsWith("VRCB_Hint_", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    Transform keyTr = row.Find("key_bkg/Key");
                    TMP_Text rowKey = keyTr != null ? keyTr.GetComponent<TMP_Text>() : null;
                    string keyVal = rowKey != null ? (rowKey.text ?? string.Empty) : string.Empty;

                    if (rowKey != null && (keyVal.IndexOf("LeftControl", StringComparison.OrdinalIgnoreCase) >= 0 || keyVal.IndexOf("LeftBracket", StringComparison.OrdinalIgnoreCase) >= 0 || keyVal.IndexOf("RightBracket", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        rowKey.text = BuildControlsPatcher.FormatShortKeyName(keyVal);
                    }
                }

                // Создаём компактные плашки реальных клавиш стройки (один раз на экземпляр m_buildHints)
                Transform template = kb.Find("AltPlace");
                if (template == null && kb.childCount > 0)
                {
                    template = kb.GetChild(0);
                }

                if (template != null)
                {
                    EnsureCustomBuildHint(kb, template, "VRCB_Hint_Camera", "B", GetRep("CameraHintLabel", "Камера"));
                    string moveKey = BuildControlsPatcher.GetZenRedecorateHoldKeyLabel();
                    GameObject moveGo = EnsureCustomBuildHint(kb, template, "VRCB_Hint_Move", moveKey, GetRep("MoveHintLabel", "Перенос"));
                    if (moveGo != null)
                    {
                        _zenMoveHintGo = moveGo;
                        Transform mt = moveGo.transform.Find("Text");
                        Transform mk = moveGo.transform.Find("key_bkg/Key");
                        _zenMoveLabelTmp = mt != null ? mt.GetComponent<TMP_Text>() : null;
                        _zenMoveKeyTmp = mk != null ? mk.GetComponent<TMP_Text>() : null;
                    }

                    EnsureCustomBuildHint(kb, template, "VRCB_Hint_Gizmo", GetRep("GizmoHintKey", "Ctrl/Alt+Колесо"), GetRep("GizmoHintLabel", "Наклон"));
                    EnsureCustomBuildHint(kb, template, "VRCB_Hint_GizmoReset", GetRep("GizmoResetHintKey", "Shift+V"), GetRep("GizmoResetHintLabel", "Сброс"));
                }

                CleanupDuplicateMoveHints(kb);

                // Компактные отступы и пересчёт ширины нижней полосы молотка
                HorizontalLayoutGroup hlg = kb.GetComponent<HorizontalLayoutGroup>();
                if (hlg != null)
                {
                    hlg.spacing = Mathf.Min(hlg.spacing, 10f);
                }

                RectTransform kbRt = kb as RectTransform;
                if (kbRt != null)
                {
                    LayoutRebuilder.ForceRebuildLayoutImmediate(kbRt);
                }
            }

            _fixedBuildHintsId = id;
        }

        private static GameObject EnsureCustomBuildHint(Transform kb, Transform template, string objName, string keyText, string labelText)
        {
            Transform existing = kb.Find(objName);
            GameObject go;
            if (existing != null)
            {
                go = existing.gameObject;
            }
            else
            {
                go = UnityEngine.Object.Instantiate(template.gameObject, kb);
                go.name = objName;
            }

            // Прячем лишние клонированные бейджи клавиш, если шаблон имел key_bkg (1)/(2)
            for (int i = 0; i < go.transform.childCount; i++)
            {
                Transform ch = go.transform.GetChild(i);
                if (ch != null && ch.name.StartsWith("key_bkg (", StringComparison.Ordinal))
                {
                    ch.gameObject.SetActive(false);
                }
            }

            Transform keyBkg = go.transform.Find("key_bkg");
            Transform keyTr = keyBkg != null ? keyBkg.Find("Key") : null;
            Transform txtTr = go.transform.Find("Text");

            if (keyTr != null)
            {
                TMP_Text keyTmp = keyTr.GetComponent<TMP_Text>();
                if (keyTmp != null)
                {
                    keyTmp.text = keyText;
                    keyTmp.textWrappingMode = TextWrappingModes.NoWrap;
                    keyTmp.overflowMode = TextOverflowModes.Overflow;
                    float prefKeyW = keyTmp.GetPreferredValues(keyText).x + 12f;
                    if (keyBkg != null)
                    {
                        RectTransform keyRt = keyBkg as RectTransform;
                        if (keyRt != null && keyRt.sizeDelta.x < prefKeyW)
                        {
                            keyRt.sizeDelta = new Vector2(Mathf.Min(138f, prefKeyW), keyRt.sizeDelta.y);
                        }

                        LayoutElement keyLe = keyBkg.GetComponent<LayoutElement>();
                        if (keyLe == null)
                        {
                            keyLe = keyBkg.gameObject.AddComponent<LayoutElement>();
                        }

                        keyLe.minWidth = Mathf.Min(138f, Mathf.Max(22f, prefKeyW));
                        keyLe.preferredWidth = Mathf.Min(138f, Mathf.Max(22f, prefKeyW));
                    }
                }
            }

            if (txtTr != null)
            {
                TMP_Text lblTmp = txtTr.GetComponent<TMP_Text>();
                if (lblTmp != null)
                {
                    lblTmp.text = labelText;
                    lblTmp.textWrappingMode = TextWrappingModes.NoWrap;
                    lblTmp.overflowMode = TextOverflowModes.Overflow;
                    float prefLblW = lblTmp.GetPreferredValues(labelText).x + 6f;
                    LayoutElement lblLe = txtTr.GetComponent<LayoutElement>();
                    if (lblLe != null && lblLe.preferredWidth < prefLblW)
                    {
                        lblLe.preferredWidth = prefLblW;
                    }
                }
            }

            go.SetActive(true);
            return go;
        }

        private static string TranslateSnapHintString(string val)
        {
            if (string.IsNullOrEmpty(val))
            {
                return val;
            }

            string exact;
            if (_replacements.TryGetValue(val, out exact))
            {
                return exact;
            }

            if (val.StartsWith("Snap: ", StringComparison.OrdinalIgnoreCase))
            {
                string tail = val.Substring(6).Trim();
                string ruTail = GetRep(tail, tail);
                return "Привязка: " + ruTail;
            }

            if (val.StartsWith("Snap Mode: ", StringComparison.OrdinalIgnoreCase))
            {
                string tail = val.Substring(11).Trim();
                string ruTail = GetRep(tail, tail);
                return "Привязка: " + ruTail;
            }

            return val;
        }

        // ==================== MessageHud ====================

        private static void PrefixShowMessage(ref MessageHud.MessageType type, ref string text)
        {
            if (string.IsNullOrEmpty(text) || !Plugin.IsRussian())
            {
                return;
            }

            string openTag = string.Empty;
            string inner = text;
            string closeTag = string.Empty;

            Match tagMatch = OuterRichTagRegex.Match(text);
            if (tagMatch.Success)
            {
                openTag = tagMatch.Groups[1].Value;
                inner = tagMatch.Groups[2].Value;
                closeTag = tagMatch.Groups[3].Value;
            }

            if (string.IsNullOrEmpty(inner))
            {
                return;
            }

            // Баги №3 и №4: заметные золотые уведомления в центре экрана для режимов привязки и шага сетки
            string plainInner = inner[0] == '<' ? StripTagsRegex.Replace(inner, string.Empty).Trim() : inner.Trim();
            if (plainInner.StartsWith("Snap Mode:", StringComparison.OrdinalIgnoreCase))
            {
                text = ExtraSnapsFixPatch.FormatSnapModeNotification(plainInner.Substring(10));
                type = MessageHud.MessageType.Center;
                return;
            }
            if (plainInner.StartsWith("Привязка:", StringComparison.OrdinalIgnoreCase))
            {
                text = ExtraSnapsFixPatch.FormatSnapModeNotification(plainInner.Substring(9));
                type = MessageHud.MessageType.Center;
                return;
            }
            if (plainInner.StartsWith("Grid Precision:", StringComparison.OrdinalIgnoreCase) || plainInner.StartsWith("Шаг сетки:", StringComparison.OrdinalIgnoreCase))
            {
                text = ExtraSnapsFixPatch.FormatGridPrecisionNotification();
                type = MessageHud.MessageType.Center;
                return;
            }

            // Быстрый выход для уже русских сообщений (проверяем первый видимый символ без тегов)
            if (plainInner.Length > 0 && plainInner[0] >= 0x0400 && plainInner[0] <= 0x04FF)
            {
                return;
            }

            string translated = inner;
            string exact;
            if (_replacements.TryGetValue(inner, out exact))
            {
                translated = exact;
            }
            else if (TryReplacePrefix(ref translated, "Placing Snap Point: "))
            {
            }
            else if (TryReplacePrefix(ref translated, "Target Snap Point: "))
            {
            }
            else if (TryReplacePrefix(ref translated, "Snap divisions increased to "))
            {
            }
            else if (TryReplacePrefix(ref translated, "Snap divisions decreased to "))
            {
            }
            else
            {
                List<RegexReplacement> rules = _regexReplacements;
                for (int i = 0; i < rules.Count; i++)
                {
                    RegexReplacement rule = rules[i];
                    if (rule.Pattern.IsMatch(inner))
                    {
                        translated = rule.Pattern.Replace(inner, rule.Replacement);
                        break;
                    }
                }
            }

            if (!string.Equals(translated, inner, StringComparison.Ordinal))
            {
                text = openTag + translated + closeTag;
            }
        }

        private static bool TryReplacePrefix(ref string text, string prefix)
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
            {
                return false;
            }

            string ruPrefix = GetRep(prefix, prefix);
            string tail = text.Substring(prefix.Length);
            string ruTail;
            if (_replacements.TryGetValue(tail, out ruTail))
            {
                tail = ruTail;
            }

            text = ruPrefix + tail;
            return true;
        }

        // ==================== AzuHoverStats Comfort ====================

        private static void PostfixHudSetupPieceInfo(Hud __instance, Piece piece)
        {
            if (piece != null && Plugin.IsRussian() && !string.IsNullOrEmpty(piece.m_description))
            {
                string ruDesc;
                if (TerrainToolDescriptionsRu.TryGetValue(piece.m_description, out ruDesc))
                {
                    piece.m_description = ruDesc;
                    if (__instance != null && __instance.m_pieceDescription != null)
                    {
                        __instance.m_pieceDescription.text = ruDesc;
                    }
                }
            }

            SyncAzuHoverComfort(__instance, piece);
        }

        private static void PostfixAzuHoverComfort(Hud __instance)
        {
            if (__instance == null)
            {
                return;
            }

            if (_hudHoveredPieceField == null)
            {
                _hudHoveredPieceField = AccessTools.Field(typeof(Hud), "m_hoveredPiece");
            }

            Piece piece = _hudHoveredPieceField != null ? _hudHoveredPieceField.GetValue(__instance) as Piece : null;
            SyncAzuHoverComfort(__instance, piece);
        }

        private static void SyncAzuHoverComfort(Hud hud, Piece piece)
        {
            if (!Plugin.IsRussian())
            {
                return;
            }

            GameObject go = null;
            TMP_Text tmp = null;

            if (_hoverStatsComfortGoField != null)
            {
                go = _hoverStatsComfortGoField.GetValue(null) as GameObject;
            }
            if (_hoverStatsComfortTmpField != null)
            {
                tmp = _hoverStatsComfortTmpField.GetValue(null) as TMP_Text;
            }

            if (hud != null && (go == null || tmp == null))
            {
                int hid = hud.GetInstanceID();
                if (_cachedComfortHudId != hid || _cachedComfortGo == null)
                {
                    _cachedComfortHudId = hid;
                    _cachedComfortGo = null;
                    _cachedComfortTmp = null;
                    if (hud.m_buildHud != null && hud.m_buildHud.transform.parent != null)
                    {
                        Transform found = hud.m_buildHud.transform.Find("ComfortSelectedInfo");
                        if (found == null)
                        {
                            found = hud.m_buildHud.transform.parent.Find("ComfortSelectedInfo");
                        }
                        if (found != null)
                        {
                            _cachedComfortGo = found.gameObject;
                            _cachedComfortTmp = found.GetComponent<TMP_Text>();
                        }
                    }
                }

                if (go == null) go = _cachedComfortGo;
                if (tmp == null) tmp = _cachedComfortTmp;
            }

            // Гарантированная очистка залипающего блока на Ремонте и деталях без уюта
            if (piece == null || piece.m_repairPiece || piece.m_comfort <= 0)
            {
                if (tmp != null && !string.IsNullOrEmpty(tmp.text))
                {
                    tmp.text = string.Empty;
                }
                if (go != null && go.activeSelf)
                {
                    go.SetActive(false);
                }
                return;
            }

            if (go != null && !go.activeSelf)
            {
                go.SetActive(true);
            }

            if (tmp == null)
            {
                return;
            }

            string lvlLabel = GetRep("Comfort Level:", "Уют:");
            string grpLabel = GetRep("Comfort Group:", "Группа уюта:");
            string groupEnum = piece.m_comfortGroup.ToString();
            string ruGroup = GetRep("ComfortGroup." + groupEnum, groupEnum);
            string formatted = lvlLabel + " " + piece.m_comfort + "\n" + grpLabel + " " + ruGroup + "\n";

            if (!string.Equals(tmp.text, formatted, StringComparison.Ordinal))
            {
                tmp.text = formatted;
            }
        }

        // ==================== ItemDrop.ItemData.GetTooltip ====================

        private static void PostfixGetTooltip(ref string __result)
        {
            if (string.IsNullOrEmpty(__result))
            {
                return;
            }

            bool hasType = __result.IndexOf("Тип предмета:", StringComparison.Ordinal) >= 0
                || __result.IndexOf("Item Type:", StringComparison.OrdinalIgnoreCase) >= 0
                || __result.IndexOf("$azuhoverstats_itemtype:", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasToolTier = __result.IndexOf("Уровень инструмента:", StringComparison.Ordinal) >= 0;

            if (!hasType && !hasToolTier)
            {
                return;
            }

            string[] lines = __result.Split('\n');
            bool changed = false;
            StringBuilder sb = new StringBuilder(__result.Length);

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.Trim();
                string plain = trimmed.IndexOf('<') >= 0 ? StripTagsRegex.Replace(trimmed, string.Empty).Trim() : trimmed;

                bool isTypeLine = plain.StartsWith("Тип предмета:", StringComparison.Ordinal)
                    || plain.StartsWith("Item Type:", StringComparison.OrdinalIgnoreCase)
                    || plain.StartsWith("$azuhoverstats_itemtype:", StringComparison.OrdinalIgnoreCase);

                if (isTypeLine)
                {
                    int colonIdx = plain.IndexOf(':');
                    string val = colonIdx >= 0 ? plain.Substring(colonIdx + 1).Trim() : string.Empty;

                    string ruType;
                    if (_replacements.TryGetValue("ItemType." + val, out ruType))
                    {
                        line = "Тип предмета: " + ruType;
                        changed = true;
                    }
                    else if (IsAllDigits(val))
                    {
                        // Убираем неизвестный сырой числовой enum кастомного слота
                        changed = true;
                        continue;
                    }
                }
                else if (string.Equals(plain, "Уровень инструмента: 0", StringComparison.Ordinal))
                {
                    changed = true;
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(line);
            }

            if (changed)
            {
                __result = sb.ToString().TrimEnd('\n');
            }
        }

        private static bool IsAllDigits(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return false;
            }

            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] < '0' || s[i] > '9')
                {
                    return false;
                }
            }

            return true;
        }

        // ==================== AAA_Crafting ====================

        private static bool PrefixSkipAaaTutorial()
        {
            return false;
        }

        private static void PostfixInventoryGuiHide()
        {
            if (_aaaTutorialInstanceField == null)
            {
                return;
            }

            try
            {
                object inst = _aaaTutorialInstanceField.GetValue(null);
                if (inst == null)
                {
                    return;
                }

                if (_aaaTutorialActiveField != null)
                {
                    _aaaTutorialActiveField.SetValue(inst, false);
                }

                if (_aaaTutorialOverlayImageField != null)
                {
                    Image img = _aaaTutorialOverlayImageField.GetValue(inst) as Image;
                    if (img != null && img.enabled)
                    {
                        img.enabled = false;
                    }
                }

                if (_aaaTutorialTextPanelField != null)
                {
                    GameObject panel = _aaaTutorialTextPanelField.GetValue(inst) as GameObject;
                    if (panel != null && panel.activeSelf)
                    {
                        panel.SetActive(false);
                    }
                }

                if (Time.timeScale == 0f)
                {
                    Time.timeScale = 1f;
                }
            }
            catch
            {
                // Не мешаем штатному закрытию инвентаря
            }
        }

        private static void PostfixSetupRequirement(Transform elementRoot)
        {
            if (elementRoot == null)
            {
                return;
            }

            Transform resName = elementRoot.Find("res_name");
            if (resName != null && resName.gameObject.activeSelf)
            {
                // Полное имя сохраняется в UITooltip на корневой ячейке
                resName.gameObject.SetActive(false);
            }

            Transform resAmount = elementRoot.Find("res_amount");
            if (resAmount != null && resAmount.gameObject.activeSelf)
            {
                TMP_Text amountTmp = resAmount.GetComponent<TMP_Text>();
                if (amountTmp != null)
                {
                    Color c = amountTmp.color;
                    if (c.r > 0.8f && c.g < 0.25f && c.b < 0.25f)
                    {
                        amountTmp.color = ShortageCoralColor;
                    }
                }
            }
        }

        private static void PostfixAaaMaxCraftUpdate(object __instance)
        {
            if (__instance == null || _aaaMaxCraftTextField == null)
            {
                return;
            }

            InventoryGui inv = InventoryGui.instance;
            if (inv == null || inv.m_craftButton == null || inv.m_craftButton.interactable)
            {
                return;
            }

            Player lp = Player.m_localPlayer;
            if (lp != null && lp.NoCostCheat())
            {
                return;
            }

            TMP_Text tmp = _aaaMaxCraftTextField.GetValue(__instance) as TMP_Text;
            if (tmp == null || !tmp.gameObject.activeSelf)
            {
                return;
            }

            string text = tmp.text;
            if (!string.IsNullOrEmpty(text) && text.EndsWith(": 1", StringComparison.Ordinal))
            {
                tmp.text = text.Substring(0, text.Length - 1) + "0";
            }
        }

        // ==================== VNEI RecipeUI ====================

        private static void PostfixVneiRecipeUi(object __instance)
        {
            Component comp = __instance as Component;
            if (comp == null)
            {
                return;
            }

            int id = comp.GetInstanceID();
            Text infoName = _vneiInfoNameField != null ? _vneiInfoNameField.GetValue(__instance) as Text : null;
            Text infoInternal = _vneiInfoInternalNameField != null ? _vneiInfoInternalNameField.GetValue(__instance) as Text : null;
            Text infoMod = _vneiInfoModNameField != null ? _vneiInfoModNameField.GetValue(__instance) as Text : null;
            Text infoDesc = _vneiInfoDescriptionField != null ? _vneiInfoDescriptionField.GetValue(__instance) as Text : null;
            Image favImg = _vneiFavoriteField != null ? _vneiFavoriteField.GetValue(__instance) as Image : null;

            if (_cleanedVneiUiId == id)
            {
                if (infoInternal != null && infoInternal.gameObject.activeInHierarchy)
                {
                    HideVneiRowOrElement(infoInternal, infoName, infoDesc);
                }

                if (infoMod != null && infoMod.gameObject.activeInHierarchy)
                {
                    HideVneiRowOrElement(infoMod, infoName, infoDesc);
                }

                return;
            }

            HideVneiRowOrElement(infoInternal, infoName, infoDesc);
            HideVneiRowOrElement(infoMod, infoName, infoDesc);
            HideVneiCopyButtonsNearName(infoName, favImg);

            _cleanedVneiUiId = id;
        }

        private static void HideVneiRowOrElement(Text field, Text protectedA, Text protectedB)
        {
            if (field == null)
            {
                return;
            }

            Transform p = field.transform.parent;
            if (p != null && !IsAncestor(p, protectedA != null ? protectedA.transform : null) && !IsAncestor(p, protectedB != null ? protectedB.transform : null))
            {
                p.gameObject.SetActive(false);
                return;
            }

            field.gameObject.SetActive(false);
            if (p != null)
            {
                Button[] btns = p.GetComponentsInChildren<Button>(true);
                for (int i = 0; i < btns.Length; i++)
                {
                    if (IsCopyButton(btns[i]))
                    {
                        btns[i].gameObject.SetActive(false);
                    }
                }
            }
        }

        private static void HideVneiCopyButtonsNearName(Text infoName, Image favImg)
        {
            if (infoName == null || infoName.transform.parent == null)
            {
                return;
            }

            Transform favTransform = favImg != null ? favImg.transform : null;
            Button[] btns = infoName.transform.parent.GetComponentsInChildren<Button>(true);
            for (int i = 0; i < btns.Length; i++)
            {
                Button b = btns[i];
                if (b == null)
                {
                    continue;
                }

                if (favTransform != null && (ReferenceEquals(b.transform, favTransform) || IsAncestor(b.transform, favTransform) || IsAncestor(favTransform, b.transform)))
                {
                    continue;
                }

                if (IsCopyButton(b))
                {
                    b.gameObject.SetActive(false);
                }
            }
        }

        private static bool IsCopyButton(Button b)
        {
            if (b == null)
            {
                return false;
            }

            UITooltip tip = b.GetComponent<UITooltip>();
            if (tip != null && !string.IsNullOrEmpty(tip.m_text))
            {
                if (tip.m_text.IndexOf("copy", StringComparison.OrdinalIgnoreCase) >= 0
                    || tip.m_text.IndexOf("Скопировать", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            string name = b.gameObject.name;
            return !string.IsNullOrEmpty(name) && name.IndexOf("copy", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsAncestor(Transform candidate, Transform child)
        {
            if (candidate == null || child == null)
            {
                return false;
            }

            Transform cur = child;
            while (cur != null)
            {
                if (ReferenceEquals(cur, candidate))
                {
                    return true;
                }

                cur = cur.parent;
            }

            return false;
        }

        // ==================== BetterSplitDialog ====================

        private static void PostfixShowSplitDialog(InventoryGui __instance)
        {
            TranslateSplitDialogButtons(__instance);
        }

        private static void PostfixBetterSplitButtonsUpdate()
        {
            TranslateSplitDialogButtons(InventoryGui.instance);
        }

        private static void TranslateSplitDialogButtons(InventoryGui inv)
        {
            if (inv == null || inv.m_splitDialog == null || !Plugin.IsRussian())
            {
                return;
            }

            GameObject splitGo = inv.m_splitDialog.gameObject;
            string minRu = GetRep("Min", "Мин");
            string maxRu = GetRep("Max", "Макс");

            // Быстрый точный путь по именам кнопок BetterSplitDialog
            Transform winBkg = splitGo.transform.Find("win_bkg");
            if (winBkg != null)
            {
                TranslateSingleButton(winBkg.Find("PickerButtonPctMin"), "Min", minRu);
                TranslateSingleButton(winBkg.Find("PickerButtonPctMax"), "Max", maxRu);
            }

            // Страховочный обход дочерних подписей (тексты обновляются модом при каждом ShowSplitDialog)
            TMP_Text[] tmps = splitGo.GetComponentsInChildren<TMP_Text>(true);
            for (int i = 0; i < tmps.Length; i++)
            {
                if (tmps[i].text == "Min") tmps[i].text = minRu;
                else if (tmps[i].text == "Max") tmps[i].text = maxRu;
            }

            Text[] legacyTexts = splitGo.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < legacyTexts.Length; i++)
            {
                if (legacyTexts[i].text == "Min") legacyTexts[i].text = minRu;
                else if (legacyTexts[i].text == "Max") legacyTexts[i].text = maxRu;
            }
        }

        private static void TranslateSingleButton(Transform btnTr, string enText, string ruText)
        {
            if (btnTr == null)
            {
                return;
            }

            TMP_Text tmp = btnTr.GetComponentInChildren<TMP_Text>(true);
            if (tmp != null && tmp.text == enText)
            {
                tmp.text = ruText;
            }

            Text txt = btnTr.GetComponentInChildren<Text>(true);
            if (txt != null && txt.text == enText)
            {
                txt.text = ruText;
            }
        }

        // ==================== BoatAnchor & AdventureBackpacks ====================

        private static void PostfixBoatAnchorHover()
        {
            if (!Plugin.IsRussian() || Hud.instance == null)
            {
                return;
            }

            if (_hudHoverNameField == null)
            {
                _hudHoverNameField = AccessTools.Field(typeof(Hud), "m_hoverName");
            }

            TMP_Text hoverTmp = _hudHoverNameField != null ? _hudHoverNameField.GetValue(Hud.instance) as TMP_Text : null;
            if (hoverTmp == null)
            {
                return;
            }

            string s = hoverTmp.text;
            if (string.IsNullOrEmpty(s))
            {
                return;
            }

            string updated = s;
            if (updated.IndexOf("Anchor Boat", StringComparison.Ordinal) >= 0)
            {
                updated = updated.Replace("Anchor Boat", GetRep("Anchor Boat", "Бросить якорь"));
            }
            if (updated.IndexOf("Raise Anchor", StringComparison.Ordinal) >= 0)
            {
                updated = updated.Replace("Raise Anchor", GetRep("Raise Anchor", "Поднять якорь"));
            }

            if (!string.Equals(updated, s, StringComparison.Ordinal))
            {
                hoverTmp.text = updated;
            }
        }

        private static void PostfixBackpackUpdateHints()
        {
            if (!Plugin.IsRussian() || KeyHints.instance == null)
            {
                return;
            }

            GameObject invHints = KeyHints.instance.m_inventoryHints;
            GameObject contHints = KeyHints.instance.m_inventoryWithContainerHints;
            TranslateBackpackHintRoot(invHints);
            TranslateBackpackHintRoot(contHints);
        }

        private static void TranslateBackpackHintRoot(GameObject root)
        {
            if (root == null)
            {
                return;
            }

            TMP_Text[] tmps = root.GetComponentsInChildren<TMP_Text>(true);
            for (int i = 0; i < tmps.Length; i++)
            {
                string val = tmps[i].text;
                if (val == "Close Backpack") tmps[i].text = GetRep("Close Backpack", "Закрыть рюкзак");
                else if (val == "Drop Backpack") tmps[i].text = GetRep("Drop Backpack", "Сбросить рюкзак");
                else if (val == "Switch Container") tmps[i].text = GetRep("Switch Container", "Сменить сундук");
            }
        }

        // ==================== Pinnacle ====================

        private static void PostfixPinnacleEditPanel(object __result)
        {
            GameObject go = __result as GameObject;
            if (go == null || !Plugin.IsRussian())
            {
                return;
            }

            TranslateChildrenByPrefix(go, "Pinnacle.");
        }

        private static void PostfixPinnacleRefreshButton(object __result)
        {
            if (__result == null || !Plugin.IsRussian())
            {
                return;
            }

            Type t = __result.GetType();
            PropertyInfo labelProp = t.GetProperty("Label", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (labelProp != null)
            {
                TMP_Text tmp = labelProp.GetValue(__result, null) as TMP_Text;
                if (tmp != null && tmp.text == "Refresh")
                {
                    tmp.text = GetRep("Pinnacle.Refresh", "Обновить");
                    return;
                }
            }

            PropertyInfo containerProp = t.GetProperty("Container", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (containerProp != null)
            {
                GameObject go = containerProp.GetValue(__result, null) as GameObject;
                if (go != null)
                {
                    TranslateChildrenByPrefix(go, "Pinnacle.");
                }
            }
        }

        private static void TranslateChildrenByPrefix(GameObject root, string keyPrefix)
        {
            TMP_Text[] tmps = root.GetComponentsInChildren<TMP_Text>(true);
            for (int i = 0; i < tmps.Length; i++)
            {
                string s = tmps[i].text;
                if (string.IsNullOrEmpty(s))
                {
                    continue;
                }

                string ru;
                if (_replacements.TryGetValue(keyPrefix + s, out ru))
                {
                    tmps[i].text = ru;
                }
            }

            Text[] legacyTexts = root.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < legacyTexts.Length; i++)
            {
                string s = legacyTexts[i].text;
                if (string.IsNullOrEmpty(s))
                {
                    continue;
                }

                string ru;
                if (_replacements.TryGetValue(keyPrefix + s, out ru))
                {
                    legacyTexts[i].text = ru;
                }
            }
        }

        // ==================== QuickPing ====================

        private static void PostfixQuickPingInitNameInput()
        {
            if (!Plugin.IsRussian() || Minimap.instance == null)
            {
                return;
            }

            if (_minimapNameInputField == null)
            {
                _minimapNameInputField = AccessTools.Field(typeof(Minimap), "m_nameInput");
                if (_minimapNameInputField == null)
                {
                    return;
                }
            }

            Component nameInput = _minimapNameInputField.GetValue(Minimap.instance) as Component;
            if (nameInput == null)
            {
                return;
            }

            Transform parent = nameInput.transform.parent;
            if (parent == null)
            {
                return;
            }

            int id = parent.GetInstanceID();
            if (_fixedQuickPingId == id)
            {
                return;
            }

            string pinNameRu = GetRep("Pin Name", "Название метки");
            string rememberRu = GetRep("Remember this name", "Запомнить название");

            TMP_Text[] tmps = parent.GetComponentsInChildren<TMP_Text>(true);
            for (int i = 0; i < tmps.Length; i++)
            {
                if (tmps[i].text == "Pin Name") tmps[i].text = pinNameRu;
                else if (tmps[i].text == "Remember this name") tmps[i].text = rememberRu;
            }

            Text[] texts = parent.GetComponentsInChildren<Text>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                if (texts[i].text == "Pin Name") texts[i].text = pinNameRu;
                else if (texts[i].text == "Remember this name") texts[i].text = rememberRu;
            }

            _fixedQuickPingId = id;
        }

        // ==================== Баг №6: BuildCamera PickupBlockedHud ====================

        private static void PostfixBuildCameraRefreshPanel()
        {
            try
            {
                GameObject panel = _bcHudPanelField != null ? _bcHudPanelField.GetValue(null) as GameObject : null;
                RectTransform panelRt = _bcHudPanelRectField != null ? _bcHudPanelRectField.GetValue(null) as RectTransform : null;
                TMP_Text title = _bcHudTitleField != null ? _bcHudTitleField.GetValue(null) as TMP_Text : null;
                TMP_Text body = _bcHudBodyField != null ? _bcHudBodyField.GetValue(null) as TMP_Text : null;

                if (panelRt == null && panel != null)
                {
                    panelRt = panel.GetComponent<RectTransform>();
                }
                if (panelRt == null || body == null)
                {
                    return;
                }

                if (title != null)
                {
                    title.ForceMeshUpdate();
                }
                body.ForceMeshUpdate();

                float titleH = title != null ? title.preferredHeight : 0f;
                float bodyH = body.preferredHeight;
                float neededH = titleH + bodyH + 34f;
                if (panelRt.sizeDelta.y < neededH)
                {
                    panelRt.sizeDelta = new Vector2(panelRt.sizeDelta.x, neededH);
                }

                LayoutRebuilder.ForceRebuildLayoutImmediate(panelRt);
            }
            catch
            {
                // Не прерываем отображение подсказки
            }
        }

        // ==================== Баг №8: Search... -> Поиск... ====================

        private static void TranslateSearchPlaceholders(Transform root)
        {
            if (root == null || !Plugin.IsRussian())
            {
                return;
            }

            string searchRu = GetRep("Search...", "Поиск...");

            TMP_InputField[] tmpInputs = root.GetComponentsInChildren<TMP_InputField>(true);
            for (int i = 0; i < tmpInputs.Length; i++)
            {
                TMP_InputField inp = tmpInputs[i];
                if (inp == null || inp.placeholder == null) continue;
                TMP_Text ph = inp.placeholder as TMP_Text;
                if (ph != null && IsEnglishSearchPlaceholder(ph.text))
                {
                    ph.text = searchRu;
                }
            }

            InputField[] legacyInputs = root.GetComponentsInChildren<InputField>(true);
            for (int i = 0; i < legacyInputs.Length; i++)
            {
                InputField inp = legacyInputs[i];
                if (inp == null || inp.placeholder == null) continue;
                Text ph = inp.placeholder as Text;
                if (ph != null && IsEnglishSearchPlaceholder(ph.text))
                {
                    ph.text = searchRu;
                }
            }
        }

        private static bool IsEnglishSearchPlaceholder(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            string t = s.Trim();
            return string.Equals(t, "Search...", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "Search", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "Filter...", StringComparison.OrdinalIgnoreCase)
                || string.Equals(t, "Search recipes...", StringComparison.OrdinalIgnoreCase);
        }

        private static void PostfixInventoryGuiShow()
        {
            if (!Plugin.IsRussian() || InventoryGui.instance == null)
            {
                return;
            }

            int id = InventoryGui.instance.GetInstanceID();
            if (_cleanedInvSearchId == id)
            {
                return;
            }

            TranslateSearchPlaceholders(InventoryGui.instance.transform);
            _cleanedInvSearchId = id;
        }

        private static void PostfixAaaCreatePaginator()
        {
            if (!Plugin.IsRussian())
            {
                return;
            }

            try
            {
                TMP_InputField inp = _aaaSearchInputField != null ? _aaaSearchInputField.GetValue(null) as TMP_InputField : null;
                if (inp != null && inp.placeholder is TMP_Text ph && IsEnglishSearchPlaceholder(ph.text))
                {
                    ph.text = GetRep("Search...", "Поиск...");
                }
            }
            catch
            {
                // Не прерываем создание панели
            }
        }

        private static void PostfixVneiSearchUi(object __instance)
        {
            if (__instance == null || !Plugin.IsRussian())
            {
                return;
            }

            try
            {
                InputField inp = _vneiSearchInputField != null ? _vneiSearchInputField.GetValue(__instance) as InputField : null;
                if (inp != null && inp.placeholder is Text ph && IsEnglishSearchPlaceholder(ph.text))
                {
                    ph.text = GetRep("Search...", "Поиск...");
                }
                Component comp = __instance as Component;
                if (comp != null)
                {
                    TranslateSearchPlaceholders(comp.transform);
                }
            }
            catch
            {
                // Пропускаем
            }
        }

        // ==================== Баги №9 и №17: AzuHoverStats ====================

        private static void ExpandHoverStatText(TMP_Text tmp)
        {
            if (tmp == null) return;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.overflowMode = TextOverflowModes.Overflow;
            RectTransform rt = tmp.rectTransform;
            if (rt != null && rt.sizeDelta.x < 380f)
            {
                rt.sizeDelta = new Vector2(380f, rt.sizeDelta.y);
            }
        }

        private static void PostfixAzuHoverPieceString()
        {
            Hud hud = Hud.instance;
            if (hud == null || hud.m_pieceHealthRoot == null)
            {
                return;
            }

            int hid = hud.m_pieceHealthRoot.GetInstanceID();
            if (_expandedHoverStatsHudId != hid || _cachedHoverHealthTmp == null || _cachedHoverIntegrityTmp == null)
            {
                _expandedHoverStatsHudId = hid;
                Transform hTr = hud.m_pieceHealthRoot.Find("_HealthText");
                Transform iTr = hud.m_pieceHealthRoot.Find("_IntegrityText");
                _cachedHoverHealthTmp = hTr != null ? hTr.GetComponent<TMP_Text>() : null;
                _cachedHoverIntegrityTmp = iTr != null ? iTr.GetComponent<TMP_Text>() : null;
            }

            ExpandHoverStatText(_cachedHoverHealthTmp);
            ExpandHoverStatText(_cachedHoverIntegrityTmp);
        }

        private static readonly Regex TimeHoursRegex = new Regex(@"(\d{1,2})h(?=\s|$|\))", RegexOptions.Compiled);
        private static readonly Regex TimeMinsRegex = new Regex(@"(\d{1,2})m(?=\s|$|\))", RegexOptions.Compiled);
        private static readonly Regex TimeSecsRegex = new Regex(@"(\d{1,2})s(?=\s|$|\))", RegexOptions.Compiled);

        private static string ReplaceLatinTimeSuffixes(string input)
        {
            if (string.IsNullOrEmpty(input)) return input;
            string s = TimeHoursRegex.Replace(input, "$1ч");
            s = TimeMinsRegex.Replace(s, "$1м");
            s = TimeSecsRegex.Replace(s, "$1с");
            return s;
        }

        private static void PostfixAzuHoverTimeCalc(ref string __result)
        {
            if (!Plugin.IsRussian() || string.IsNullOrEmpty(__result))
            {
                return;
            }

            __result = ReplaceLatinTimeSuffixes(__result);
        }

        private static void PostfixAzuHoverBeehiveString(ref string __result)
        {
            if (!Plugin.IsRussian() || string.IsNullOrEmpty(__result))
            {
                return;
            }

            string s = ReplaceLatinTimeSuffixes(__result);
            s = s.Replace("Мед заполнено:", "Мёд:");
            s = s.Replace("Мёд заполнено:", "Мёд:");
            s = s.Replace("Мед готово! Ожидание обновления игрой...", "Мёд готов! Ожидание обновления...");
            s = s.Replace("Мёд готово! Ожидание обновления игрой...", "Мёд готов! Ожидание обновления...");
            s = s.Replace("Мед готов! Ожидание обновления...", "Мёд готов! Ожидание обновления...");
            s = s.Replace("След. (прибл.) Мед: ", "След. мёд: ~");
            s = s.Replace("След. (прибл.) Мёд: ", "След. мёд: ~");
            s = s.Replace("След. Мед: ", "След. мёд: ~");
            s = s.Replace("След. Мёд: ", "След. мёд: ~");
            __result = s;
        }

        // ==================== Баг №18: AdvancedTerrainModifiers ====================

        private static void PrefixTerrainToolsSetDescription(ref string description)
        {
            if (string.IsNullOrEmpty(description) || !Plugin.IsRussian())
            {
                return;
            }

            string ru;
            if (TerrainToolDescriptionsRu.TryGetValue(description, out ru))
            {
                description = ru;
            }
        }

        private static void PostfixTerrainToolsFixVanilla()
        {
            if (!Plugin.IsRussian())
            {
                return;
            }

            TranslateExistingTerrainPieces();
        }

        private static void TranslateExistingTerrainPieces()
        {
            if (!Plugin.IsRussian() || ZNetScene.instance == null)
            {
                return;
            }

            string[] names = new[] { "mud_road_v2", "raise_v2", "paved_road_v2", "cultivate_v2", "replant_v2" };
            for (int i = 0; i < names.Length; i++)
            {
                try
                {
                    GameObject go = ZNetScene.instance.GetPrefab(names[i]);
                    if (go == null) continue;
                    Piece piece = go.GetComponent<Piece>();
                    if (piece == null || string.IsNullOrEmpty(piece.m_description)) continue;
                    string ru;
                    if (TerrainToolDescriptionsRu.TryGetValue(piece.m_description, out ru))
                    {
                        piece.m_description = ru;
                    }
                }
                catch
                {
                    // Пропускаем ещё не загруженный префаб
                }
            }
        }

        // ==================== Баг №20: XPortalNetworks ====================

        private static readonly string[] XPortalHideNames = new[]
        {
            "XPortalNetworks_NetworkAssignHeader",
            "XPortalNetworks_NetworkAssignDropdown",
            "XPortalNetworks_NetworkAssignListNavHint",
            "XPortalNetworks_DestinationNetworkHeader",
            "XPortalNetworks_DestinationNetworkDropdown",
            "XPortalNetworks_DestinationNetworkListNavHint",
            "XPortalNetworks_PrivatePortalHeader",
            "XPortalNetworks_PrivatePortalCheckbox",
            "XPortalNetworks_DefaultPortalHeader",
            "XPortalNetworks_DefaultPortalCheckbox"
        };

        private static readonly string[] XPortalShiftGroup1 = new[]
        {
            "XPortalNetworks_NameHeader",
            "XPortalNetworks_NameInput"
        };

        private static readonly string[] XPortalShiftGroup2 = new[]
        {
            "XPortalNetworks_DestinationHeader",
            "XPortalNetworks_DestinationDropdown",
            "XPortalNetworks_DestinationGamepadHint",
            "XPortalNetworks_PingMapButton"
        };

        private static void PostfixXPortalInitUi(object __instance)
        {
            ApplyXPortalUiPolish(__instance);
        }

        private static void PostfixXPortalShow(object __instance)
        {
            ApplyXPortalUiPolish(__instance);
            FixXPortalDropdownUnits(__instance);
        }

        private static void PostfixXPortalConfigure(object __instance)
        {
            ApplyXPortalUiPolish(__instance);
            FixXPortalDropdownUnits(__instance);
        }

        private static void PostfixXPortalPopulateDropdown(object __instance)
        {
            FixXPortalDropdownUnits(__instance);
        }

        private static string ReplaceXPortalDistanceUnits(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return text;
            }

            string res = text.Replace(" km)", " км)").Replace(" m)", " м)");
            if (res.EndsWith(" km", StringComparison.Ordinal))
            {
                res = res.Substring(0, res.Length - 3) + " км";
            }
            else if (res.EndsWith(" m", StringComparison.Ordinal))
            {
                res = res.Substring(0, res.Length - 2) + " м";
            }
            return res;
        }

        private static void FixXPortalDropdownUnits(object panelInstance)
        {
            if (panelInstance == null || !Plugin.IsRussian() || _xportalDestDropdownField == null)
            {
                return;
            }

            try
            {
                Dropdown dd = _xportalDestDropdownField.GetValue(panelInstance) as Dropdown;
                if (dd == null) return;

                bool changed = false;
                if (dd.options != null)
                {
                    for (int i = 0; i < dd.options.Count; i++)
                    {
                        Dropdown.OptionData opt = dd.options[i];
                        if (opt == null || string.IsNullOrEmpty(opt.text)) continue;
                        string next = ReplaceXPortalDistanceUnits(opt.text);
                        if (!string.Equals(next, opt.text, StringComparison.Ordinal))
                        {
                            opt.text = next;
                            changed = true;
                        }
                    }
                }

                if (dd.captionText != null && !string.IsNullOrEmpty(dd.captionText.text))
                {
                    string nextCaption = ReplaceXPortalDistanceUnits(dd.captionText.text);
                    if (!string.Equals(nextCaption, dd.captionText.text, StringComparison.Ordinal))
                    {
                        dd.captionText.text = nextCaption;
                    }
                }

                if (changed)
                {
                    dd.RefreshShownValue();
                }
            }
            catch (Exception ex)
            {
                if (!_xportalErrorLogged && _log != null)
                {
                    _xportalErrorLogged = true;
                    _log.LogWarning("XPortalNetworks dropdown units patch warning: " + ex.Message);
                }
            }
        }

        private static bool HasOnlyGlobalNetwork()
        {
            try
            {
                if (_xportalCustomNetworksActiveField != null)
                {
                    IDictionary dict = _xportalCustomNetworksActiveField.GetValue(null) as IDictionary;
                    if (dict != null && dict.Count > 0)
                    {
                        return false;
                    }
                }

                return true;
            }
            catch
            {
                return true;
            }
        }

        private static void SaveOrigPos(Transform root, string childName)
        {
            if (_xportalOrigPositions.ContainsKey(childName)) return;
            Transform t = root.Find(childName);
            RectTransform rt = t as RectTransform;
            if (rt != null)
            {
                _xportalOrigPositions[childName] = rt.anchoredPosition;
            }
        }

        private static void RestoreOrShift(Transform root, string childName, float deltaY)
        {
            Vector2 orig;
            if (!_xportalOrigPositions.TryGetValue(childName, out orig)) return;
            Transform t = root.Find(childName);
            RectTransform rt = t as RectTransform;
            if (rt != null)
            {
                rt.anchoredPosition = new Vector2(orig.x, orig.y + deltaY);
            }
        }

        private static void ApplyXPortalUiPolish(object panelInstance)
        {
            if (panelInstance == null)
            {
                return;
            }

            try
            {
                GameObject panelGo = _xportalMainPanelField != null
                    ? _xportalMainPanelField.GetValue(panelInstance) as GameObject
                    : null;
                if (panelGo == null)
                {
                    panelGo = GameObject.Find("XPortalNetworks_MainPanel");
                }
                if (panelGo == null)
                {
                    return;
                }

                Transform root = panelGo.transform;
                RectTransform panelRt = panelGo.GetComponent<RectTransform>();
                if (panelRt != null && _xportalOrigPanelHeight < 0f)
                {
                    _xportalOrigPanelHeight = panelRt.sizeDelta.y;
                }

                if (Plugin.IsRussian())
                {
                    // 1) Короткий перевод кнопки Ping -> "На карте"
                    Transform pingBtn = root.Find("XPortalNetworks_PingMapButton");
                    if (pingBtn != null)
                    {
                        TMP_Text[] pTmps = pingBtn.GetComponentsInChildren<TMP_Text>(true);
                        for (int i = 0; i < pTmps.Length; i++) pTmps[i].text = "На карте";
                        Text[] pTxts = pingBtn.GetComponentsInChildren<Text>(true);
                        for (int i = 0; i < pTxts.Length; i++) pTxts[i].text = "На карте";
                    }

                    // 2) Заголовок "По умолчанию" (если видим при кастомных сетях)
                    Transform defHdr = root.Find("XPortalNetworks_DefaultPortalHeader");
                    if (defHdr != null)
                    {
                        TMP_Text dt = defHdr.GetComponent<TMP_Text>();
                        if (dt != null)
                        {
                            dt.text = "По умолчанию";
                            dt.overflowMode = TextOverflowModes.Overflow;
                        }
                        Text dLegacy = defHdr.GetComponent<Text>();
                        if (dLegacy != null)
                        {
                            dLegacy.text = "По умолчанию";
                        }
                    }

                    // 3) Короткий заголовок окна и подписи цели
                    Transform titleHdr = root.Find("XPortalNetworks_PanelHeader");
                    if (titleHdr != null)
                    {
                        TMP_Text tt = titleHdr.GetComponent<TMP_Text>();
                        if (tt != null) tt.text = "Настройка портала";
                        Text tLegacy = titleHdr.GetComponent<Text>();
                        if (tLegacy != null) tLegacy.text = "Настройка портала";
                    }
                    Transform destHdr = root.Find("XPortalNetworks_DestinationHeader");
                    if (destHdr != null)
                    {
                        TMP_Text dt = destHdr.GetComponent<TMP_Text>();
                        if (dt != null) dt.text = "Куда";
                        Text dLegacy = destHdr.GetComponent<Text>();
                        if (dLegacy != null) dLegacy.text = "Куда";
                    }
                }

                // Сохраняем исходные позиции до сдвига
                for (int i = 0; i < XPortalShiftGroup1.Length; i++) SaveOrigPos(root, XPortalShiftGroup1[i]);
                for (int i = 0; i < XPortalShiftGroup2.Length; i++) SaveOrigPos(root, XPortalShiftGroup2[i]);
                SaveOrigPos(root, "XPortalNetworks_NetworkAssignHeader");
                SaveOrigPos(root, "XPortalNetworks_DestinationNetworkHeader");
                SaveOrigPos(root, "XPortalNetworks_PrivatePortalHeader");
                SaveOrigPos(root, "XPortalNetworks_DefaultPortalHeader");

                bool compact = HasOnlyGlobalNetwork();
                for (int i = 0; i < XPortalHideNames.Length; i++)
                {
                    Transform h = root.Find(XPortalHideNames[i]);
                    if (h != null) h.gameObject.SetActive(!compact);
                }

                if (compact)
                {
                    Vector2 netOrig;
                    Vector2 nameOrig;
                    Vector2 dstNetOrig;
                    Vector2 dstOrig;
                    Vector2 privOrig;
                    Vector2 defOrig;

                    float shift1 = 0f;
                    if (_xportalOrigPositions.TryGetValue("XPortalNetworks_NetworkAssignHeader", out netOrig)
                        && _xportalOrigPositions.TryGetValue("XPortalNetworks_NameHeader", out nameOrig))
                    {
                        shift1 = Mathf.Max(0f, netOrig.y - nameOrig.y);
                    }

                    float shift2 = shift1;
                    if (_xportalOrigPositions.TryGetValue("XPortalNetworks_DestinationNetworkHeader", out dstNetOrig)
                        && _xportalOrigPositions.TryGetValue("XPortalNetworks_DestinationHeader", out dstOrig))
                    {
                        shift2 = shift1 + Mathf.Max(0f, dstNetOrig.y - dstOrig.y);
                    }

                    float bottomCollapse = 0f;
                    if (_xportalOrigPositions.TryGetValue("XPortalNetworks_DestinationHeader", out dstOrig)
                        && _xportalOrigPositions.TryGetValue("XPortalNetworks_DefaultPortalHeader", out defOrig))
                    {
                        bottomCollapse = Mathf.Max(0f, dstOrig.y - defOrig.y);
                    }
                    else if (_xportalOrigPositions.TryGetValue("XPortalNetworks_PrivatePortalHeader", out privOrig)
                        && _xportalOrigPositions.TryGetValue("XPortalNetworks_DefaultPortalHeader", out defOrig))
                    {
                        bottomCollapse = Mathf.Max(0f, (privOrig.y - defOrig.y) * 2f);
                    }

                    for (int i = 0; i < XPortalShiftGroup1.Length; i++) RestoreOrShift(root, XPortalShiftGroup1[i], shift1);
                    for (int i = 0; i < XPortalShiftGroup2.Length; i++) RestoreOrShift(root, XPortalShiftGroup2[i], shift2);

                    if (panelRt != null && _xportalOrigPanelHeight > 0f)
                    {
                        float totalCollapse = shift2 + bottomCollapse;
                        panelRt.sizeDelta = new Vector2(panelRt.sizeDelta.x, Mathf.Max(235f, _xportalOrigPanelHeight - totalCollapse));
                    }

                    _xportalLayoutCompacted = true;
                }
                else if (_xportalLayoutCompacted)
                {
                    for (int i = 0; i < XPortalShiftGroup1.Length; i++) RestoreOrShift(root, XPortalShiftGroup1[i], 0f);
                    for (int i = 0; i < XPortalShiftGroup2.Length; i++) RestoreOrShift(root, XPortalShiftGroup2[i], 0f);
                    if (panelRt != null && _xportalOrigPanelHeight > 0f)
                    {
                        panelRt.sizeDelta = new Vector2(panelRt.sizeDelta.x, _xportalOrigPanelHeight);
                    }
                    _xportalLayoutCompacted = false;
                }
            }
            catch (Exception ex)
            {
                if (!_xportalErrorLogged && _log != null)
                {
                    _xportalErrorLogged = true;
                    _log.LogWarning("XPortalNetworks UI polish warning: " + ex.Message);
                }
            }
        }
    }
}
