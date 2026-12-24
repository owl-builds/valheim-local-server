using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace ValheimRuCloudBridge
{
    /// <summary>
    /// Убирает требование и расход стамины при перестановке уже существующих объектов через ZenRedecorate (клавиша H),
    /// чтобы при 0 выносливости можно было свободно переставлять Камнерез, сундуки и другие постройки.
    /// </summary>
    internal static class ZenRedecorateStaminaPatch
    {
        private static ManualLogSource _log;
        private static bool _patched;
        private static PropertyInfo _isMovingProp;
        private static bool _inMovingPlacement;

        public static void Init(Harmony harmony, ManualLogSource log)
        {
            _log = log ?? _log;
            if (harmony == null || _patched)
            {
                return;
            }

            try
            {
                Type redecorateType = Plugin.FindTypeAcrossAssemblies("ZenRedecorate.Redecorate");
                if (redecorateType == null)
                {
                    return;
                }

                _isMovingProp = redecorateType.GetProperty("IsMoving", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (_isMovingProp == null)
                {
                    return;
                }

                MethodInfo updatePlacement = AccessTools.Method(typeof(Player), "UpdatePlacement", new[] { typeof(bool), typeof(float) });
                if (updatePlacement != null)
                {
                    harmony.Patch(
                        updatePlacement,
                        prefix: new HarmonyMethod(typeof(ZenRedecorateStaminaPatch), nameof(PrefixUpdatePlacement)),
                        finalizer: new HarmonyMethod(typeof(ZenRedecorateStaminaPatch), nameof(FinalizerUpdatePlacement)));
                }

                MethodInfo haveStamina = AccessTools.Method(typeof(Character), nameof(Character.HaveStamina), new[] { typeof(float) });
                if (haveStamina != null)
                {
                    harmony.Patch(haveStamina, prefix: new HarmonyMethod(typeof(ZenRedecorateStaminaPatch), nameof(PrefixHaveStamina)));
                }

                MethodInfo useStamina = AccessTools.Method(typeof(Character), nameof(Character.UseStamina), new[] { typeof(float) });
                if (useStamina != null)
                {
                    harmony.Patch(useStamina, prefix: new HarmonyMethod(typeof(ZenRedecorateStaminaPatch), nameof(PrefixUseStamina)));
                }

                MethodInfo getBuildStamina = AccessTools.Method(typeof(Player), "GetBuildStamina");
                if (getBuildStamina != null)
                {
                    harmony.Patch(getBuildStamina, postfix: new HarmonyMethod(typeof(ZenRedecorateStaminaPatch), nameof(PostfixGetBuildStamina)));
                }

                _patched = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked ZenRedecorateStaminaPatch (allow moving/placing existing pieces at 0 stamina).");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("ZenRedecorateStaminaPatch init skipped: " + ex.Message);
                }
            }
        }

        private static bool IsMovingPiece()
        {
            if (_isMovingProp == null)
            {
                return false;
            }

            try
            {
                return (bool)_isMovingProp.GetValue(null, null);
            }
            catch
            {
                return false;
            }
        }

        private static void PrefixUpdatePlacement(Player __instance)
        {
            _inMovingPlacement = __instance != null && __instance == Player.m_localPlayer && IsMovingPiece();
        }

        private static Exception FinalizerUpdatePlacement(Exception __exception)
        {
            _inMovingPlacement = false;
            return __exception;
        }

        private static bool PrefixHaveStamina(Character __instance, ref bool __result)
        {
            if (_inMovingPlacement && __instance != null && __instance == Player.m_localPlayer)
            {
                __result = true;
                return false;
            }

            return true;
        }

        private static bool PrefixUseStamina(Character __instance)
        {
            if (_inMovingPlacement && __instance != null && __instance == Player.m_localPlayer)
            {
                return false;
            }

            return true;
        }

        private static void PostfixGetBuildStamina(Player __instance, ref float __result)
        {
            if (__instance != null && __instance == Player.m_localPlayer && IsMovingPiece())
            {
                __result = 0f;
            }
        }
    }
}
