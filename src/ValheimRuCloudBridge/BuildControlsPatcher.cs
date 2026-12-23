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

        // Кэшированные члены ComfyGizmo
        private static PropertyInfo _gizmoResetKeyProp;
        private static PropertyInfo _gizmoIgnoreTerrainOpProp;
        private static PropertyInfo _gizmoIsTerrainOpProp;
        private static PropertyInfo _gizmoIsIgnoredProp;
        private static MethodInfo _gizmoHideMethod;

        // Временная метка последней прокрутки колеса при зажатом LeftControl (Build Camera)
        private static float _lastCtrlScrollTime = -10f;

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
                        _log.LogInfo("Hooked Build Camera Ctrl+Scroll descent guard.");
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

        // Postfix: при зажатых модификаторах сброса угла (LeftShift + V) в режиме стройки не переключаем ванильный AutoPickup
        private static void PostfixZInputGetButtonDown(string name, ref bool __result)
        {
            if (!__result || !string.Equals(name, "AutoPickup", StringComparison.Ordinal))
            {
                return;
            }

            Player player = Player.m_localPlayer;
            if (player == null || !player.InPlaceMode() || Hud.IsPieceSelectionVisible())
            {
                return;
            }

            KeyboardShortcut shortcut;
            if (!TryGetGizmoResetShortcut(out shortcut))
            {
                return;
            }

            if (shortcut.MainKey == KeyCode.None || !Input.GetKeyDown(shortcut.MainKey))
            {
                return;
            }

            bool hasModifiers;
            if (AreModifiersHeld(shortcut, out hasModifiers) && hasModifiers)
            {
                __result = false;
            }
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

            switch (__result)
            {
                case "LeftBracket": __result = "["; break;
                case "RightBracket": __result = "]"; break;
                case "LeftShift": __result = "Shift"; break;
                case "RightShift": __result = "RShift"; break;
                case "LeftControl": __result = "Ctrl"; break;
                case "RightControl": __result = "RCtrl"; break;
                case "LeftAlt": __result = "Alt"; break;
                case "RightAlt": __result = "RAlt"; break;
                case "BackQuote": __result = "~"; break;
                case "PageUp": __result = "PgUp"; break;
                case "PageDown": __result = "PgDn"; break;
            }
        }

        // Postfix: при вращении детали по оси X (LeftControl + Колесо) в Build Camera не опускаем камеру вниз
        private static void PostfixBuildCameraMovement(ref Vector3 __result)
        {
            Player player = Player.m_localPlayer;
            if (player == null || !player.InPlaceMode() || Hud.IsPieceSelectionVisible())
            {
                return;
            }

            bool ctrlHeld = Input.GetKey(KeyCode.LeftControl);
            if (!ctrlHeld)
            {
                return;
            }

            float scrollRaw = Input.mouseScrollDelta.y;
            float scrollZ = ZInput.GetMouseScrollWheel();
            if (Mathf.Abs(scrollRaw) > 0.001f || Mathf.Abs(scrollZ) > 0.001f)
            {
                _lastCtrlScrollTime = Time.unscaledTime;
            }

            if (Time.unscaledTime - _lastCtrlScrollTime < CtrlScrollBlockWindowSec && __result.y < 0f)
            {
                __result.y = 0f;
            }
        }
    }
}
