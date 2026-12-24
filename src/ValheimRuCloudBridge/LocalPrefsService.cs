using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace ValheimRuCloudBridge
{
    /// <summary>
    /// Управление личными предпочтениями игрока ВНЕ папки профиля Gale (%AppData%\ValheimServerLocalPrefs\):
    /// 1) Переключатель прямо в F1 (ValheimRuCloudBridge): отключение MinimalStatusEffects для возврата ванильного HUD.
    /// 2) Поддержка произвольного списка отключённых клиентских UI-модов в disabled_mods.json.
    /// 3) Авторазвёртывание прелоадера ValheimLocalPrefsPatcher.dll в BepInEx\patchers\, чтобы настройки и ЧС модов
    ///    переживали любой импорт нового кода профиля Gale.
    /// 4) Автосохранение изменённых игроком в окне F1 параметров .cfg в f1_overrides.json (с поддержкой принудительных
    ///    ревизий forced_config_overrides.json).
    /// </summary>
    internal static class LocalPrefsService
    {
        private const string PrefsFolderName = "ValheimServerLocalPrefs";
        private const string DisabledModsFileName = "disabled_mods.json";
        private const string F1OverridesFileName = "f1_overrides.json";
        private const string MinimalStatusGuid = "randyknapp.mods.minimalstatuseffects";
        private const string MinimalStatusDll = "MinimalStatusEffects.dll";
        private const string DisabledSuffix = ".vlocal_disabled";
        private const string PatcherResourceName = "ValheimLocalPrefsPatcher.dll";
        private const string PatcherSubFolder = "Owl-ValheimLocalPrefsPatcher";

        private static readonly HashSet<string> ProtectedDllNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ValheimRuCloudBridge.dll",
            "ValheimPanelBridge.dll",
            "ValheimLocalPrefsPatcher.dll",
            "Jotunn.dll",
            "ConfigurationManager.dll",
            "BepInEx.dll",
            "0Harmony.dll"
        };

        private sealed class OverrideEntry
        {
            public string File;
            public string Section;
            public string Key;
            public string Value;
        }

        private static ManualLogSource _log;
        private static bool _initialized;
        private static bool _configHooked;
        private static bool _suppressEvents;
        private static bool _minimalStatusDisabled;

        private static ConfigEntry<bool> _disableMinimalStatusEntry;
        private static ConfigEntry<bool> _preserveF1SettingsEntry;
        private static ConfigEntry<string> _extraDisabledDllsEntry;

        private static Type _cfgMgrType;
        private static PropertyInfo _cfgMgrDisplayingProp;
        private static PropertyInfo _cfgMgrInstanceProp;
        private static FieldInfo _cfgMgrInstanceField;

        private static readonly HashSet<int> _appliedRevisions = new HashSet<int>();
        private static readonly List<OverrideEntry> _userOverrides = new List<OverrideEntry>();

        public static void Init(ConfigFile config, Harmony harmony, ManualLogSource log)
        {
            _log = log ?? _log;
            if (_initialized || config == null || IsDedicatedServer())
            {
                return;
            }

            try
            {
                string prefsDir = GetPrefsDir();
                if (!Directory.Exists(prefsDir))
                {
                    Directory.CreateDirectory(prefsDir);
                }

                // 1) Гарантируем наличие прелоадера в BepInEx\patchers\ даже если Gale его не перенёс
                EnsurePreloaderDeployed();

                // 2) Читаем текущее состояние внешнего хранилища
                HashSet<string> disabledDlls;
                HashSet<string> disabledGuids;
                LoadDisabledMods(out disabledDlls, out disabledGuids);

                bool f1Enabled;
                LoadF1Overrides(out f1Enabled);

                bool minimalDisabled = disabledDlls.Contains(MinimalStatusDll) || disabledGuids.Contains(MinimalStatusGuid);
                _minimalStatusDisabled = minimalDisabled;
                List<string> extraList = new List<string>();
                foreach (string d in disabledDlls)
                {
                    if (!string.Equals(d, MinimalStatusDll, StringComparison.OrdinalIgnoreCase))
                    {
                        extraList.Add(d);
                    }
                }
                extraList.Sort(StringComparer.OrdinalIgnoreCase);
                string extraCsv = string.Join(", ", extraList.ToArray());

                // 3) Привязываем простые настройки в F1
                const string section = "1. Личные настройки (переживают обновления Gale)";
                _disableMinimalStatusEntry = config.Bind(
                    section,
                    "Вернуть стандартные эффекты HUD (отключить MinimalStatusEffects)",
                    minimalDisabled,
                    "Включите, чтобы вернуть стандартные иконки эффектов игры и отключить MinimalStatusEffects. Сохраняется вне папки Gale и не слетает после обновлений модпака. Требуется перезапуск игры.");

                _preserveF1SettingsEntry = config.Bind(
                    section,
                    "Сохранять мои настройки F1 поверх обновлений Gale",
                    f1Enabled,
                    "Автоматически сохраняет ваши изменения в окне F1 в %AppData%\\ValheimServerLocalPrefs и применяет их после обновлений профиля Gale.");

                _extraDisabledDllsEntry = config.Bind(
                    section,
                    "Доп. отключённые клиентские моды (имена .dll через запятую)",
                    extraCsv,
                    "Необязательно: дополнительные имена .dll клиентских UI-модов для отключения (например: ValheimClock.dll). Системные и серверные моды защищены.");

                // Синхронизируем значения в F1 с внешним хранилищем (внешний файл всегда главный после импорта кода Gale)
                _suppressEvents = true;
                try
                {
                    if (_disableMinimalStatusEntry.Value != minimalDisabled)
                    {
                        _disableMinimalStatusEntry.Value = minimalDisabled;
                    }
                    if (_preserveF1SettingsEntry.Value != f1Enabled)
                    {
                        _preserveF1SettingsEntry.Value = f1Enabled;
                    }
                    if (!string.Equals(_extraDisabledDllsEntry.Value ?? string.Empty, extraCsv, StringComparison.Ordinal))
                    {
                        _extraDisabledDllsEntry.Value = extraCsv;
                    }
                }
                finally
                {
                    _suppressEvents = false;
                }

                _disableMinimalStatusEntry.SettingChanged += OnDisabledModsSettingChanged;
                _extraDisabledDllsEntry.SettingChanged += OnDisabledModsSettingChanged;
                _preserveF1SettingsEntry.SettingChanged += OnPreserveF1SettingChanged;

                // 4) Страховочный фолбэк: если MinimalStatusEffects успел загрузиться на самом первом запуске до прелоадера
                if (minimalDisabled)
                {
                    ApplyMinimalStatusRuntimeFallback();
                }

                // 5) Перехват изменений ConfigEntryBase.SetSerializedValue / BoxedValue в момент открытого F1
                if (harmony != null && !_configHooked)
                {
                    HookConfigEntryChanges(harmony);
                }

                _initialized = true;
                if (_log != null)
                {
                    _log.LogInfo("LocalPrefsService initialized (external dir: " + prefsDir + ", minimalStatusDisabled=" + minimalDisabled + ").");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("LocalPrefsService init warning: " + ex.Message);
                }
            }
        }

        private static bool IsDedicatedServer()
        {
            try
            {
                if (Application.isBatchMode)
                {
                    return true;
                }
                string procName = Process.GetCurrentProcess().ProcessName ?? string.Empty;
                return procName.IndexOf("server", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch
            {
                return false;
            }
        }

        private static string GetPrefsDir()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, PrefsFolderName);
        }

        private static void EnsurePreloaderDeployed()
        {
            try
            {
                string patchersRoot = Paths.PatcherPluginPath;
                if (string.IsNullOrEmpty(patchersRoot))
                {
                    return;
                }

                string targetDir = Path.Combine(patchersRoot, PatcherSubFolder);
                string targetDll = Path.Combine(targetDir, PatcherResourceName);

                Assembly selfAsm = typeof(LocalPrefsService).Assembly;
                string foundRes = null;
                string[] resNames = selfAsm.GetManifestResourceNames();
                for (int i = 0; i < resNames.Length; i++)
                {
                    if (resNames[i].EndsWith(PatcherResourceName, StringComparison.OrdinalIgnoreCase))
                    {
                        foundRes = resNames[i];
                        break;
                    }
                }

                if (foundRes == null)
                {
                    return;
                }

                byte[] payload;
                using (Stream s = selfAsm.GetManifestResourceStream(foundRes))
                {
                    if (s == null) return;
                    using (MemoryStream ms = new MemoryStream())
                    {
                        s.CopyTo(ms);
                        payload = ms.ToArray();
                    }
                }

                if (payload.Length == 0)
                {
                    return;
                }

                if (File.Exists(targetDll))
                {
                    byte[] existing = File.ReadAllBytes(targetDll);
                    if (BytesEqual(existing, payload))
                    {
                        return;
                    }
                }

                if (!Directory.Exists(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                File.WriteAllBytes(targetDll, payload);
                if (_log != null)
                {
                    _log.LogInfo("LocalPrefsService deployed preloader patcher to " + targetDll);
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("LocalPrefsService preloader deploy skipped: " + ex.Message);
                }
            }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i]) return false;
            }
            return true;
        }

        private static void ApplyMinimalStatusRuntimeFallback()
        {
            try
            {
                Harmony.UnpatchID(MinimalStatusGuid);
                ToggleDllFileOnDisk(MinimalStatusDll, true);
            }
            catch
            {
                // Не критично - прелоадер гарантированно отключит на следующем запуске
            }
        }

        private static void OnDisabledModsSettingChanged(object sender, EventArgs args)
        {
            if (_suppressEvents)
            {
                return;
            }

            try
            {
                bool disableMinimal = _disableMinimalStatusEntry != null && _disableMinimalStatusEntry.Value;
                _minimalStatusDisabled = disableMinimal;
                HashSet<string> dlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                HashSet<string> guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (disableMinimal)
                {
                    dlls.Add(MinimalStatusDll);
                    guids.Add(MinimalStatusGuid);
                }

                string extraRaw = _extraDisabledDllsEntry != null ? (_extraDisabledDllsEntry.Value ?? string.Empty) : string.Empty;
                string[] parts = extraRaw.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < parts.Length; i++)
                {
                    string name = Path.GetFileName(parts[i].Trim());
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) name += ".dll";
                    if (!ProtectedDllNames.Contains(name))
                    {
                        dlls.Add(name);
                    }
                }

                SaveDisabledMods(dlls, guids);

                if (disableMinimal)
                {
                    try { Harmony.UnpatchID(MinimalStatusGuid); } catch { }
                    ToggleDllFileOnDisk(MinimalStatusDll, true);
                    ShowPlayerNotice("Настройка сохранена! Перезапустите игру - вернутся стандартные эффекты HUD (переживёт обновления Gale).");
                }
                else
                {
                    ToggleDllFileOnDisk(MinimalStatusDll, false);
                    ShowPlayerNotice("MinimalStatusEffects снова включён. Перезапустите игру для применения.");
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("OnDisabledModsSettingChanged warning: " + ex.Message);
                }
            }
        }

        private static void OnPreserveF1SettingChanged(object sender, EventArgs args)
        {
            if (_suppressEvents)
            {
                return;
            }

            try
            {
                bool enabled = _preserveF1SettingsEntry == null || _preserveF1SettingsEntry.Value;
                SaveF1Overrides(enabled);
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("OnPreserveF1SettingChanged warning: " + ex.Message);
                }
            }
        }

        private static void ToggleDllFileOnDisk(string dllName, bool disable)
        {
            try
            {
                string pluginsDir = Paths.PluginPath;
                if (string.IsNullOrEmpty(pluginsDir) || !Directory.Exists(pluginsDir))
                {
                    return;
                }

                if (disable)
                {
                    string[] hits = Directory.GetFiles(pluginsDir, dllName, SearchOption.AllDirectories);
                    for (int i = 0; i < hits.Length; i++)
                    {
                        string dst = hits[i] + DisabledSuffix;
                        if (File.Exists(dst)) File.Delete(dst);
                        File.Move(hits[i], dst);
                    }
                }
                else
                {
                    string[] hits = Directory.GetFiles(pluginsDir, dllName + DisabledSuffix, SearchOption.AllDirectories);
                    for (int i = 0; i < hits.Length; i++)
                    {
                        string orig = hits[i].Substring(0, hits[i].Length - DisabledSuffix.Length);
                        if (!File.Exists(orig))
                        {
                            File.Move(hits[i], orig);
                        }
                        else
                        {
                            File.Delete(hits[i]);
                        }
                    }
                }
            }
            catch
            {
                // На Windows открытая в памяти DLL может быть занята - тогда её переименует прелоадер при следующем старте
            }
        }

        private static void ShowPlayerNotice(string text)
        {
            try
            {
                if (Player.m_localPlayer != null)
                {
                    Player.m_localPlayer.Message(MessageHud.MessageType.Center, text, 0, null, false);
                }
            }
            catch
            {
                // В главном меню m_localPlayer == null
            }
        }

        public static void EnsureMinimalStatusUnpatched()
        {
            if (!_minimalStatusDisabled)
            {
                return;
            }

            ApplyMinimalStatusRuntimeFallback();
        }

        // ==================== Перехват изменений настроек в окне F1 ====================

        private static void HookConfigEntryChanges(Harmony harmony)
        {
            try
            {
                // ConfigEntryBase.BoxedValue.set является абстрактным - Harmony не может его патчить.
                // Патчим реализованный ConfigEntryBase.OnSettingChanged(object), который вызывается из Value.set,
                // BoxedValue.set и SetSerializedValue.
                MethodInfo onChanged = typeof(ConfigEntryBase).GetMethod(
                    "OnSettingChanged",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new[] { typeof(object) },
                    null);
                if (onChanged != null && !onChanged.IsAbstract)
                {
                    harmony.Patch(onChanged, postfix: new HarmonyMethod(typeof(LocalPrefsService), nameof(PostfixConfigEntryChanged)));
                    _configHooked = true;
                    if (_log != null)
                    {
                        _log.LogInfo("LocalPrefsService hooked ConfigEntryBase.OnSettingChanged for F1 overrides.");
                    }
                }
            }
            catch (Exception ex)
            {
                if (_log != null)
                {
                    _log.LogWarning("LocalPrefsService ConfigEntry hook skipped: " + ex.Message);
                }
            }
        }

        private static bool IsConfigurationManagerOpen()
        {
            try
            {
                if (_cfgMgrType == null)
                {
                    _cfgMgrType = Plugin.FindTypeAcrossAssemblies("ConfigurationManager.ConfigurationManager");
                    if (_cfgMgrType == null) return false;
                    BindingFlags f = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
                    _cfgMgrDisplayingProp = _cfgMgrType.GetProperty("DisplayingWindow", f);
                    _cfgMgrInstanceProp = _cfgMgrType.GetProperty("Instance", f);
                    _cfgMgrInstanceField = _cfgMgrType.GetField("instance", f)
                        ?? _cfgMgrType.GetField("_instance", f)
                        ?? _cfgMgrType.GetField("Instance", f);
                }

                if (_cfgMgrDisplayingProp == null)
                {
                    return false;
                }

                object inst = null;
                if (_cfgMgrInstanceProp != null) inst = _cfgMgrInstanceProp.GetValue(null, null);
                else if (_cfgMgrInstanceField != null) inst = _cfgMgrInstanceField.GetValue(null);

                if (inst == null)
                {
                    UnityEngine.Object found = UnityEngine.Object.FindFirstObjectByType(_cfgMgrType);
                    inst = found;
                }

                if (inst == null) return false;
                return (bool)_cfgMgrDisplayingProp.GetValue(inst, null);
            }
            catch
            {
                return false;
            }
        }

        private static void PostfixConfigEntryChanged(ConfigEntryBase __instance)
        {
            if (_suppressEvents || __instance == null || _preserveF1SettingsEntry == null || !_preserveF1SettingsEntry.Value)
            {
                return;
            }

            _suppressEvents = true;
            try
            {
                // Записываем только осознанные правки игрока при открытом окне F1 (ConfigurationManager),
                // чтобы не сохранять серверные ServerSync-обновления и дефолтные записи плагинов.
                if (!IsConfigurationManagerOpen())
                {
                    return;
                }

                ConfigFile cfgFile = __instance.ConfigFile;
                if (cfgFile == null || string.IsNullOrEmpty(cfgFile.ConfigFilePath))
                {
                    return;
                }

                string fileName = Path.GetFileName(cfgFile.ConfigFilePath);
                if (string.IsNullOrEmpty(fileName)
                    || string.Equals(fileName, "com.owlbuilds.valheim.rucloudbridge.cfg", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                string section = __instance.Definition != null ? __instance.Definition.Section : string.Empty;
                string key = __instance.Definition != null ? __instance.Definition.Key : string.Empty;
                if (string.IsNullOrEmpty(section) || string.IsNullOrEmpty(key))
                {
                    return;
                }

                string serialized = __instance.GetSerializedValue() ?? string.Empty;
                UpsertUserOverride(fileName, section, key, serialized);
                SaveF1Overrides(true);
            }
            catch
            {
                // Не мешаем работе ConfigurationManager
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        private static void UpsertUserOverride(string file, string section, string key, string value)
        {
            for (int i = 0; i < _userOverrides.Count; i++)
            {
                OverrideEntry e = _userOverrides[i];
                if (string.Equals(e.File, file, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(e.Section, section, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    e.Value = value;
                    return;
                }
            }

            _userOverrides.Add(new OverrideEntry
            {
                File = file,
                Section = section,
                Key = key,
                Value = value
            });
        }

        // ==================== Чтение / запись JSON во внешнем хранилище ====================

        private static void LoadDisabledMods(out HashSet<string> dlls, out HashSet<string> guids)
        {
            dlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            guids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string path = Path.Combine(GetPrefsDir(), DisabledModsFileName);
            if (!File.Exists(path))
            {
                return;
            }

            string json = File.ReadAllText(path, Encoding.UTF8);
            List<string> fList = ExtractJsonStringArray(json, "disabledPluginFiles");
            List<string> gList = ExtractJsonStringArray(json, "disabledGuids");

            for (int i = 0; i < fList.Count; i++)
            {
                if (!string.IsNullOrEmpty(fList[i])) dlls.Add(fList[i]);
            }
            for (int i = 0; i < gList.Count; i++)
            {
                if (!string.IsNullOrEmpty(gList[i])) guids.Add(gList[i]);
            }
        }

        private static void SaveDisabledMods(HashSet<string> dlls, HashSet<string> guids)
        {
            List<string> dList = new List<string>(dlls);
            dList.Sort(StringComparer.OrdinalIgnoreCase);
            List<string> gList = new List<string>(guids);
            gList.Sort(StringComparer.OrdinalIgnoreCase);

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"schemaVersion\": 1,");
            sb.Append("  \"disabledPluginFiles\": [");
            for (int i = 0; i < dList.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append("\"").Append(EscapeJson(dList[i])).Append("\"");
            }
            sb.AppendLine("],");
            sb.Append("  \"disabledGuids\": [");
            for (int i = 0; i < gList.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append("\"").Append(EscapeJson(gList[i])).Append("\"");
            }
            sb.AppendLine("]");
            sb.AppendLine("}");

            string dir = GetPrefsDir();
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, DisabledModsFileName), sb.ToString(), new UTF8Encoding(false));
        }

        private static void LoadF1Overrides(out bool enabled)
        {
            enabled = true;
            _appliedRevisions.Clear();
            _userOverrides.Clear();

            string path = Path.Combine(GetPrefsDir(), F1OverridesFileName);
            if (!File.Exists(path))
            {
                return;
            }

            string json = File.ReadAllText(path, Encoding.UTF8);
            enabled = ExtractJsonBool(json, "enabled", true);
            List<int> revs = ExtractJsonIntArray(json, "appliedForcedRevisions");
            for (int i = 0; i < revs.Count; i++) _appliedRevisions.Add(revs[i]);

            int arrStart = FindArrayStart(json, "entries");
            if (arrStart < 0) arrStart = FindArrayStart(json, "overrides");
            if (arrStart >= 0)
            {
                int arrEnd = FindMatchingBracket(json, arrStart, '[', ']');
                if (arrEnd > arrStart)
                {
                    int i = arrStart + 1;
                    while (i < arrEnd)
                    {
                        if (json[i] == '{')
                        {
                            int objEnd = FindMatchingBracket(json, i, '{', '}');
                            if (objEnd <= i || objEnd > arrEnd) break;
                            string slice = json.Substring(i, objEnd - i + 1);
                            string f = ExtractJsonString(slice, "file");
                            string sec = ExtractJsonString(slice, "section");
                            string k = ExtractJsonString(slice, "key");
                            string v = ExtractJsonString(slice, "value");
                            if (!string.IsNullOrEmpty(f) && !string.IsNullOrEmpty(sec) && !string.IsNullOrEmpty(k))
                            {
                                _userOverrides.Add(new OverrideEntry { File = f, Section = sec, Key = k, Value = v });
                            }
                            i = objEnd + 1;
                        }
                        else
                        {
                            i++;
                        }
                    }
                }
            }
        }

        private static void SaveF1Overrides(bool enabled)
        {
            List<int> revList = new List<int>(_appliedRevisions);
            revList.Sort();

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine("  \"schemaVersion\": 1,");
            sb.AppendLine("  \"enabled\": " + (enabled ? "true" : "false") + ",");
            sb.Append("  \"appliedForcedRevisions\": [");
            for (int i = 0; i < revList.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(revList[i]);
            }
            sb.AppendLine("],");
            sb.AppendLine("  \"entries\": [");
            for (int i = 0; i < _userOverrides.Count; i++)
            {
                OverrideEntry e = _userOverrides[i];
                sb.Append("    { \"file\": \"").Append(EscapeJson(e.File))
                  .Append("\", \"section\": \"").Append(EscapeJson(e.Section))
                  .Append("\", \"key\": \"").Append(EscapeJson(e.Key))
                  .Append("\", \"value\": \"").Append(EscapeJson(e.Value))
                  .Append(i + 1 < _userOverrides.Count ? "\" }," : "\" }")
                  .AppendLine();
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");

            string dir = GetPrefsDir();
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, F1OverridesFileName), sb.ToString(), new UTF8Encoding(false));
        }

        private static bool ExtractJsonBool(string json, string propName, bool defaultVal)
        {
            string marker = "\"" + propName + "\"";
            int idx = json.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return defaultVal;
            int colon = json.IndexOf(':', idx + marker.Length);
            if (colon < 0) return defaultVal;
            int p = colon + 1;
            while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
            if (p + 4 <= json.Length && string.Compare(json, p, "true", 0, 4, StringComparison.OrdinalIgnoreCase) == 0) return true;
            if (p + 5 <= json.Length && string.Compare(json, p, "false", 0, 5, StringComparison.OrdinalIgnoreCase) == 0) return false;
            return defaultVal;
        }

        private static List<string> ExtractJsonStringArray(string json, string propName)
        {
            List<string> result = new List<string>();
            int arrStart = FindArrayStart(json, propName);
            if (arrStart < 0) return result;
            int arrEnd = FindMatchingBracket(json, arrStart, '[', ']');
            if (arrEnd <= arrStart) return result;

            int i = arrStart + 1;
            while (i < arrEnd)
            {
                if (json[i] == '"')
                {
                    string val;
                    i = ReadJsonString(json, i, out val);
                    if (!string.IsNullOrEmpty(val)) result.Add(val);
                }
                else
                {
                    i++;
                }
            }
            return result;
        }

        private static List<int> ExtractJsonIntArray(string json, string propName)
        {
            List<int> result = new List<int>();
            int arrStart = FindArrayStart(json, propName);
            if (arrStart < 0) return result;
            int arrEnd = FindMatchingBracket(json, arrStart, '[', ']');
            if (arrEnd <= arrStart) return result;

            string body = json.Substring(arrStart + 1, arrEnd - arrStart - 1);
            string[] parts = body.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                int v;
                if (int.TryParse(parts[i].Trim(), out v)) result.Add(v);
            }
            return result;
        }

        private static string ExtractJsonString(string json, string propName)
        {
            string marker = "\"" + propName + "\"";
            int idx = json.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return string.Empty;
            int colon = json.IndexOf(':', idx + marker.Length);
            if (colon < 0) return string.Empty;
            int p = colon + 1;
            while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
            if (p >= json.Length || json[p] != '"') return string.Empty;
            string val;
            ReadJsonString(json, p, out val);
            return val;
        }

        private static int FindArrayStart(string json, string propName)
        {
            string marker = "\"" + propName + "\"";
            int idx = json.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return -1;
            int colon = json.IndexOf(':', idx + marker.Length);
            if (colon < 0) return -1;
            return json.IndexOf('[', colon + 1);
        }

        private static int FindMatchingBracket(string s, int start, char open, char close)
        {
            int depth = 0;
            bool inStr = false;
            for (int i = start; i < s.Length; i++)
            {
                char c = s[i];
                if (inStr)
                {
                    if (c == '\\') { i++; continue; }
                    if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') { inStr = true; continue; }
                if (c == open) depth++;
                else if (c == close)
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        private static int ReadJsonString(string s, int startQuote, out string value)
        {
            StringBuilder sb = new StringBuilder();
            int i = startQuote + 1;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '"')
                {
                    value = sb.ToString();
                    return i + 1;
                }
                if (c == '\\' && i + 1 < s.Length)
                {
                    char n = s[i + 1];
                    switch (n)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        default: sb.Append(n); break;
                    }
                    i += 2;
                    continue;
                }
                sb.Append(c);
                i++;
            }
            value = sb.ToString();
            return i;
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            StringBuilder sb = new StringBuilder(s.Length + 8);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }
    }
}
