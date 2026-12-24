using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace ValheimRuCloudBridge
{
    /// <summary>
    /// Улучшение поведения VNEI в режиме ShowOnlyKnown:
    /// 1) Неоткрытые предметы не пропадают из сетки поиска SearchUI (видны все предметы игры).
    /// 2) Неоткрытые предметы и их рецепты/ингредиенты остаются замаскированы ("Неизвестный предмет" / "Неизвестный рецепт").
    /// 3) У открытых предметов учитываются также Player.m_knownRecipes, а крафты/переработка отображаются выше таблиц дропа.
    /// 4) Предоставляет ForceRefreshVnei() для мгновенного обновления кэша и UI VNEI после чтения стола картографа.
    /// </summary>
    internal static class VneiKnownPatch
    {
        private static ManualLogSource _log;
        private static bool _patched;

        private static Type _vneiPluginType;
        private static Type _vneiIndexingType;
        private static Type _vneiItemType;
        private static Type _vneiRecipeInfoType;
        private static Type _vneiSearchUiType;
        private static Type _vneiRecipeUiType;
        private static Type _vneiRecipeScrollType;
        private static Type _vneiDisplayItemType;

        private static PropertyInfo _showOnlyKnownProp;
        private static FieldInfo _indexingKnownCountField;
        private static MethodInfo _indexingUpdateKnownMethod;

        private static FieldInfo _itemPreLocalizeNameField;
        private static PropertyInfo _itemIsKnownProp;
        private static PropertyInfo _itemIsSelfKnownProp;

        private static PropertyInfo _recipeIsSelfKnownProp;
        private static PropertyInfo _recipeStationsProp;
        private static PropertyInfo _recipeIngredientsProp;
        private static PropertyInfo _recipeResultsProp;

        private static FieldInfo _listItemIsActiveField;
        private static FieldInfo _displayItemField;
        private static FieldInfo _displayBaseUiField;
        private static MethodInfo _baseUiShowRecipeMethod;

        private static FieldInfo _recipeUiCurrentItemField;
        private static FieldInfo _recipeUiInfoNameField;
        private static FieldInfo _recipeUiInfoDescField;
        private static FieldInfo _recipeUiStationListField;
        private static MethodInfo _recipeUiSetItemMethod;

        private static MethodInfo _stationListClearMethod;
        private static MethodInfo _stationListUpdateButtonsMethod;

        private static FieldInfo _recipeScrollRecipesField;
        private static MethodInfo _recipeScrollClearMethod;
        private static MethodInfo _recipeScrollSetTitleMethod;
        private static MethodInfo _recipeScrollUpdateHiddenMethod;

        private static MethodInfo _searchUiUpdateFiltersMethod;
        private static MethodInfo _searchUiUpdateSearchMethod;

        private static FieldInfo _playerKnownRecipesField;
        private static FieldInfo _playerKnownMaterialField;

        private static FieldInfo _partItemField;
        private static FieldInfo _amountChanceField;

        public static void Init(Harmony harmony, ManualLogSource log)
        {
            _log = log ?? _log;
            if (harmony == null || _patched)
            {
                return;
            }

            try
            {
                _vneiPluginType = Plugin.FindTypeAcrossAssemblies("VNEI.Plugin");
                _vneiIndexingType = Plugin.FindTypeAcrossAssemblies("VNEI.Logic.Indexing");
                _vneiItemType = Plugin.FindTypeAcrossAssemblies("VNEI.Logic.Item");
                _vneiRecipeInfoType = Plugin.FindTypeAcrossAssemblies("VNEI.Logic.RecipeInfo");
                _vneiSearchUiType = Plugin.FindTypeAcrossAssemblies("VNEI.UI.SearchUI");
                _vneiRecipeUiType = Plugin.FindTypeAcrossAssemblies("VNEI.UI.RecipeUI");
                _vneiRecipeScrollType = Plugin.FindTypeAcrossAssemblies("VNEI.UI.RecipeScroll");
                _vneiDisplayItemType = Plugin.FindTypeAcrossAssemblies("VNEI.UI.DisplayItem");

                if (_vneiPluginType == null || _vneiIndexingType == null || _vneiItemType == null || _vneiSearchUiType == null)
                {
                    return;
                }

                BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

                _showOnlyKnownProp = _vneiPluginType.GetProperty("ShowOnlyKnown", all);
                _indexingKnownCountField = _vneiIndexingType.GetField("currentKnownCount", all);
                _indexingUpdateKnownMethod = _vneiIndexingType.GetMethod("UpdateKnown", all);

                _itemPreLocalizeNameField = _vneiItemType.GetField("preLocalizeName", all);
                _itemIsKnownProp = _vneiItemType.GetProperty("IsKnown", all);
                _itemIsSelfKnownProp = _vneiItemType.GetProperty("IsSelfKnown", all);

                if (_vneiRecipeInfoType != null)
                {
                    _recipeIsSelfKnownProp = _vneiRecipeInfoType.GetProperty("IsSelfKnown", all);
                    _recipeStationsProp = _vneiRecipeInfoType.GetProperty("Stations", all);
                    _recipeIngredientsProp = _vneiRecipeInfoType.GetProperty("Ingredients", all);
                    _recipeResultsProp = _vneiRecipeInfoType.GetProperty("Results", all);
                }

                Type partType = Plugin.FindTypeAcrossAssemblies("VNEI.Logic.Part");
                if (partType != null)
                {
                    _partItemField = partType.GetField("item", all);
                }

                Type amountType = Plugin.FindTypeAcrossAssemblies("VNEI.Logic.Amount");
                if (amountType != null)
                {
                    _amountChanceField = amountType.GetField("chance", all);
                }

                Type listItemType = _vneiSearchUiType.GetNestedType("ListItem", all);
                if (listItemType != null)
                {
                    _listItemIsActiveField = listItemType.GetField("isActive", all);
                }

                _searchUiUpdateFiltersMethod = _vneiSearchUiType.GetMethod("UpdateFilters", all);
                _searchUiUpdateSearchMethod = _vneiSearchUiType.GetMethod("UpdateSearch", all, null, new[] { typeof(bool) }, null);

                if (_vneiDisplayItemType != null)
                {
                    _displayItemField = _vneiDisplayItemType.GetField("item", all);
                    _displayBaseUiField = _vneiDisplayItemType.GetField("baseUI", all);
                }

                Type baseUiType = Plugin.FindTypeAcrossAssemblies("VNEI.UI.BaseUI");
                if (baseUiType != null)
                {
                    _baseUiShowRecipeMethod = baseUiType.GetMethod("ShowRecipe", all, null, new[] { _vneiItemType, typeof(bool) }, null);
                }

                if (_vneiRecipeUiType != null)
                {
                    _recipeUiCurrentItemField = _vneiRecipeUiType.GetField("currentItem", all);
                    _recipeUiInfoNameField = _vneiRecipeUiType.GetField("infoName", all);
                    _recipeUiInfoDescField = _vneiRecipeUiType.GetField("infoDescription", all);
                    _recipeUiStationListField = _vneiRecipeUiType.GetField("craftingStationList", all);
                    _recipeUiSetItemMethod = _vneiRecipeUiType.GetMethod("SetItem", all, null, new[] { _vneiItemType }, null);
                }

                Type stationListType = Plugin.FindTypeAcrossAssemblies("VNEI.UI.CraftingStationList");
                if (stationListType != null)
                {
                    _stationListClearMethod = stationListType.GetMethod("ClearStations", all, null, Type.EmptyTypes, null);
                    _stationListUpdateButtonsMethod = stationListType.GetMethod("UpdateButtons", all, null, Type.EmptyTypes, null);
                }

                if (_vneiRecipeScrollType != null)
                {
                    _recipeScrollRecipesField = _vneiRecipeScrollType.GetField("recipes", all);
                    _recipeScrollClearMethod = _vneiRecipeScrollType.GetMethod("Clear", all, null, Type.EmptyTypes, null);
                    _recipeScrollSetTitleMethod = _vneiRecipeScrollType.GetMethod("SetTitle", all, null, new[] { typeof(string) }, null);
                    _recipeScrollUpdateHiddenMethod = _vneiRecipeScrollType.GetMethod("UpdateHidden", all);
                }

                _playerKnownRecipesField = AccessTools.Field(typeof(Player), "m_knownRecipes");
                _playerKnownMaterialField = AccessTools.Field(typeof(Player), "m_knownMaterial");

                // 1) Не выбрасывать неоткрытые предметы из сетки поиска SearchUI
                PatchSearchUiKeepUnknown(harmony, all);

                // 2) Учитывать m_knownRecipes при расчёте Item.UpdateSelfKnown и RecipeInfo.CalcSelfKnown
                MethodInfo updateSelfKnown = _vneiItemType.GetMethod("UpdateSelfKnown", all);
                if (updateSelfKnown != null)
                {
                    harmony.Patch(updateSelfKnown, postfix: new HarmonyMethod(typeof(VneiKnownPatch), nameof(PostfixItemUpdateSelfKnown)));
                }

                if (_vneiRecipeInfoType != null)
                {
                    MethodInfo calcSelfKnown = _vneiRecipeInfoType.GetMethod("CalcSelfKnown", all);
                    if (calcSelfKnown != null)
                    {
                        harmony.Patch(calcSelfKnown, postfix: new HarmonyMethod(typeof(VneiKnownPatch), nameof(PostfixRecipeCalcSelfKnown)));
                    }
                }

                // 3) Разрешить клик по неоткрытому предмету в сетке поиска, чтобы показать заглушку "Неизвестный рецепт"
                if (_vneiDisplayItemType != null)
                {
                    MethodInfo onClick = _vneiDisplayItemType.GetMethod("OnPointerClick", all);
                    if (onClick != null)
                    {
                        harmony.Patch(onClick, prefix: new HarmonyMethod(typeof(VneiKnownPatch), nameof(PrefixDisplayItemClick)));
                    }
                }

                // 4) Маскировка заголовка/описания неизвестного предмета в RecipeUI
                if (_recipeUiSetItemMethod != null)
                {
                    harmony.Patch(_recipeUiSetItemMethod, postfix: new HarmonyMethod(typeof(VneiKnownPatch), nameof(PostfixRecipeUiSetItem)));
                }

                // 5) Скрытие рецептов неизвестного предмета + сортировка крафтов выше дропа для открытых предметов
                if (_vneiRecipeScrollType != null)
                {
                    MethodInfo setRecipes = _vneiRecipeScrollType.GetMethod("SetRecipes", all);
                    if (setRecipes != null)
                    {
                        harmony.Patch(
                            setRecipes,
                            prefix: new HarmonyMethod(typeof(VneiKnownPatch), nameof(PrefixRecipeScrollSetRecipes)),
                            postfix: new HarmonyMethod(typeof(VneiKnownPatch), nameof(PostfixRecipeScrollSetRecipes)));
                    }
                }

                _patched = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked VneiKnownPatch (keep all items in SearchUI, mask unknown recipes, crafts before drops).");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("VneiKnownPatch init skipped: " + ex.Message);
                }
            }
        }

        private static void PatchSearchUiKeepUnknown(Harmony harmony, BindingFlags all)
        {
            Type compilerClass = _vneiSearchUiType.GetNestedType("<>c", all);
            if (compilerClass == null)
            {
                return;
            }

            HarmonyMethod prefix = new HarmonyMethod(typeof(VneiKnownPatch), nameof(PrefixSearchKeepAllActive));
            MethodInfo[] methods = compilerClass.GetMethods(all);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.ReturnType != typeof(bool))
                {
                    continue;
                }

                // В VNEI 0.17.x лямбды <UpdateSearch>b__18_0 и b__18_1 фильтруют listItem.isActive && listItem.item.IsKnown.
                // Лямбда b__18_2 используется в OrderBy (!listItem.item.IsKnown) - её оставляем, чтобы открытые шли выше.
                if (m.Name.IndexOf("<UpdateSearch>b__18_0", StringComparison.Ordinal) >= 0
                    || m.Name.IndexOf("<UpdateSearch>b__18_1", StringComparison.Ordinal) >= 0)
                {
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType.Name == "ListItem")
                    {
                        harmony.Patch(m, prefix: prefix);
                    }
                }
            }
        }

        private static bool IsShowOnlyKnownEnabled()
        {
            try
            {
                return _showOnlyKnownProp != null && (bool)_showOnlyKnownProp.GetValue(null, null);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsItemKnown(object item)
        {
            if (item == null || _itemIsKnownProp == null)
            {
                return true;
            }

            try
            {
                return (bool)_itemIsKnownProp.GetValue(item, null);
            }
            catch
            {
                return true;
            }
        }

        private static bool IsItemSelfKnown(object item)
        {
            if (item == null || _itemIsSelfKnownProp == null)
            {
                return false;
            }

            try
            {
                return (bool)_itemIsSelfKnownProp.GetValue(item, null);
            }
            catch
            {
                return false;
            }
        }

        private static bool PrefixSearchKeepAllActive(object __0, ref bool __result)
        {
            if (__0 == null || _listItemIsActiveField == null)
            {
                return true;
            }

            try
            {
                __result = (bool)_listItemIsActiveField.GetValue(__0);
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static void PostfixItemUpdateSelfKnown(object __instance)
        {
            if (__instance == null || !IsShowOnlyKnownEnabled() || _itemIsSelfKnownProp == null || _itemPreLocalizeNameField == null)
            {
                return;
            }

            try
            {
                if (IsItemSelfKnown(__instance))
                {
                    return;
                }

                Player player = Player.m_localPlayer;
                if (player == null)
                {
                    return;
                }

                string preName = _itemPreLocalizeNameField.GetValue(__instance) as string;
                if (string.IsNullOrEmpty(preName))
                {
                    return;
                }

                HashSet<string> knownRecipes = _playerKnownRecipesField != null
                    ? _playerKnownRecipesField.GetValue(player) as HashSet<string>
                    : null;
                if (knownRecipes != null && knownRecipes.Contains(preName))
                {
                    _itemIsSelfKnownProp.SetValue(__instance, true, null);
                }
            }
            catch
            {
                // Не прерываем пересчёт VNEI
            }
        }

        private static void PostfixRecipeCalcSelfKnown(object __instance, ref bool __result)
        {
            if (__result || __instance == null || !IsShowOnlyKnownEnabled())
            {
                return;
            }

            try
            {
                Player player = Player.m_localPlayer;
                if (player == null)
                {
                    return;
                }

                HashSet<string> knownRecipes = _playerKnownRecipesField != null
                    ? _playerKnownRecipesField.GetValue(player) as HashSet<string>
                    : null;
                HashSet<string> knownMaterials = _playerKnownMaterialField != null
                    ? _playerKnownMaterialField.GetValue(player) as HashSet<string>
                    : null;

                // Если результат рецепта явно открыт игроком в m_knownRecipes или m_knownMaterial,
                // рецепт крафта/переплавки должен быть виден даже если у станции в VNEI нестандартный ключ.
                IDictionary results = _recipeResultsProp != null ? _recipeResultsProp.GetValue(__instance, null) as IDictionary : null;
                if (results != null && results.Count > 0)
                {
                    foreach (DictionaryEntry entry in results)
                    {
                        IList parts = entry.Value as IList;
                        if (parts == null) continue;
                        for (int i = 0; i < parts.Count; i++)
                        {
                            object item = _partItemField != null ? _partItemField.GetValue(parts[i]) : null;
                            if (item == null) continue;
                            string preName = _itemPreLocalizeNameField != null ? _itemPreLocalizeNameField.GetValue(item) as string : null;
                            if (!string.IsNullOrEmpty(preName))
                            {
                                if ((knownRecipes != null && knownRecipes.Contains(preName))
                                    || (knownMaterials != null && knownMaterials.Contains(preName)))
                                {
                                    __result = true;
                                    return;
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Пропускаем нестандартный рецепт
            }
        }

        private static bool PrefixDisplayItemClick(object __instance, PointerEventData eventData)
        {
            if (__instance == null || eventData == null || !IsShowOnlyKnownEnabled())
            {
                return true;
            }

            try
            {
                if (eventData.button != PointerEventData.InputButton.Left)
                {
                    return true;
                }

                object item = _displayItemField != null ? _displayItemField.GetValue(__instance) : null;
                if (item == null || IsItemKnown(item))
                {
                    return true;
                }

                // Открываем карточку только для ячеек сетки поиска SearchUI (не для замаскированных "?" внутри чужих рецептов)
                Component comp = __instance as Component;
                if (comp == null || _vneiSearchUiType == null)
                {
                    return true;
                }

                Component parentSearch = comp.GetComponentInParent(_vneiSearchUiType);
                if (parentSearch == null)
                {
                    return true;
                }

                object baseUi = _displayBaseUiField != null ? _displayBaseUiField.GetValue(__instance) : null;
                if (baseUi != null && _baseUiShowRecipeMethod != null)
                {
                    _baseUiShowRecipeMethod.Invoke(baseUi, new[] { item, (object)true });
                    return false;
                }
            }
            catch
            {
                // Возвращаем штатное поведение клика
            }

            return true;
        }

        private static void PostfixRecipeUiSetItem(object __instance, object item)
        {
            if (__instance == null || item == null || !IsShowOnlyKnownEnabled())
            {
                return;
            }

            try
            {
                if (IsItemKnown(item))
                {
                    return;
                }

                Text infoName = _recipeUiInfoNameField != null ? _recipeUiInfoNameField.GetValue(__instance) as Text : null;
                if (infoName != null)
                {
                    infoName.text = "Неизвестный предмет";
                }

                Text infoDesc = _recipeUiInfoDescField != null ? _recipeUiInfoDescField.GetValue(__instance) as Text : null;
                if (infoDesc != null)
                {
                    infoDesc.text = "Неизвестный рецепт. Откройте этот предмет, его материалы или прочитайте стол картографа.";
                }

                // Скрываем список станций (Кузница, Верстак и т.д.), чтобы не было спойлера для неизвестного предмета
                object stationList = _recipeUiStationListField != null ? _recipeUiStationListField.GetValue(__instance) : null;
                if (stationList != null)
                {
                    if (_stationListClearMethod != null)
                    {
                        _stationListClearMethod.Invoke(stationList, null);
                    }
                    if (_stationListUpdateButtonsMethod != null)
                    {
                        _stationListUpdateButtonsMethod.Invoke(stationList, null);
                    }
                }
            }
            catch
            {
                // Не прерываем отрисовку RecipeUI
            }
        }

        private static void PrefixRecipeScrollSetRecipes(object targetItem, ref IEnumerable newRecipes)
        {
            if (targetItem == null || newRecipes == null || !IsShowOnlyKnownEnabled())
            {
                return;
            }

            try
            {
                if (!IsItemKnown(targetItem))
                {
                    // Неоткрытый предмет: полностью скрываем его рецепты и ингредиенты
                    newRecipes = Array.CreateInstance(_vneiRecipeInfoType, 0);
                    return;
                }

                // Открытый предмет: оставляем только известные рецепты (убираем спойлерные закрытые рецепты).
                // Если все рецепты оказались закрыты, оставляем исходный набор как безопасный фолбэк для уже открытого предмета.
                List<object> allValid = new List<object>();
                List<object> filtered = new List<object>();
                foreach (object r in newRecipes)
                {
                    if (r == null) continue;
                    allValid.Add(r);
                    bool known = _recipeIsSelfKnownProp != null && (bool)_recipeIsSelfKnownProp.GetValue(r, null);
                    if (known)
                    {
                        filtered.Add(r);
                    }
                }

                List<object> chosen = filtered.Count > 0 ? filtered : allValid;
                Array typedArr = Array.CreateInstance(_vneiRecipeInfoType, chosen.Count);
                for (int i = 0; i < chosen.Count; i++)
                {
                    typedArr.SetValue(chosen[i], i);
                }
                newRecipes = typedArr;
            }
            catch
            {
                // Оставляем исходный список
            }
        }

        private static void PostfixRecipeScrollSetRecipes(object __instance, object targetItem)
        {
            if (__instance == null || targetItem == null)
            {
                return;
            }

            try
            {
                if (IsShowOnlyKnownEnabled() && !IsItemKnown(targetItem))
                {
                    if (_recipeScrollSetTitleMethod != null)
                    {
                        _recipeScrollSetTitleMethod.Invoke(__instance, new object[] { "Неизвестный рецепт" });
                    }
                    return;
                }

                IList recipes = _recipeScrollRecipesField != null ? _recipeScrollRecipesField.GetValue(__instance) as IList : null;
                if (recipes == null || recipes.Count <= 1)
                {
                    return;
                }

                // Сортируем: сначала крафты/переплавка/стройка (со станцией и без вероятностного дропа),
                // затем рецепты без станции со 100% выходом, и только в конце таблицы дропа (< 100% шанс).
                List<object> sorted = new List<object>(recipes.Count);
                for (int i = 0; i < recipes.Count; i++)
                {
                    sorted.Add(recipes[i]);
                }

                sorted.Sort(CompareRecipesCraftsFirst);

                // Обязательно очищаем уже заспавненные строки rows (Clear()), иначе старые RectTransform
                // останутся на прежних posY и визуальный порядок не обновится.
                if (_recipeScrollClearMethod != null)
                {
                    _recipeScrollClearMethod.Invoke(__instance, null);
                }
                else
                {
                    recipes.Clear();
                }

                for (int i = 0; i < sorted.Count; i++)
                {
                    recipes.Add(sorted[i]);
                }

                if (_recipeScrollUpdateHiddenMethod != null)
                {
                    _recipeScrollUpdateHiddenMethod.Invoke(__instance, null);
                }
            }
            catch
            {
                // Оставляем исходный порядок
            }
        }

        private static int CompareRecipesCraftsFirst(object a, object b)
        {
            int rankA = GetRecipeSortRank(a);
            int rankB = GetRecipeSortRank(b);
            return rankA.CompareTo(rankB);
        }

        private static int GetRecipeSortRank(object recipeInfo)
        {
            if (recipeInfo == null)
            {
                return 99;
            }

            bool hasDropChance = false;
            try
            {
                IDictionary results = _recipeResultsProp != null ? _recipeResultsProp.GetValue(recipeInfo, null) as IDictionary : null;
                if (results != null)
                {
                    foreach (DictionaryEntry entry in results)
                    {
                        if (entry.Key != null && _amountChanceField != null)
                        {
                            float chance = (float)_amountChanceField.GetValue(entry.Key);
                            if (chance > 0f && chance < 0.999f)
                            {
                                hasDropChance = true;
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Игнорируем ошибку чтения chance
            }

            int stationCount = 0;
            try
            {
                IList stations = _recipeStationsProp != null ? _recipeStationsProp.GetValue(recipeInfo, null) as IList : null;
                if (stations != null)
                {
                    stationCount = stations.Count;
                }
            }
            catch
            {
                // Игнорируем ошибку чтения станций
            }

            // 0 = крафт/плавка на станции без случайного дропа
            // 1 = крафт руками (без станции) без случайного дропа
            // 2 = дроп-таблица со станцией/сущностью
            // 3 = случайный дроп без станции (? -> 2-3x ... 4%)
            if (!hasDropChance && stationCount > 0) return 0;
            if (!hasDropChance && stationCount == 0) return 1;
            if (hasDropChance && stationCount > 0) return 2;
            return 3;
        }

        /// <summary>
        /// Принудительно сбрасывает кэш VNEI и перерисовывает сетку поиска и открытую карточку рецепта.
        /// Вызывается сразу после чтения знаний со стола картографа.
        /// </summary>
        public static void ForceRefreshVnei()
        {
            try
            {
                if (_vneiIndexingType == null || _indexingUpdateKnownMethod == null)
                {
                    return;
                }

                if (_indexingKnownCountField != null)
                {
                    _indexingKnownCountField.SetValue(null, -1);
                }

                _indexingUpdateKnownMethod.Invoke(null, null);

                if (_vneiSearchUiType != null)
                {
                    UnityEngine.Object[] searchUis = UnityEngine.Object.FindObjectsByType(_vneiSearchUiType, FindObjectsInactive.Include, FindObjectsSortMode.None);
                    for (int i = 0; i < searchUis.Length; i++)
                    {
                        if (_searchUiUpdateFiltersMethod != null)
                        {
                            _searchUiUpdateFiltersMethod.Invoke(searchUis[i], null);
                        }
                        if (_searchUiUpdateSearchMethod != null)
                        {
                            _searchUiUpdateSearchMethod.Invoke(searchUis[i], new object[] { true });
                        }
                    }
                }

                if (_vneiRecipeUiType != null && _recipeUiCurrentItemField != null && _recipeUiSetItemMethod != null)
                {
                    UnityEngine.Object[] recipeUis = UnityEngine.Object.FindObjectsByType(_vneiRecipeUiType, FindObjectsInactive.Include, FindObjectsSortMode.None);
                    for (int i = 0; i < recipeUis.Length; i++)
                    {
                        object curItem = _recipeUiCurrentItemField.GetValue(recipeUis[i]);
                        if (curItem != null)
                        {
                            _recipeUiSetItemMethod.Invoke(recipeUis[i], new[] { curItem });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("VNEI force refresh warning: " + ex.Message);
                }
            }
        }
    }
}
