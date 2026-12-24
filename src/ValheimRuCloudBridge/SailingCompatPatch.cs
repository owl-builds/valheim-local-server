using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace ValheimRuCloudBridge
{
    /// <summary>
    /// Интеграция Smoothbrain-Sailing:
    /// 1) Полная русская локализация навыка ("Мореплавание", описание, подсказка толкания корабля и уведомления).
    /// 2) Одноразовая стартовая компенсация уровня Мореплавания при первом входе персонажа:
    ///    если в player.m_customData нет флага "vrcb_sailing_comp_v1" и уровень Sailing < 15,
    ///    поднимает до clamp(Swim, 15, 25) (минимум 15, максимум 25) и выставляет флаг ровно один раз.
    /// </summary>
    internal static class SailingCompatPatch
    {
        private const string CompensationFlagKey = "vrcb_sailing_comp_v1";
        private const int MinCompensationLevel = 15;
        private const int MaxCompensationLevel = 25;

        private const string SkillNameRu = "Мореплавание";
        private const string SkillDescRu = "Повышает прочность построенных вами кораблей, скорость хода под парусом и радиус открытия карты на воде.";

        private static readonly Skills.SkillType SailingSkillType =
            (Skills.SkillType)Math.Abs(StringExtensionMethods.GetStableHashCode("Sailing"));

        private static readonly string SailingSkillLocKey = "skill_" + ((int)SailingSkillType);
        private static readonly string SailingDescLocKey = "skilldesc_Sailing";

        private static ManualLogSource _log;
        private static bool _patched;
        private static bool _sailingDetected;
        private static MethodInfo _addWordMethod;
        private static MethodInfo _getSkillMethod;

        public static void Init(Harmony harmony, ManualLogSource log)
        {
            _log = log ?? _log;
            if (harmony == null || _patched)
            {
                return;
            }

            try
            {
                Type sailingType = Plugin.FindTypeAcrossAssemblies("Sailing.Sailing");
                if (sailingType == null)
                {
                    return;
                }

                _sailingDetected = true;
                _addWordMethod = AccessTools.Method(typeof(Localization), "AddWord", new[] { typeof(string), typeof(string) });
                _getSkillMethod = AccessTools.Method(typeof(Skills), "GetSkill", new[] { typeof(Skills.SkillType) });

                RegisterRussianInSkillManager(sailingType);

                // Патч одноразовой стартовой компенсации уровня при входе персонажа в мир
                MethodInfo onSpawned = AccessTools.Method(typeof(Player), "OnSpawned");
                if (onSpawned != null)
                {
                    HarmonyMethod post = new HarmonyMethod(typeof(SailingCompatPatch), nameof(PostfixPlayerOnSpawned));
                    post.priority = Priority.Last;
                    harmony.Patch(onSpawned, postfix: post);
                }

                // Патч захардкоженной подсказки "Push ship" в Sailing.Sailing+OverrideHoverText
                Type hoverPatchType = sailingType.GetNestedType("OverrideHoverText", BindingFlags.Public | BindingFlags.NonPublic);
                if (hoverPatchType != null)
                {
                    MethodInfo hoverPost = hoverPatchType.GetMethod("Postfix", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (hoverPost != null)
                    {
                        harmony.Patch(hoverPost, postfix: new HarmonyMethod(typeof(SailingCompatPatch), nameof(PostfixSailingHoverText)));
                    }
                }

                // Патч захардкоженных уведомлений о низком уровне навыка / толкании корабля
                MethodInfo charMsg = AccessTools.Method(
                    typeof(Character),
                    nameof(Character.Message),
                    new[] { typeof(MessageHud.MessageType), typeof(string), typeof(int), typeof(UnityEngine.Sprite), typeof(bool) });
                if (charMsg != null)
                {
                    harmony.Patch(charMsg, prefix: new HarmonyMethod(typeof(SailingCompatPatch), nameof(PrefixCharacterMessage)));
                }

                if (Localization.instance != null)
                {
                    ApplyLocalization(Localization.instance);
                }

                _patched = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked SailingCompatPatch (RU localization + one-time level compensation, SkillType=" + (int)SailingSkillType + ").");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("SailingCompatPatch init skipped: " + ex.Message);
                }
            }
        }

        public static void ApplyLocalization(Localization loc)
        {
            if (!_sailingDetected || loc == null || !Plugin.IsRussian())
            {
                return;
            }

            try
            {
                if (_addWordMethod == null)
                {
                    _addWordMethod = AccessTools.Method(typeof(Localization), "AddWord", new[] { typeof(string), typeof(string) });
                }
                if (_addWordMethod == null)
                {
                    return;
                }

                _addWordMethod.Invoke(loc, new object[] { SailingSkillLocKey, SkillNameRu });
                _addWordMethod.Invoke(loc, new object[] { "skill_Sailing", SkillNameRu });
                _addWordMethod.Invoke(loc, new object[] { SailingDescLocKey, SkillDescRu });
            }
            catch
            {
                // Не прерываем загрузку локализации
            }
        }

        private static void RegisterRussianInSkillManager(Type sailingType)
        {
            try
            {
                FieldInfo skillField = sailingType.GetField("sailing", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                object skillObj = skillField != null ? skillField.GetValue(null) : null;
                if (skillObj == null)
                {
                    return;
                }

                FieldInfo nameField = skillObj.GetType().GetField("Name", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo descField = skillObj.GetType().GetField("Description", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                InvokeRussianOnLocalizeKey(nameField != null ? nameField.GetValue(skillObj) : null, SkillNameRu);
                InvokeRussianOnLocalizeKey(descField != null ? descField.GetValue(skillObj) : null, SkillDescRu);
            }
            catch
            {
                // Фолбэк через Localization.AddWord всё равно сработает
            }
        }

        private static void InvokeRussianOnLocalizeKey(object locKeyObj, string russianText)
        {
            if (locKeyObj == null)
            {
                return;
            }

            MethodInfo russianMethod = locKeyObj.GetType().GetMethod("Russian", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(string) }, null);
            if (russianMethod != null)
            {
                russianMethod.Invoke(locKeyObj, new object[] { russianText });
            }
        }

        private static void PostfixSailingHoverText(ref string __result)
        {
            if (!Plugin.IsRussian() || string.IsNullOrEmpty(__result))
            {
                return;
            }

            if (__result.IndexOf("Push ship", StringComparison.Ordinal) >= 0)
            {
                __result = __result.Replace("Push ship", "Толкнуть корабль");
            }
        }

        private static void PrefixCharacterMessage(ref string msg)
        {
            if (!Plugin.IsRussian() || string.IsNullOrEmpty(msg))
            {
                return;
            }

            switch (msg)
            {
                case "Please don't nudge your ship with your butt.":
                    msg = "Не толкайте корабль спиной!";
                    break;
                case "Your sailing skill is too low to sail this ship with reduced sail.":
                    msg = "Недостаточный навык мореплавания для малого паруса на этом судне.";
                    break;
                case "Your sailing skill is too low to sail this ship with full sail.":
                    msg = "Недостаточный навык мореплавания для полного паруса на этом судне.";
                    break;
                case "Your sailing skill is too low to command this ship.":
                    msg = "Недостаточный навык мореплавания для управления этим судном.";
                    break;
            }
        }

        private static void PostfixPlayerOnSpawned(Player __instance)
        {
            try
            {
                if (!_sailingDetected || __instance == null || __instance != Player.m_localPlayer)
                {
                    return;
                }

                if (__instance.m_customData == null)
                {
                    __instance.m_customData = new Dictionary<string, string>();
                }

                if (__instance.m_customData.ContainsKey(CompensationFlagKey))
                {
                    return;
                }

                Skills skills = __instance.GetSkills();
                if (skills == null)
                {
                    return;
                }

                float curSailing = skills.GetSkillLevel(SailingSkillType);
                if (curSailing >= MinCompensationLevel)
                {
                    // Уже >= 15, просто фиксируем флаг, чтобы не проверять повторно
                    __instance.m_customData[CompensationFlagKey] = "already_" + ((int)Math.Floor(curSailing));
                    return;
                }

                float swimLevel = skills.GetSkillLevel(Skills.SkillType.Swim);
                int targetLevel = (int)Math.Floor(swimLevel);
                if (targetLevel < MinCompensationLevel)
                {
                    targetLevel = MinCompensationLevel;
                }
                else if (targetLevel > MaxCompensationLevel)
                {
                    targetLevel = MaxCompensationLevel;
                }

                Skills.Skill skillObj = _getSkillMethod != null
                    ? _getSkillMethod.Invoke(skills, new object[] { SailingSkillType }) as Skills.Skill
                    : null;

                if (skillObj == null || skillObj.m_info == null)
                {
                    // Фолбэк через RaiseSkill для гарантированного создания валидной записи с SkillDef
                    skills.RaiseSkill(SailingSkillType, 0.01f);
                    skillObj = _getSkillMethod != null
                        ? _getSkillMethod.Invoke(skills, new object[] { SailingSkillType }) as Skills.Skill
                        : null;
                }

                if (skillObj != null && skillObj.m_info != null)
                {
                    skillObj.m_level = targetLevel;
                    skillObj.m_accumulator = 0f;
                    __instance.m_customData[CompensationFlagKey] = targetLevel.ToString();

                    if (Plugin.IsRussian())
                    {
                        __instance.Message(
                            MessageHud.MessageType.Center,
                            "Навык «Мореплавание» повышен до " + targetLevel + " ур. (стартовая компенсация)",
                            0,
                            null,
                            false);
                    }
                    else
                    {
                        __instance.Message(
                            MessageHud.MessageType.Center,
                            "Sailing skill compensated to level " + targetLevel,
                            0,
                            null,
                            false);
                    }

                    if (_log != null)
                    {
                        _log.LogInfo("SailingCompatPatch: granted one-time compensation level " + targetLevel + " (Swim=" + swimLevel + ").");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("Sailing compensation warning: " + ex.Message);
                }
            }
        }
    }
}
