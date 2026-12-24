using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace ValheimRuCloudBridge
{
    /// <summary>
    /// Восстановление точной экипировки рук после подбора надгробия (TombStone) и уважение креста исключения
    /// из ShieldMeBruh (m_customData["vapok.mods.shieldmebruh.excluded"]) при автоэкипировке RequipMe.
    /// </summary>
    internal static class DeathLoadoutGuardPatch
    {
        private const string ShieldMeExcludedKey = "vapok.mods.shieldmebruh.excluded";
        private const string LastHandItemKey = "vrcb_last_hand";
        private const string PlayerDeathRightKey = "vrcb_death_right_hand";
        private const string PlayerDeathLeftKey = "vrcb_death_left_hand";

        private static ManualLogSource _log;
        private static bool _corePatched;
        private static bool _requipMePatched;

        private static bool _inRequipMeEquip;
        private static bool _awaitingDelayedRequip;
        private static string _memRightSig;
        private static string _memLeftSig;
        private static FieldInfo _rightItemField;
        private static FieldInfo _leftItemField;

        private static ItemDrop.ItemData GetRightHandItem(Humanoid h)
        {
            if (h == null) return null;
            if (_rightItemField == null) _rightItemField = AccessTools.Field(typeof(Humanoid), "m_rightItem");
            return _rightItemField != null ? _rightItemField.GetValue(h) as ItemDrop.ItemData : null;
        }

        private static ItemDrop.ItemData GetLeftHandItem(Humanoid h)
        {
            if (h == null) return null;
            if (_leftItemField == null) _leftItemField = AccessTools.Field(typeof(Humanoid), "m_leftItem");
            return _leftItemField != null ? _leftItemField.GetValue(h) as ItemDrop.ItemData : null;
        }

        public static void Init(Harmony harmony, ManualLogSource log)
        {
            _log = log ?? _log;
            if (harmony == null)
            {
                return;
            }

            if (!_corePatched)
            {
                try
                {
                    MethodInfo onDeath = AccessTools.Method(typeof(Player), "OnDeath");
                    if (onDeath != null)
                    {
                        HarmonyMethod pre = new HarmonyMethod(typeof(DeathLoadoutGuardPatch), nameof(PrefixPlayerOnDeath));
                        pre.priority = Priority.First;
                        harmony.Patch(onDeath, prefix: pre);
                    }

                    MethodInfo onTakeAllSuccess = AccessTools.Method(typeof(TombStone), "OnTakeAllSuccess");
                    if (onTakeAllSuccess != null)
                    {
                        HarmonyMethod post = new HarmonyMethod(typeof(DeathLoadoutGuardPatch), nameof(PostfixTombStoneTakeAll));
                        post.priority = Priority.Last;
                        harmony.Patch(onTakeAllSuccess, postfix: post);
                    }

                    MethodInfo equipItem = AccessTools.Method(
                        typeof(Humanoid),
                        nameof(Humanoid.EquipItem),
                        new[] { typeof(ItemDrop.ItemData), typeof(bool) });
                    if (equipItem != null)
                    {
                        HarmonyMethod preEquip = new HarmonyMethod(typeof(DeathLoadoutGuardPatch), nameof(PrefixHumanoidEquipItem));
                        preEquip.priority = Priority.First;
                        harmony.Patch(equipItem, prefix: preEquip);
                    }

                    _corePatched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked DeathLoadoutGuardPatch core (Player.OnDeath + TombStone restore + ShieldMeBruh cross guard).");
                    }
                }
                catch (Exception ex)
                {
                    if (_log != null)
                    {
                        _log.LogWarning("DeathLoadoutGuardPatch core init warning: " + ex.Message);
                    }
                }
            }

            TryHookModPatches(harmony, _log);
        }

        public static void TryHookModPatches(Harmony harmony, ManualLogSource log)
        {
            _log = log ?? _log;
            if (harmony == null || _requipMePatched)
            {
                return;
            }

            try
            {
                Type requipType = Plugin.FindTypeAcrossAssemblies("neobotics.ValheimMods.RequipMe");
                if (requipType == null)
                {
                    return;
                }

                BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

                MethodInfo weaponVal = requipType.GetMethod("WeaponValue", flags, null, new[] { typeof(ItemDrop.ItemData) }, null);
                if (weaponVal != null)
                {
                    harmony.Patch(weaponVal, postfix: new HarmonyMethod(typeof(DeathLoadoutGuardPatch), nameof(PostfixRequipMeWeaponValue)));
                }

                MethodInfo equipMethod = requipType.GetMethod("Equip", flags, null, Type.EmptyTypes, null);
                if (equipMethod != null)
                {
                    harmony.Patch(
                        equipMethod,
                        prefix: new HarmonyMethod(typeof(DeathLoadoutGuardPatch), nameof(PrefixRequipMeEquip)),
                        postfix: new HarmonyMethod(typeof(DeathLoadoutGuardPatch), nameof(PostfixRequipMeEquip)),
                        finalizer: new HarmonyMethod(typeof(DeathLoadoutGuardPatch), nameof(FinalizerRequipMeEquip)));
                }

                _requipMePatched = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked RequipMe guard (respect ShieldMeBruh excluded cross & restore exact pre-death hands).");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("RequipMe hook skipped: " + ex.Message);
                }
            }
        }

        private static bool IsExcludedByShieldMeBruh(ItemDrop.ItemData item)
        {
            if (item == null || item.m_customData == null)
            {
                return false;
            }

            return item.m_customData.ContainsKey(ShieldMeExcludedKey);
        }

        private static string BuildItemSignature(ItemDrop.ItemData item)
        {
            if (item == null || item.m_shared == null)
            {
                return string.Empty;
            }

            string prefab = item.m_dropPrefab != null ? item.m_dropPrefab.name : string.Empty;
            string sharedName = item.m_shared.m_name ?? string.Empty;
            return prefab + "|" + sharedName + "|" + item.m_quality + "|" + item.m_variant;
        }

        private static void SetHandTag(ItemDrop.ItemData item, string hand)
        {
            if (item == null)
            {
                return;
            }

            if (item.m_customData == null)
            {
                item.m_customData = new Dictionary<string, string>();
            }

            item.m_customData[LastHandItemKey] = hand;
        }

        private static void ClearHandTag(Inventory inv, string hand)
        {
            if (inv == null || string.IsNullOrEmpty(hand))
            {
                return;
            }

            List<ItemDrop.ItemData> all = inv.GetAllItems();
            if (all == null)
            {
                return;
            }

            for (int i = 0; i < all.Count; i++)
            {
                ItemDrop.ItemData it = all[i];
                if (it != null && it.m_customData != null)
                {
                    string tag;
                    if (it.m_customData.TryGetValue(LastHandItemKey, out tag) && string.Equals(tag, hand, StringComparison.Ordinal))
                    {
                        it.m_customData.Remove(LastHandItemKey);
                    }
                }
            }
        }

        private static void ClearAllHandTags(Inventory inv)
        {
            if (inv == null)
            {
                return;
            }

            List<ItemDrop.ItemData> all = inv.GetAllItems();
            if (all == null)
            {
                return;
            }

            for (int i = 0; i < all.Count; i++)
            {
                ItemDrop.ItemData it = all[i];
                if (it != null && it.m_customData != null && it.m_customData.ContainsKey(LastHandItemKey))
                {
                    it.m_customData.Remove(LastHandItemKey);
                }
            }
        }

        private static void PrefixPlayerOnDeath(Player __instance)
        {
            try
            {
                if (__instance == null || __instance != Player.m_localPlayer)
                {
                    return;
                }

                Inventory inv = __instance.GetInventory();
                ClearAllHandTags(inv);

                ItemDrop.ItemData rightItem = GetRightHandItem(__instance);
                ItemDrop.ItemData leftItem = GetLeftHandItem(__instance);

                if (rightItem != null)
                {
                    SetHandTag(rightItem, "right");
                    _memRightSig = BuildItemSignature(rightItem);
                }
                else
                {
                    _memRightSig = string.Empty;
                }

                if (leftItem != null)
                {
                    SetHandTag(leftItem, "left");
                    _memLeftSig = BuildItemSignature(leftItem);
                }
                else
                {
                    _memLeftSig = string.Empty;
                }

                if (__instance.m_customData != null)
                {
                    if (!string.IsNullOrEmpty(_memRightSig))
                    {
                        __instance.m_customData[PlayerDeathRightKey] = _memRightSig;
                    }
                    else
                    {
                        __instance.m_customData.Remove(PlayerDeathRightKey);
                    }

                    if (!string.IsNullOrEmpty(_memLeftSig))
                    {
                        __instance.m_customData[PlayerDeathLeftKey] = _memLeftSig;
                    }
                    else
                    {
                        __instance.m_customData.Remove(PlayerDeathLeftKey);
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("DeathLoadoutGuard OnDeath capture warning: " + ex.Message);
                }
            }
        }

        private static void PostfixRequipMeWeaponValue(ItemDrop.ItemData item, ref float __result)
        {
            if (item != null && IsExcludedByShieldMeBruh(item))
            {
                // Гарантированно опускаем предмет с крестом СКМ ниже любого обычного оружия
                __result = -10000f;
            }
        }

        private static void PrefixRequipMeEquip()
        {
            _inRequipMeEquip = true;
        }

        private static Exception FinalizerRequipMeEquip(Exception __exception)
        {
            _inRequipMeEquip = false;
            return __exception;
        }

        private static bool PrefixHumanoidEquipItem(Humanoid __instance, ItemDrop.ItemData item, ref bool __result)
        {
            if (!_inRequipMeEquip || __instance == null || __instance != Player.m_localPlayer || item == null)
            {
                return true;
            }

            // Запрещаем RequipMe автоэкипировать предмет, на котором стоит крест исключения (СКМ в ShieldMeBruh)
            if (IsExcludedByShieldMeBruh(item))
            {
                __result = false;
                return false;
            }

            return true;
        }

        private static void PostfixRequipMeEquip()
        {
            _inRequipMeEquip = false;
            bool clearAfter = _awaitingDelayedRequip;
            _awaitingDelayedRequip = false;
            TryRestorePreDeathHands(Player.m_localPlayer, "RequipMe.Equip", clearAfter);
        }

        private static void PostfixTombStoneTakeAll()
        {
            // RequipMe.Equip() срабатывает с задержкой в Player_Update_Patch (следующий кадр).
            // Поэтому здесь восстанавливаем руки сразу, но НЕ стираем метки до завершения RequipMe.Equip().
            _awaitingDelayedRequip = _requipMePatched;
            TryRestorePreDeathHands(Player.m_localPlayer, "TombStone.OnTakeAllSuccess", !_requipMePatched);
        }

        private static void TryRestorePreDeathHands(Player player, string source, bool clearMatchedSlots)
        {
            if (player == null || player != Player.m_localPlayer)
            {
                return;
            }

            try
            {
                Inventory inv = player.GetInventory();
                if (inv == null)
                {
                    return;
                }

                List<ItemDrop.ItemData> items = inv.GetAllItems();
                if (items == null || items.Count == 0)
                {
                    return;
                }

                string savedRightSig = _memRightSig;
                string savedLeftSig = _memLeftSig;
                if (player.m_customData != null)
                {
                    string v;
                    if (string.IsNullOrEmpty(savedRightSig) && player.m_customData.TryGetValue(PlayerDeathRightKey, out v))
                    {
                        savedRightSig = v;
                    }
                    if (string.IsNullOrEmpty(savedLeftSig) && player.m_customData.TryGetValue(PlayerDeathLeftKey, out v))
                    {
                        savedLeftSig = v;
                    }
                }

                ItemDrop.ItemData targetRight = null;
                ItemDrop.ItemData targetLeft = null;

                // 1) Приоритетный поиск по точной метке vrcb_last_hand прямо внутри ItemData
                for (int i = 0; i < items.Count; i++)
                {
                    ItemDrop.ItemData it = items[i];
                    if (it == null || it.m_customData == null) continue;
                    string tag;
                    if (it.m_customData.TryGetValue(LastHandItemKey, out tag))
                    {
                        if (string.Equals(tag, "right", StringComparison.Ordinal) && targetRight == null)
                        {
                            targetRight = it;
                        }
                        else if (string.Equals(tag, "left", StringComparison.Ordinal) && targetLeft == null)
                        {
                            targetLeft = it;
                        }
                    }
                }

                // 2) Фолбэк по сигнатуре из player.m_customData
                if (targetRight == null && !string.IsNullOrEmpty(savedRightSig))
                {
                    targetRight = FindBySignature(items, savedRightSig, targetLeft);
                }
                if (targetLeft == null && !string.IsNullOrEmpty(savedLeftSig))
                {
                    targetLeft = FindBySignature(items, savedLeftSig, targetRight);
                }

                // Если в правой руке сейчас надет предмет с крестом СКМ, а сохранённого оружия ещё нет - снимаем его
                ItemDrop.ItemData currentRight = GetRightHandItem(player);
                if (targetRight == null && currentRight != null && IsExcludedByShieldMeBruh(currentRight))
                {
                    player.UnequipItem(currentRight, false);
                }

                if (targetRight == null && targetLeft == null)
                {
                    return;
                }

                bool restoredAny = false;
                bool rightConfirmed = false;
                bool leftConfirmed = false;

                if (targetRight != null)
                {
                    currentRight = GetRightHandItem(player);
                    if (ReferenceEquals(currentRight, targetRight))
                    {
                        rightConfirmed = true;
                    }
                    else
                    {
                        if (currentRight != null)
                        {
                            player.UnequipItem(currentRight, false);
                        }
                        if (player.EquipItem(targetRight, true) || ReferenceEquals(GetRightHandItem(player), targetRight))
                        {
                            restoredAny = true;
                            rightConfirmed = true;
                        }
                    }
                }

                if (targetLeft != null && !ReferenceEquals(targetLeft, targetRight))
                {
                    bool rightIsTwoHanded = targetRight != null
                        && targetRight.m_shared != null
                        && (targetRight.m_shared.m_itemType == ItemDrop.ItemData.ItemType.TwoHandedWeapon
                            || targetRight.m_shared.m_itemType == ItemDrop.ItemData.ItemType.TwoHandedWeaponLeft
                            || targetRight.m_shared.m_itemType == ItemDrop.ItemData.ItemType.Bow);

                    if (!rightIsTwoHanded)
                    {
                        ItemDrop.ItemData currentLeft = GetLeftHandItem(player);
                        if (ReferenceEquals(currentLeft, targetLeft))
                        {
                            leftConfirmed = true;
                        }
                        else
                        {
                            if (currentLeft != null)
                            {
                                player.UnequipItem(currentLeft, false);
                            }
                            if (player.EquipItem(targetLeft, true) || ReferenceEquals(GetLeftHandItem(player), targetLeft))
                            {
                                restoredAny = true;
                                leftConfirmed = true;
                            }
                        }
                    }
                }

                // Сбрасываем метки раздельно для правой и левой руки ТОЛЬКО после отработки RequipMe.Equip()
                // и только если конкретный предмет реально найден в инвентаре и экипирован.
                if (clearMatchedSlots)
                {
                    if (rightConfirmed)
                    {
                        ClearHandTag(inv, "right");
                        _memRightSig = string.Empty;
                        if (player.m_customData != null)
                        {
                            player.m_customData.Remove(PlayerDeathRightKey);
                        }
                    }

                    if (leftConfirmed)
                    {
                        ClearHandTag(inv, "left");
                        _memLeftSig = string.Empty;
                        if (player.m_customData != null)
                        {
                            player.m_customData.Remove(PlayerDeathLeftKey);
                        }
                    }
                }

                if (restoredAny && _log != null)
                {
                    _log.LogInfo("DeathLoadoutGuard: restored pre-death hand loadout via " + source + " (clear=" + clearMatchedSlots + ").");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("DeathLoadoutGuard restore warning: " + ex.Message);
                }
            }
        }

        private static ItemDrop.ItemData FindBySignature(List<ItemDrop.ItemData> items, string signature, ItemDrop.ItemData excludeRef)
        {
            for (int i = 0; i < items.Count; i++)
            {
                ItemDrop.ItemData it = items[i];
                if (it == null || ReferenceEquals(it, excludeRef)) continue;
                if (string.Equals(BuildItemSignature(it), signature, StringComparison.Ordinal))
                {
                    return it;
                }
            }

            return null;
        }
    }
}
