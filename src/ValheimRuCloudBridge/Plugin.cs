using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

[assembly: AssemblyVersion("1.4.0.0")]
[assembly: AssemblyFileVersion("1.4.0.0")]

namespace ValheimRuCloudBridge
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInDependency("randyknapp.mods.minimalstatuseffects", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.owlbuilds.valheim.rucloudbridge";
        public const string PluginName = "ValheimRuCloudBridge";
        public const string PluginVersion = "1.4.0";

        private const string AaaTutorialKey = "AAA_HasSeenCraftingTutorial";
        private const string UiReplacementsFileName = "ui_replacements_ru.json";

        private static ManualLogSource _log;
        private static Harmony _harmony;
        private static bool _applying;
        private static bool _jotunnHooked;
        private static bool _modHooksApplied;
        private static int _lastLoadedKeys;
        private static int _lastLoadedFiles;
        private static string _lastSummaryKey;
        private static MethodInfo _addWordMethod;

        private void Awake()
        {
            _log = Logger;
            _harmony = new Harmony(PluginGuid);

            try
            {
                // Гарантированно отключаем автозапуск spotlight-туториала AAA_Crafting
                try
                {
                    PlayerPrefs.SetInt(AaaTutorialKey, 1);
                }
                catch (Exception ex)
                {
                    _log.LogWarning("PlayerPrefs tutorial flag skipped: " + ex.Message);
                }

                _addWordMethod = AccessTools.Method(typeof(Localization), "AddWord", new[] { typeof(string), typeof(string) });

                MethodInfo setupLang = AccessTools.Method(typeof(Localization), nameof(Localization.SetupLanguage), new[] { typeof(string) });
                if (setupLang != null)
                {
                    _harmony.Patch(setupLang, postfix: new HarmonyMethod(typeof(Plugin), nameof(PostfixSetupLanguage)));
                }

                MethodInfo fejdStart = AccessTools.Method(typeof(FejdStartup), "Start");
                if (fejdStart != null)
                {
                    _harmony.Patch(fejdStart, postfix: new HarmonyMethod(typeof(Plugin), nameof(PostfixFejdStartupStart)));
                }

                TryHookJotunn();
                TryHookExternalModLoaders();

                UiPatcher.LoadReplacements(_log);
                UiPatcher.Init(_harmony, _log);
                BuildControlsPatcher.Init(_harmony, _log);
                ChestSnapPatch.Init(_harmony, _log);
                ExtraSnapsFixPatch.Init(_harmony, _log);
                MapTableRecipeSharePatch.Init(_harmony, _log);
                VneiKnownPatch.Init(_harmony, _log);
                DeathLoadoutGuardPatch.Init(_harmony, _log);
                ZenRedecorateStaminaPatch.Init(_harmony, _log);
                SailingCompatPatch.Init(_harmony, _log);
                LocalPrefsService.Init(Config, _harmony, _log);

                // Если локализация уже готова на момент Awake, применяем сразу
                if (Localization.instance != null)
                {
                    ApplyOverrides(Localization.instance, Localization.instance.GetSelectedLanguage(), "awake");
                }

                _log.LogInfo("ValheimRuCloudBridge 1.4.0 ready (config\\ru_overrides).");
            }
            catch (Exception ex)
            {
                _log.LogWarning("Initialization error: " + ex.Message);
            }
        }

        private void OnDestroy()
        {
            if (_harmony != null)
            {
                _harmony.UnpatchSelf();
                _harmony = null;
            }
        }

        internal static bool IsRussian()
        {
            try
            {
                Localization loc = Localization.instance;
                if (loc == null)
                {
                    return false;
                }

                return string.Equals(loc.GetSelectedLanguage(), "Russian", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        internal static Type FindTypeAcrossAssemblies(string fullName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                try
                {
                    Type t = assemblies[i].GetType(fullName, false);
                    if (t != null)
                    {
                        return t;
                    }
                }
                catch
                {
                    // Пропускаем динамические/недоступные сборки
                }
            }

            return null;
        }

        private static void PostfixSetupLanguage(Localization __instance, string language, bool __result)
        {
            if (!__result)
            {
                return;
            }

            ApplyOverrides(__instance, language, "SetupLanguage");
        }

        private static void PostfixFejdStartupStart()
        {
            TryHookJotunn();
            TryHookExternalModLoaders();
            UiPatcher.TryHookModPatches(_harmony, _log);
            UiPatcher.RefreshStaticModTables();
            BuildControlsPatcher.TryHookModPatches(_harmony, _log);
            ExtraSnapsFixPatch.Init(_harmony, _log);
            MapTableRecipeSharePatch.Init(_harmony, _log);
            VneiKnownPatch.Init(_harmony, _log);
            DeathLoadoutGuardPatch.TryHookModPatches(_harmony, _log);
            ZenRedecorateStaminaPatch.Init(_harmony, _log);
            SailingCompatPatch.Init(_harmony, _log);
            LocalPrefsService.EnsureMinimalStatusUnpatched();

            if (Localization.instance != null)
            {
                ApplyOverrides(Localization.instance, Localization.instance.GetSelectedLanguage(), "FejdStartup.Start");
            }
        }

        private static void OnJotunnLocalizationAdded()
        {
            if (Localization.instance != null)
            {
                ApplyOverrides(Localization.instance, Localization.instance.GetSelectedLanguage(), "Jotunn");
            }
        }

        private static void PostfixExternalModReload()
        {
            if (Localization.instance != null)
            {
                ApplyOverrides(Localization.instance, Localization.instance.GetSelectedLanguage(), "ModLoader");
            }
        }

        private static void TryHookJotunn()
        {
            if (_jotunnHooked)
            {
                return;
            }

            try
            {
                Type mgrType = FindTypeAcrossAssemblies("Jotunn.Managers.LocalizationManager");
                if (mgrType == null)
                {
                    return;
                }

                EventInfo evt = mgrType.GetEvent("OnLocalizationAdded", BindingFlags.Public | BindingFlags.Static);
                if (evt == null)
                {
                    return;
                }

                MethodInfo handlerMethod = typeof(Plugin).GetMethod(nameof(OnJotunnLocalizationAdded), BindingFlags.NonPublic | BindingFlags.Static);
                if (handlerMethod == null)
                {
                    return;
                }

                Delegate handler = Delegate.CreateDelegate(evt.EventHandlerType, handlerMethod);
                evt.AddEventHandler(null, handler);
                _jotunnHooked = true;
                if (_log != null)
                {
                    _log.LogInfo("Hooked Jotunn.Managers.LocalizationManager.OnLocalizationAdded.");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("Jotunn hook skipped: " + ex.Message);
                }
            }
        }

        private static void TryHookExternalModLoaders()
        {
            if (_modHooksApplied || _harmony == null)
            {
                return;
            }

            bool hookedAny = false;
            try
            {
                HarmonyMethod postfix = new HarmonyMethod(typeof(Plugin), nameof(PostfixExternalModReload));

                // Перехват BetterArchery.LoadTranslations (перечитывает JSON из plugins\)
                Type baType = FindTypeAcrossAssemblies("BetterArchery.BetterArchery");
                if (baType != null)
                {
                    MethodInfo baLoad = baType.GetMethod("LoadTranslations", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (baLoad != null)
                    {
                        _harmony.Patch(baLoad, postfix: postfix);
                        hookedAny = true;
                    }
                }

                // Перехват HUDCompass neobotics.ValheimMods.Localizer.LoadInto (читает .loc из config\)
                Type hcType = FindTypeAcrossAssemblies("neobotics.ValheimMods.Localizer");
                if (hcType != null)
                {
                    MethodInfo hcLoad = hcType.GetMethod("LoadInto", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (hcLoad != null)
                    {
                        _harmony.Patch(hcLoad, postfix: postfix);
                        hookedAny = true;
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("External mod hook skipped: " + ex.Message);
                }
            }

            if (hookedAny)
            {
                _modHooksApplied = true;
            }
        }

        private static void ApplyOverrides(Localization loc, string language, string reason)
        {
            if (_applying || loc == null)
            {
                return;
            }

            if (!string.Equals(language, "Russian", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string dir = Path.Combine(Paths.ConfigPath, "ru_overrides");
            if (!Directory.Exists(dir))
            {
                return;
            }

            _applying = true;
            try
            {
                UiPatcher.LoadReplacements(_log);
                UiPatcher.RefreshStaticModTables();
                SailingCompatPatch.ApplyLocalization(loc);

                string[] allFiles = Directory.GetFiles(dir, "*.*", SearchOption.AllDirectories);
                Array.Sort(allFiles, StringComparer.OrdinalIgnoreCase);

                int filesApplied = 0;
                int keysApplied = 0;

                for (int i = 0; i < allFiles.Length; i++)
                {
                    string file = allFiles[i];
                    if (string.Equals(Path.GetFileName(file), UiReplacementsFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        // Словарь зашитых UI-строк применяется через UiPatcher, не в Localization.AddWord
                        continue;
                    }

                    string ext = Path.GetExtension(file);
                    bool isJson = string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase);
                    bool isYaml = string.Equals(ext, ".yml", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".yaml", StringComparison.OrdinalIgnoreCase);

                    if (!isJson && !isYaml)
                    {
                        continue;
                    }

                    try
                    {
                        string content = File.ReadAllText(file, Encoding.UTF8);
                        Dictionary<string, string> dict = isJson
                            ? DictParser.ParseJsonDictionary(content)
                            : DictParser.ParseYamlDictionary(content);

                        if (dict.Count == 0)
                        {
                            continue;
                        }

                        if (_addWordMethod == null)
                        {
                            _addWordMethod = AccessTools.Method(typeof(Localization), "AddWord", new[] { typeof(string), typeof(string) });
                        }

                        if (_addWordMethod == null)
                        {
                            break;
                        }

                        object[] args = new object[2];
                        foreach (KeyValuePair<string, string> kv in dict)
                        {
                            args[0] = kv.Key;
                            args[1] = kv.Value;
                            _addWordMethod.Invoke(loc, args);
                            keysApplied++;
                        }

                        filesApplied++;
                    }
                    catch (Exception ex)
                    {
                        if (_log != null)
                        {
                            _log.LogWarning("Failed reading " + Path.GetFileName(file) + ": " + ex.Message);
                        }
                    }
                }

                _lastLoadedFiles = filesApplied;
                _lastLoadedKeys = keysApplied;

                string summaryKey = filesApplied + ":" + keysApplied;
                if (_log != null && !string.Equals(summaryKey, _lastSummaryKey, StringComparison.Ordinal))
                {
                    _lastSummaryKey = summaryKey;
                    _log.LogInfo("Applied " + _lastLoadedKeys + " RU keys from " + _lastLoadedFiles + " file(s) [" + reason + "].");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("ApplyOverrides error: " + ex.Message);
                }
            }
            finally
            {
                _applying = false;
            }
        }
    }
}
