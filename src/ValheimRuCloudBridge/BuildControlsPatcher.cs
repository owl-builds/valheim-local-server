using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ValheimRuCloudBridge
{
    /// <summary>
    /// Событийные Harmony-патчи разводки управления стройки v1.1.1:
    /// 1) Уважение модификаторов у ComfyGizmo resetRotationKey (LeftShift + V) и защита ванильного AutoPickup.
    /// 2) Скрытие колец и пропуск ввода ComfyGizmo на префабах TerrainOp (Мотыга, Лопата, Культиватор).
    /// 3) Компактные подписи клавиш ExtraSnapsMadeEasy в нижней панели подсказок молотка ([ ] Shift Ctrl Alt ~ PgUp PgDn).
    /// 4) Защита Build Camera от спуска вниз в коротком окне при вращении детали по оси X (LeftControl + Колесо).
    /// </summary>
    internal static class BuildControlsPatcher
    {
        private const float CtrlScrollBlockWindowSec = 0.35f;

        private static ManualLogSource _log;

        private static bool _corePatched;
        private static bool _gizmoPatched;
        private static bool _extraSnapsKeyTextPatched;
        private static bool _buildCameraPatched;
        private static bool _hipLanternPatched;
        private static FieldInfo _zenRedecorateHoldKeyField;

        // Кэшированные члены ComfyGizmo и Build Camera
        private static PropertyInfo _gizmoResetKeyProp;
        private static PropertyInfo _gizmoIgnoreTerrainOpProp;
        private static PropertyInfo _gizmoIsTerrainOpProp;
        private static PropertyInfo _gizmoIsIgnoredProp;
        private static MethodInfo _gizmoHideMethod;
        private static MethodInfo _buildCameraInBuildModeMethod;
        private static FieldInfo _characterTakeInputDelayField;

        public static void Init(Harmony harmony, ManualLogSource log)
        {
            _log = log ?? _log;
            if (harmony == null)
            {
                return;
            }

            TryHookCorePatches(harmony);
            TryHookModPatches(harmony, _log);
        }

        public static void TryHookModPatches(Harmony harmony, ManualLogSource log)
        {
            _log = log ?? _log;
            if (harmony == null)
            {
                return;
            }

            HookComfyGizmo(harmony);
            HookExtraSnapsKeyText(harmony);
            HookBuildCamera(harmony);
            HookHipLantern(harmony);
            HookZenRedecorate();
        }

        private static void HookHipLantern(Harmony harmony)
        {
            if (_hipLanternPatched)
            {
                return;
            }

            try
            {
                Type patchType = Plugin.FindTypeAcrossAssemblies("HipLantern.LanternItem+Player_Update_ToggleLanternModes");
                if (patchType == null)
                {
                    return;
                }

                MethodInfo postfix = patchType.GetMethod(
                    "Postfix",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null,
                    new[] { typeof(Player) },
                    null);
                if (postfix != null)
                {
                    harmony.Patch(postfix, prefix: new HarmonyMethod(typeof(BuildControlsPatcher), nameof(PrefixHipLanternToggle)));
                    _hipLanternPatched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked HipLantern H-key guard during build mode (ZenRedecorate H priority).");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("BuildControlsPatcher HipLantern hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookZenRedecorate()
        {
            if (_zenRedecorateHoldKeyField != null)
            {
                return;
            }

            try
            {
                Type cfgType = Plugin.FindTypeAcrossAssemblies("ZenRedecorate.Configs");
                if (cfgType == null)
                {
                    return;
                }

                _zenRedecorateHoldKeyField = cfgType.GetField("InputHoldKey", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("BuildControlsPatcher ZenRedecorate lookup skipped: " + ex.Message);
                }
            }
        }

        public static string GetZenRedecorateHoldKeyLabel()
        {
            try
            {
                if (_zenRedecorateHoldKeyField == null)
                {
                    HookZenRedecorate();
                }

                if (_zenRedecorateHoldKeyField != null)
                {
                    object entryObj = _zenRedecorateHoldKeyField.GetValue(null);
                    ConfigEntry<KeyCode> entry = entryObj as ConfigEntry<KeyCode>;
                    if (entry != null && entry.Value != KeyCode.None)
                    {
                        return FormatShortKeyName(entry.Value.ToString());
                    }
                }
            }
            catch
            {
                // Возвращаем актуальную клавишу по умолчанию
            }

            return "H";
        }

        public static string FormatShortKeyName(string raw)
        {
            if (string.IsNullOrEmpty(raw))
            {
                return raw;
            }

            switch (raw)
            {
                case "LeftBracket": return "[";
                case "RightBracket": return "]";
                case "LeftShift": return "Shift";
                case "RightShift": return "RShift";
                case "LeftControl": return "Ctrl";
                case "RightControl": return "RCtrl";
                case "LeftAlt": return "Alt";
                case "RightAlt": return "RAlt";
                case "BackQuote": return "~";
                case "PageUp": return "PgUp";
                case "PageDown": return "PgDn";
                default: return raw;
            }
        }

        private static void TryHookCorePatches(Harmony harmony)
        {
            if (_corePatched)
            {
                return;
            }

            try
            {
                MethodInfo getButtonDown = AccessTools.Method(typeof(ZInput), nameof(ZInput.GetButtonDown), new[] { typeof(string) });
                if (getButtonDown != null)
                {
                    harmony.Patch(getButtonDown, postfix: new HarmonyMethod(typeof(BuildControlsPatcher), nameof(PostfixZInputGetButtonDown)));
                    _corePatched = true;
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("BuildControlsPatcher ZInput hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookComfyGizmo(Harmony harmony)
        {
            if (_gizmoPatched)
            {
                return;
            }

            try
            {
                Type pluginConfigType = Plugin.FindTypeAcrossAssemblies("ComfyGizmo.PluginConfig");
                Type rotationMgrType = Plugin.FindTypeAcrossAssemblies("ComfyGizmo.RotationManager");
                Type playerPatchType = Plugin.FindTypeAcrossAssemblies("ComfyGizmo.PlayerPatch");
                if (pluginConfigType == null || rotationMgrType == null || playerPatchType == null)
                {
                    return;
                }

                BindingFlags staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                _gizmoResetKeyProp = pluginConfigType.GetProperty("ResetRotationKey", staticFlags);
                _gizmoIgnoreTerrainOpProp = pluginConfigType.GetProperty("IgnoreTerrainOpPrefab", staticFlags);
                _gizmoIsTerrainOpProp = rotationMgrType.GetProperty("IsTerrainOpPrefab", staticFlags);
                _gizmoIsIgnoredProp = rotationMgrType.GetProperty("IsIgnoredPrefab", staticFlags);
                _gizmoHideMethod = rotationMgrType.GetMethod("HideGizmos", staticFlags, null, Type.EmptyTypes, null);

                bool patchedAny = false;

                MethodInfo resetAxis = rotationMgrType.GetMethod("ResetAxis", staticFlags, null, new[] { typeof(Vector3) }, null);
                if (resetAxis != null && _gizmoResetKeyProp != null)
                {
                    harmony.Patch(resetAxis, prefix: new HarmonyMethod(typeof(BuildControlsPatcher), nameof(PrefixGizmoResetAxis)));
                    patchedAny = true;
                }

                MethodInfo updatePlacementPostfix = playerPatchType.GetMethod(
                    "UpdatePlacementPostfix",
                    staticFlags,
                    null,
                    new[] { typeof(Player), typeof(bool) },
                    null);
                if (updatePlacementPostfix != null)
                {
                    harmony.Patch(updatePlacementPostfix, prefix: new HarmonyMethod(typeof(BuildControlsPatcher), nameof(PrefixGizmoUpdatePlacementPostfix)));
                    patchedAny = true;
                }

                if (patchedAny)
                {
                    _gizmoPatched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked ComfyGizmo modifier and TerrainOp patches.");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("BuildControlsPatcher ComfyGizmo hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookExtraSnapsKeyText(Harmony harmony)
        {
            if (_extraSnapsKeyTextPatched)
            {
                return;
            }

            try
            {
                Type keyHintConfigType = Plugin.FindTypeAcrossAssemblies("ExtraSnapsMadeEasy.SnapKeyHints.KeyHintInfo+KeyHintConfig");
                if (keyHintConfigType == null)
                {
                    return;
                }

                MethodInfo getKeyText = keyHintConfigType.GetMethod(
                    "get_KeyText",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null);
                if (getKeyText != null)
                {
                    harmony.Patch(getKeyText, postfix: new HarmonyMethod(typeof(BuildControlsPatcher), nameof(PostfixExtraSnapsKeyText)));
                    _extraSnapsKeyTextPatched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked ExtraSnaps compact key hint formatting.");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("BuildControlsPatcher ExtraSnaps KeyText hook skipped: " + ex.Message);
                }
            }
        }

        private static void HookBuildCamera(Harmony harmony)
        {
            if (_buildCameraPatched)
            {
                return;
            }

            try
            {
                Type utilsType = Plugin.FindTypeAcrossAssemblies("Valheim_Build_Camera.Utils");
                if (utilsType == null)
                {
                    return;
                }

                _buildCameraInBuildModeMethod = utilsType.GetMethod(
                    "InBuildMode",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null,
                    Type.EmptyTypes,
                    null);

                MethodInfo getMove = utilsType.GetMethod(
                    "GetMovementInput",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                    null,
                    new[] { typeof(Player) },
                    null);
                if (getMove != null)
                {
                    harmony.Patch(getMove, postfix: new HarmonyMethod(typeof(BuildControlsPatcher), nameof(PostfixBuildCameraMovement)));
                    _buildCameraPatched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked Build Camera descent redirect (C instead of LeftControl).");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("BuildControlsPatcher Build Camera hook skipped: " + ex.Message);
                }
            }
        }

        private static bool TryGetGizmoResetShortcut(out KeyboardShortcut shortcut)
        {
            shortcut = KeyboardShortcut.Empty;
            if (_gizmoResetKeyProp == null)
            {
                return false;
            }

            try
            {
                object entryObj = _gizmoResetKeyProp.GetValue(null, null);
                ConfigEntry<KeyboardShortcut> entry = entryObj as ConfigEntry<KeyboardShortcut>;
                if (entry == null)
                {
                    return false;
                }

                shortcut = entry.Value;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool AreModifiersHeld(KeyboardShortcut shortcut, out bool hasModifiers)
        {
            hasModifiers = false;
            IEnumerable<KeyCode> mods = shortcut.Modifiers;
            if (mods == null)
            {
                return true;
            }

            bool allHeld = true;
            foreach (KeyCode mod in mods)
            {
                if (mod == KeyCode.None)
                {
                    continue;
                }

                hasModifiers = true;
                if (!Input.GetKey(mod))
                {
                    allHeld = false;
                    break;
                }
            }

            return allHeld;
        }

        private static bool ShouldHideGizmoForCurrentPrefab()
        {
            try
            {
                bool isIgnored = _gizmoIsIgnoredProp != null && Convert.ToBoolean(_gizmoIsIgnoredProp.GetValue(null, null));
                if (isIgnored)
                {
                    return true;
                }

                bool isTerrainOp = _gizmoIsTerrainOpProp != null && Convert.ToBoolean(_gizmoIsTerrainOpProp.GetValue(null, null));
                if (!isTerrainOp)
                {
                    return false;
                }

                if (_gizmoIgnoreTerrainOpProp == null)
                {
                    return false;
                }

                ConfigEntry<bool> ignoreCfg = _gizmoIgnoreTerrainOpProp.GetValue(null, null) as ConfigEntry<bool>;
                return ignoreCfg != null && ignoreCfg.Value;
            }
            catch
            {
                return false;
            }
        }

        // Prefix: не даём ComfyGizmo сбрасывать ось по голой V, если в конфиге заданы модификаторы (например LeftShift + V)
        private static bool PrefixGizmoResetAxis()
        {
            KeyboardShortcut shortcut;
            if (!TryGetGizmoResetShortcut(out shortcut))
            {
                return true;
            }

            bool hasModifiers;
            if (AreModifiersHeld(shortcut, out hasModifiers))
            {
                return true;
            }

            return !hasModifiers;
        }

        // Postfix:
        // 1) Баг №19: при зажатом Shift не переключаем ванильный AutoPickup (V), чтобы Shift+V чисто сбрасывал наклон Gizmo.
        // 2) Баг №15: внутри активной Build Camera не переключаем ToggleWalk (C), т.к. C используется для спуска камеры.
        private static void PostfixZInputGetButtonDown(string name, ref bool __result)
        {
            if (!__result)
            {
                return;
            }

            if (string.Equals(name, "AutoPickup", StringComparison.Ordinal))
            {
                if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
                {
                    __result = false;
                }
                return;
            }

            if (string.Equals(name, "ToggleWalk", StringComparison.Ordinal) && IsInBuildCamera())
            {
                __result = false;
            }
        }

        private static bool IsInBuildCamera()
        {
            try
            {
                if (_buildCameraInBuildModeMethod != null)
                {
                    return (bool)_buildCameraInBuildModeMethod.Invoke(null, null);
                }
            }
            catch
            {
                // Безопасно считаем, что камера стройки не активна
            }
            return false;
        }

        // Prefix: в режиме стройки (молоток в руках) клавиша H отдаётся ZenRedecorate, не дёргая фонарь (Alt+H тепло остаётся рабочим)
        private static bool PrefixHipLanternToggle(Player __instance)
        {
            if (__instance == null || __instance != Player.m_localPlayer || !__instance.InPlaceMode())
            {
                return true;
            }

            if (Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt))
            {
                return true;
            }

            return false;
        }

        // Prefix: полностью прячем кольца Gizmo и пропускаем перехват колеса/клавиш на префабах TerrainOp и игнорируемых деталях
        private static bool PrefixGizmoUpdatePlacementPostfix()
        {
            if (!ShouldHideGizmoForCurrentPrefab())
            {
                return true;
            }

            try
            {
                if (_gizmoHideMethod != null)
                {
                    _gizmoHideMethod.Invoke(null, null);
                }
            }
            catch
            {
                // Не прерываем цикл размещения
            }

            return false;
        }

        // Postfix: заменяем длинные имена Unity KeyCode на короткие обозначения в нижней панели подсказок ExtraSnaps
        private static void PostfixExtraSnapsKeyText(ref string __result)
        {
            if (string.IsNullOrEmpty(__result))
            {
                return;
            }

            __result = FormatShortKeyName(__result);
        }

        // Postfix (Баг №15): внутри Build Camera спуск камеры перенесён с LeftControl на C (Ctrl/Alt свободно крутят Gizmo)
        private static void PostfixBuildCameraMovement(ref Vector3 __result)
        {
            __result.y = 0f;

            if (_characterTakeInputDelayField == null)
            {
                _characterTakeInputDelayField = AccessTools.Field(typeof(Character), "takeInputDelay");
            }
            float takeInputDelay = _characterTakeInputDelayField != null ? (float)_characterTakeInputDelayField.GetValue(null) : 0f;

            bool jumpHeld = (ZInput.GetButton("Jump") || ZInput.GetButton("JoyJump"))
                && takeInputDelay <= 0f
                && !Hud.IsPieceSelectionVisible();
            if (jumpHeld)
            {
                __result.y += 1f;
            }

            bool textUiOpen = Hud.IsPieceSelectionVisible()
                || (Chat.instance != null && Chat.instance.IsChatDialogWindowVisible())
                || Console.IsVisible()
                || Menu.IsVisible()
                || TextInput.IsVisible()
                || StoreGui.IsVisible()
                || InventoryGui.IsVisible();

            bool descendHeld = (!textUiOpen && Input.GetKey(KeyCode.C))
                || ZInput.GetButtonPressedTimer("JoyCrouch") > 0.33f;
            if (descendHeld)
            {
                __result.y -= 1f;
            }
        }
    }
}
