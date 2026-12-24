using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ValheimRuCloudBridge
{
    /// <summary>
    /// Исправления ExtraSnapPointsMadeEasy (Баги №2, №3, №4, №14):
    /// 1) Безопасный перехват SnapManually: убирает 11 000+ NRE на деталях/целях без snappoint (например, Sign в Manual).
    /// 2) Перебор точек стыка [ / ] работает в EN и RU раскладках (Х / Ъ) с защитой от спама и понятным откликом "Точка детали: 2/8".
    /// 3) Единые форматировщики режимов привязки и шага сетки (метры: 1 м / 0.5 м) для уведомлений и KeyHints.
    /// </summary>
    internal static class ExtraSnapsFixPatch
    {
        private const string GoldOpen = "<color=#F2C57C>";
        private const string GoldClose = "</color>";

        private static ManualLogSource _log;
        private static bool _patched;

        private static Type _snapModeManagerType;
        private static Type _pluginType;

        private static PropertyInfo _pluginInstanceProp;
        private static FieldInfo _pluginInstanceField;
        private static PropertyInfo _iterSourceKeyProp;
        private static PropertyInfo _iterTargetKeyProp;
        private static PropertyInfo _reverseKeyProp;
        private static PropertyInfo _resetOnNewProp;

        private static MethodInfo _tryGetTargetPieceMethod;
        private static FieldInfo _currentSourceCounterField;
        private static FieldInfo _currentTargetCounterField;
        private static FieldInfo _prevSourceCounterField;
        private static FieldInfo _prevTargetCounterField;
        private static FieldInfo _currentSourceParentField;
        private static FieldInfo _currentTargetParentField;
        private static FieldInfo _currentSourcePointField;
        private static FieldInfo _currentTargetPointField;
        private static FieldInfo _tempSourcePointsField;
        private static FieldInfo _tempTargetPointsField;
        private static FieldInfo _currentGridPrecisionValField;
        private static FieldInfo _playerPlacementGhostField;

        private static readonly List<Transform> _fallbackSrcPoints = new List<Transform>();
        private static readonly List<Transform> _fallbackDstPoints = new List<Transform>();
        private static int _lastCycleFrameSrc = -1;
        private static int _lastCycleFrameDst = -1;

        public static void Init(Harmony harmony, ManualLogSource log)
        {
            _log = log ?? _log;
            if (harmony == null || _patched)
            {
                return;
            }

            try
            {
                _snapModeManagerType = Plugin.FindTypeAcrossAssemblies("ExtraSnapsMadeEasy.Patches.SnapModeManager");
                _pluginType = Plugin.FindTypeAcrossAssemblies("ExtraSnapsMadeEasy.ExtraSnapsPlugin");
                if (_snapModeManagerType == null || _pluginType == null)
                {
                    return;
                }

                BindingFlags sFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                BindingFlags iFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                _pluginInstanceProp = _pluginType.GetProperty("Instance", sFlags);
                _pluginInstanceField = _pluginType.GetField("Instance", sFlags);
                _iterSourceKeyProp = _pluginType.GetProperty("IterateSourceSnapPoints", iFlags);
                _iterTargetKeyProp = _pluginType.GetProperty("IterateTargetSnapPoints", iFlags);
                _reverseKeyProp = _pluginType.GetProperty("ReverseCyclingDirection", iFlags);
                _resetOnNewProp = _pluginType.GetProperty("ResetSnapsOnNewPiece", iFlags);

                _tryGetTargetPieceMethod = _snapModeManagerType.GetMethod(
                    "TryGetTargetPiece",
                    sFlags,
                    null,
                    new[] { typeof(Player), typeof(Piece), typeof(Piece).MakeByRefType() },
                    null);

                _currentSourceCounterField = _snapModeManagerType.GetField("CurrentSourceSnapCounter", sFlags);
                _currentTargetCounterField = _snapModeManagerType.GetField("CurrentTargetSnapCounter", sFlags);
                _prevSourceCounterField = _snapModeManagerType.GetField("PrevSourceSnapCounter", sFlags);
                _prevTargetCounterField = _snapModeManagerType.GetField("PrevTargetSnapCounter", sFlags);
                _currentSourceParentField = _snapModeManagerType.GetField("currentSourceParent", sFlags);
                _currentTargetParentField = _snapModeManagerType.GetField("currentTargetParent", sFlags);
                _currentSourcePointField = _snapModeManagerType.GetField("CurrentSourceSnapPoint", sFlags);
                _currentTargetPointField = _snapModeManagerType.GetField("CurrentTargetSnapPoint", sFlags);
                _tempSourcePointsField = _snapModeManagerType.GetField("TempSourceSnapPoints", sFlags);
                _tempTargetPointsField = _snapModeManagerType.GetField("TempTargetSnapPoints", sFlags);
                _currentGridPrecisionValField = _snapModeManagerType.GetField("CurrentGridPrecisionValue", sFlags);
                _playerPlacementGhostField = AccessTools.Field(typeof(Player), "m_placementGhost");

                MethodInfo snapManually = _snapModeManagerType.GetMethod(
                    "SnapManually",
                    sFlags,
                    null,
                    new[] { typeof(Player).MakeByRefType() },
                    null);

                if (snapManually != null && _tryGetTargetPieceMethod != null)
                {
                    harmony.Patch(
                        snapManually,
                        prefix: new HarmonyMethod(typeof(ExtraSnapsFixPatch), nameof(PrefixSnapManually)));
                    _patched = true;
                    if (_log != null)
                    {
                        _log.LogInfo("Hooked ExtraSnapsFixPatch (SnapManually NRE fix + EN/RU [/] cycling).");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("ExtraSnapsFixPatch init skipped: " + ex.Message);
                }
            }
        }

        public static float GetCurrentGridPrecisionValue()
        {
            try
            {
                if (_currentGridPrecisionValField != null)
                {
                    object val = _currentGridPrecisionValField.GetValue(null);
                    if (val is float f && f > 0f)
                    {
                        return f;
                    }
                }
            }
            catch
            {
                // Возвращаем стандартный шаг 1 м
            }

            return 1f;
        }

        public static string GetCurrentGridPrecisionFormatted()
        {
            float v = GetCurrentGridPrecisionValue();
            return v.ToString("0.##", CultureInfo.InvariantCulture) + " м";
        }

        public static string FormatSnapModeNotification(string rawMode)
        {
            string mode = (rawMode ?? string.Empty).Trim();
            if (string.Equals(mode, "Auto", StringComparison.OrdinalIgnoreCase) || string.Equals(mode, "Авто", StringComparison.OrdinalIgnoreCase))
            {
                return GoldOpen + "Привязка: Авто" + GoldClose;
            }
            if (string.Equals(mode, "Manual", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode, "Ручн", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode, "Ручная", StringComparison.OrdinalIgnoreCase))
            {
                return GoldOpen + "Привязка: Ручной выбор точки" + GoldClose;
            }
            if (string.Equals(mode, "Manual+", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode, "Ручн+", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode, "Доп. точки", StringComparison.OrdinalIgnoreCase))
            {
                return GoldOpen + "Привязка: Доп. точки" + GoldClose;
            }
            if (string.Equals(mode, "Grid", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode, "Сетка", StringComparison.OrdinalIgnoreCase))
            {
                return GoldOpen + "Привязка: По сетке (шаг " + GetCurrentGridPrecisionFormatted() + ")" + GoldClose;
            }

            return GoldOpen + "Привязка: " + mode + GoldClose;
        }

        public static string FormatGridPrecisionNotification()
        {
            return GoldOpen + "Шаг сетки: " + GetCurrentGridPrecisionFormatted() + GoldClose;
        }

        private static bool IsTextInputBlocked()
        {
            if (Chat.instance != null && Chat.instance.IsChatDialogWindowVisible()) return true;
            if (Console.IsVisible() || Menu.IsVisible() || TextInput.IsVisible() || StoreGui.IsVisible() || InventoryGui.IsVisible()) return true;
            return Hud.IsPieceSelectionVisible();
        }

        private static object GetPluginInstance()
        {
            if (_pluginInstanceField != null)
            {
                return _pluginInstanceField.GetValue(null);
            }
            if (_pluginInstanceProp != null)
            {
                return _pluginInstanceProp.GetValue(null, null);
            }
            return null;
        }

        private static KeyCode GetKeyConfig(PropertyInfo prop, object instance, KeyCode fallback)
        {
            try
            {
                if (prop != null && instance != null)
                {
                    ConfigEntry<KeyCode> entry = prop.GetValue(instance, null) as ConfigEntry<KeyCode>;
                    if (entry != null)
                    {
                        return entry.Value;
                    }
                }
            }
            catch
            {
                // Возвращаем значение по умолчанию
            }
            return fallback;
        }

        private static bool GetBoolConfig(PropertyInfo prop, object instance, bool fallback)
        {
            try
            {
                if (prop != null && instance != null)
                {
                    ConfigEntry<bool> entry = prop.GetValue(instance, null) as ConfigEntry<bool>;
                    if (entry != null)
                    {
                        return entry.Value;
                    }
                }
            }
            catch
            {
                // Возвращаем значение по умолчанию
            }
            return fallback;
        }

        private static bool IsCycleKeyPressed(KeyCode configured, char asciiChar, char ruLower, char ruUpper, ref int lastFrame)
        {
            if (lastFrame == Time.frameCount || IsTextInputBlocked())
            {
                return false;
            }

            bool pressed = false;
            if (configured != KeyCode.None && Input.GetKeyDown(configured))
            {
                pressed = true;
            }
            else if (configured == (asciiChar == '[' ? KeyCode.LeftBracket : KeyCode.RightBracket))
            {
                string typed = Input.inputString;
                if (!string.IsNullOrEmpty(typed))
                {
                    for (int i = 0; i < typed.Length; i++)
                    {
                        char ch = typed[i];
                        if (ch == asciiChar || ch == ruLower || ch == ruUpper)
                        {
                            pressed = true;
                            break;
                        }
                    }
                }
            }

            if (pressed)
            {
                lastFrame = Time.frameCount;
            }

            return pressed;
        }

        private static void ShowCenterMessage(string text)
        {
            if (MessageHud.instance != null && !string.IsNullOrEmpty(text))
            {
                MessageHud.instance.ShowMessage(MessageHud.MessageType.Center, text, 0, null, false);
            }
        }

        private static int GetIntField(FieldInfo f)
        {
            try
            {
                if (f != null) return (int)f.GetValue(null);
            }
            catch { }
            return 0;
        }

        private static void SetField(FieldInfo f, object val)
        {
            try
            {
                if (f != null) f.SetValue(null, val);
            }
            catch { }
        }

        private static Transform GetTransformField(FieldInfo f)
        {
            try
            {
                if (f != null) return f.GetValue(null) as Transform;
            }
            catch { }
            return null;
        }

        private static List<Transform> GetPointList(FieldInfo f, List<Transform> fallback)
        {
            try
            {
                if (f != null)
                {
                    List<Transform> list = f.GetValue(null) as List<Transform>;
                    if (list != null) return list;
                }
            }
            catch { }
            return fallback;
        }

        private static bool UpdateSnapSelection(
            Piece piece,
            List<Transform> buffer,
            FieldInfo parentField,
            FieldInfo counterField,
            FieldInfo prevCounterField,
            FieldInfo pointField,
            bool resetOnNewPiece,
            bool cycled,
            bool reverse,
            string emptyMsg,
            string pickedPrefix,
            out Transform selectedPoint)
        {
            selectedPoint = null;
            int counter = GetIntField(counterField);
            SetField(prevCounterField, counter);

            Transform prevParent = GetTransformField(parentField);
            if (prevParent != piece.transform)
            {
                if (resetOnNewPiece || counter < 0)
                {
                    counter = 0;
                }
                SetField(parentField, piece.transform);
            }

            if (cycled)
            {
                counter += reverse ? -1 : 1;
            }

            buffer.Clear();
            piece.GetSnapPoints(buffer);
            if (buffer.Count == 0)
            {
                SetField(counterField, 0);
                SetField(pointField, null);
                if (cycled)
                {
                    ShowCenterMessage(GoldOpen + emptyMsg + GoldClose);
                }
                return false;
            }

            if (counter >= buffer.Count)
            {
                counter = 0;
            }
            else if (counter < 0)
            {
                counter = buffer.Count - 1;
            }

            SetField(counterField, counter);
            selectedPoint = buffer[counter];
            SetField(pointField, selectedPoint);

            if (cycled && selectedPoint != null)
            {
                ShowCenterMessage(GoldOpen + pickedPrefix + (counter + 1) + "/" + buffer.Count + GoldClose);
            }

            return selectedPoint != null;
        }

        // Prefix: полностью заменяет оригинальный SnapManually, исключая NRE и добавляя EN/RU перебор точек
        private static bool PrefixSnapManually(ref Player player)
        {
            if (player == null)
            {
                return false;
            }

            if (_playerPlacementGhostField == null)
            {
                _playerPlacementGhostField = AccessTools.Field(typeof(Player), "m_placementGhost");
            }

            GameObject placementGhost = _playerPlacementGhostField != null ? _playerPlacementGhostField.GetValue(player) as GameObject : null;
            if (placementGhost == null)
            {
                return false;
            }

            Piece sourcePiece;
            if (!placementGhost.TryGetComponent(out sourcePiece) || sourcePiece == null)
            {
                return false;
            }

            object pluginInst = GetPluginInstance();
            KeyCode srcKey = GetKeyConfig(_iterSourceKeyProp, pluginInst, KeyCode.LeftBracket);
            KeyCode dstKey = GetKeyConfig(_iterTargetKeyProp, pluginInst, KeyCode.RightBracket);
            KeyCode revKey = GetKeyConfig(_reverseKeyProp, pluginInst, KeyCode.LeftShift);
            bool resetOnNew = GetBoolConfig(_resetOnNewProp, pluginInst, false);
            bool reverse = revKey != KeyCode.None && Input.GetKey(revKey);

            bool srcCycled = IsCycleKeyPressed(srcKey, '[', 'х', 'Х', ref _lastCycleFrameSrc);
            bool dstCycled = IsCycleKeyPressed(dstKey, ']', 'ъ', 'Ъ', ref _lastCycleFrameDst);

            object[] targetArgs = new object[] { player, sourcePiece, null };
            bool hasTarget = false;
            Piece targetPiece = null;
            try
            {
                hasTarget = (bool)_tryGetTargetPieceMethod.Invoke(null, targetArgs);
                targetPiece = targetArgs[2] as Piece;
            }
            catch
            {
                hasTarget = false;
                targetPiece = null;
            }

            List<Transform> srcList = GetPointList(_tempSourcePointsField, _fallbackSrcPoints);
            List<Transform> dstList = GetPointList(_tempTargetPointsField, _fallbackDstPoints);

            // Даже если цель под прицелом отсутствует, перебор точек детали всё равно обрабатываем безопасно
            Transform srcPoint;
            bool srcOk = UpdateSnapSelection(
                sourcePiece,
                srcList,
                _currentSourceParentField,
                _currentSourceCounterField,
                _prevSourceCounterField,
                _currentSourcePointField,
                resetOnNew,
                srcCycled,
                reverse,
                "Нет точек стыка у детали",
                "Точка детали: ",
                out srcPoint);

            if (!hasTarget || targetPiece == null)
            {
                if (dstCycled)
                {
                    ShowCenterMessage(GoldOpen + "Наведите прицел на деталь-цель" + GoldClose);
                }
                return false;
            }

            Transform dstPoint;
            bool dstOk = UpdateSnapSelection(
                targetPiece,
                dstList,
                _currentTargetParentField,
                _currentTargetCounterField,
                _prevTargetCounterField,
                _currentTargetPointField,
                resetOnNew,
                dstCycled,
                reverse,
                "Нет точек стыка у цели",
                "Точка цели: ",
                out dstPoint);

            if (srcOk && dstOk && srcPoint != null && dstPoint != null)
            {
                Vector3 delta = dstPoint.position - srcPoint.position;
                placementGhost.transform.position += delta;
            }

            return false;
        }
    }
}
