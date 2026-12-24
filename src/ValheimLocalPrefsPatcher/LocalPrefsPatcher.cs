using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;

[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace ValheimLocalPrefsPatcher
{
    /// <summary>
    /// Прелоадер BepInEx (запускается ДО Chainloader и ДО загрузки плагинов):
    /// 1) Читает %AppData%\ValheimServerLocalPrefs\disabled_mods.json и отключает/включает клиентские UI-моды
    ///    через переименование .dll <-> .dll.vlocal_disabled (переживает любые обновления кода профиля Gale).
    /// 2) Применяет одноразовые принудительные ревизии из BepInEx\config\ru_overrides\forced_config_overrides.json.
    /// 3) Применяет личные сохранённые настройки F1 из %AppData%\ValheimServerLocalPrefs\f1_overrides.json
    ///    поверх обновлённых .cfg профиля.
    /// На выделенном сервере (valheim_server / -batchmode) полностью пропускается.
    /// </summary>
    public static class LocalPrefsPatcher
    {
        private const string DisabledSuffix = ".vlocal_disabled";
        private const string PrefsFolderName = "ValheimServerLocalPrefs";
        private const string DisabledModsFileName = "disabled_mods.json";
        private const string F1OverridesFileName = "f1_overrides.json";
        private const string ForcedOverridesRelPath = "ru_overrides\\forced_config_overrides.json";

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

        private static readonly Dictionary<string, string> KnownGuidToDll = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "randyknapp.mods.minimalstatuseffects", "MinimalStatusEffects.dll" }
        };

        public static IEnumerable<string> TargetDLLs
        {
            get { yield break; }
        }

        public static void Patch(AssemblyDefinition assembly)
        {
            // Прелоадер не модифицирует IL сборок, вся работа выполняется в Initialize() до Chainloader
        }

        public static void Initialize()
        {
            ManualLogSource log = null;
            try
            {
                if (IsDedicatedServerProcess())
                {
                    return;
                }

                log = Logger.CreateLogSource("ValheimLocalPrefsPatcher");

                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (string.IsNullOrEmpty(appData))
                {
                    return;
                }

                string prefsDir = Path.Combine(appData, PrefsFolderName);
                if (!Directory.Exists(prefsDir))
                {
                    return;
                }

                string pluginsDir = Paths.PluginPath;
                string configDir = Paths.ConfigPath;

                ApplyDisabledMods(prefsDir, pluginsDir, log);
                ApplyConfigOverrides(prefsDir, configDir, log);
            }
            catch (Exception ex)
            {
                if (log != null)
                {
                    log.LogWarning("LocalPrefsPatcher initialize warning: " + ex.Message);
                }
            }
        }

        private static bool IsDedicatedServerProcess()
        {
            try
            {
                string procName = Process.GetCurrentProcess().ProcessName ?? string.Empty;
                if (procName.IndexOf("server", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }

                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i] ?? string.Empty;
                    if (string.Equals(a, "-batchmode", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(a, "-nographics", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // По умолчанию считаем клиентом
            }

            return false;
        }

        private static void ApplyDisabledMods(string prefsDir, string pluginsDir, ManualLogSource log)
        {
            if (string.IsNullOrEmpty(pluginsDir) || !Directory.Exists(pluginsDir))
            {
                return;
            }

            string disabledFile = Path.Combine(prefsDir, DisabledModsFileName);
            HashSet<string> disabledDlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (File.Exists(disabledFile))
            {
                string json = File.ReadAllText(disabledFile, Encoding.UTF8);
                List<string> rawFiles = ExtractJsonStringArray(json, "disabledPluginFiles");
                List<string> rawGuids = ExtractJsonStringArray(json, "disabledGuids");

                for (int i = 0; i < rawFiles.Count; i++)
                {
                    string f = Path.GetFileName((rawFiles[i] ?? string.Empty).Trim());
                    if (!string.IsNullOrEmpty(f))
                    {
                        if (!f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                        {
                            f += ".dll";
                        }
                        if (!ProtectedDllNames.Contains(f))
                        {
                            disabledDlls.Add(f);
                        }
                    }
                }

                for (int i = 0; i < rawGuids.Count; i++)
                {
                    string g = (rawGuids[i] ?? string.Empty).Trim();
                    string mapped;
                    if (KnownGuidToDll.TryGetValue(g, out mapped) && !ProtectedDllNames.Contains(mapped))
                    {
                        disabledDlls.Add(mapped);
                    }
                }
            }

            int disabledCount = 0;
            int restoredCount = 0;

            // 1) Восстанавливаем ранее отключённые .dll.vlocal_disabled, если их больше нет в ЧС
            string[] existingDisabled = Directory.GetFiles(pluginsDir, "*.dll" + DisabledSuffix, SearchOption.AllDirectories);
            for (int i = 0; i < existingDisabled.Length; i++)
            {
                string disPath = existingDisabled[i];
                string origPath = disPath.Substring(0, disPath.Length - DisabledSuffix.Length);
                string dllName = Path.GetFileName(origPath);

                if (!disabledDlls.Contains(dllName))
                {
                    try
                    {
                        if (File.Exists(origPath))
                        {
                            File.Delete(disPath);
                        }
                        else
                        {
                            File.Move(disPath, origPath);
                        }
                        restoredCount++;
                    }
                    catch (Exception ex)
                    {
                        log.LogWarning("Failed to restore " + dllName + ": " + ex.Message);
                    }
                }
            }

            // 2) Отключаем активные .dll из ЧС (включая свежескачанные после импорта кода Gale)
            if (disabledDlls.Count > 0)
            {
                string[] activeDlls = Directory.GetFiles(pluginsDir, "*.dll", SearchOption.AllDirectories);
                for (int i = 0; i < activeDlls.Length; i++)
                {
                    string dllPath = activeDlls[i];
                    string dllName = Path.GetFileName(dllPath);
                    if (!disabledDlls.Contains(dllName) || ProtectedDllNames.Contains(dllName))
                    {
                        continue;
                    }

                    string targetDis = dllPath + DisabledSuffix;
                    try
                    {
                        if (File.Exists(targetDis))
                        {
                            File.Delete(targetDis);
                        }
                        File.Move(dllPath, targetDis);
                        disabledCount++;
                        log.LogInfo("Disabled client mod by local prefs: " + dllName);
                    }
                    catch (Exception ex)
                    {
                        log.LogWarning("Failed to disable " + dllName + ": " + ex.Message);
                    }
                }
            }

            if (disabledCount > 0 || restoredCount > 0)
            {
                log.LogInfo("Local mod blacklist applied: disabled=" + disabledCount + ", restored=" + restoredCount + ".");
            }
        }

        private sealed class OverrideEntry
        {
            public string File;
            public string Section;
            public string Key;
            public string Value;
        }

        private sealed class ForcedRevision
        {
            public int Id;
            public List<OverrideEntry> Overrides = new List<OverrideEntry>();
        }

        private static void ApplyConfigOverrides(string prefsDir, string configDir, ManualLogSource log)
        {
            if (string.IsNullOrEmpty(configDir) || !Directory.Exists(configDir))
            {
                return;
            }

            string f1File = Path.Combine(prefsDir, F1OverridesFileName);
            bool f1Enabled = true;
            HashSet<int> appliedRevisions = new HashSet<int>();
            List<OverrideEntry> userEntries = new List<OverrideEntry>();
            bool f1Dirty = false;

            if (File.Exists(f1File))
            {
                string raw = File.ReadAllText(f1File, Encoding.UTF8);
                f1Enabled = ExtractJsonBool(raw, "enabled", true);
                List<int> revIds = ExtractJsonIntArray(raw, "appliedForcedRevisions");
                for (int i = 0; i < revIds.Count; i++) appliedRevisions.Add(revIds[i]);
                userEntries = ParseOverrideEntries(raw);
            }

            // 1) Применяем новые принудительные ревизии из сборки (forced_config_overrides.json)
            string forcedPath = Path.Combine(configDir, ForcedOverridesRelPath);
            int forcedAppliedCount = 0;
            if (File.Exists(forcedPath))
            {
                string forcedRaw = File.ReadAllText(forcedPath, Encoding.UTF8);
                List<ForcedRevision> revisions = ParseForcedRevisions(forcedRaw);
                revisions.Sort((a, b) => a.Id.CompareTo(b.Id));

                for (int i = 0; i < revisions.Count; i++)
                {
                    ForcedRevision rev = revisions[i];
                    if (rev.Id <= 0 || appliedRevisions.Contains(rev.Id))
                    {
                        continue;
                    }

                    for (int j = 0; j < rev.Overrides.Count; j++)
                    {
                        OverrideEntry entry = rev.Overrides[j];
                        if (ApplySingleCfgValue(configDir, entry.File, entry.Section, entry.Key, entry.Value))
                        {
                            forcedAppliedCount++;
                        }

                        // Снимаем именно этот переопределённый ключ из локальных F1-правок игрока (единоразово для ревизии)
                        userEntries.RemoveAll(u =>
                            string.Equals(u.File, entry.File, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(u.Section, entry.Section, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(u.Key, entry.Key, StringComparison.OrdinalIgnoreCase));
                    }

                    appliedRevisions.Add(rev.Id);
                    f1Dirty = true;
                }
            }

            if (f1Dirty)
            {
                SaveF1OverridesFile(f1File, f1Enabled, appliedRevisions, userEntries);
            }

            // 2) Применяем сохранённые личные F1-правки игрока поверх конфигов профиля
            int userAppliedCount = 0;
            if (f1Enabled && userEntries.Count > 0)
            {
                for (int i = 0; i < userEntries.Count; i++)
                {
                    OverrideEntry u = userEntries[i];
                    if (ApplySingleCfgValue(configDir, u.File, u.Section, u.Key, u.Value))
                    {
                        userAppliedCount++;
                    }
                }
            }

            if (forcedAppliedCount > 0 || userAppliedCount > 0)
            {
                log.LogInfo("Local config overrides applied: forced=" + forcedAppliedCount + ", userF1=" + userAppliedCount + ".");
            }
        }

        private static bool ApplySingleCfgValue(string configDir, string cfgFileName, string section, string key, string value)
        {
            if (string.IsNullOrEmpty(cfgFileName) || string.IsNullOrEmpty(section) || string.IsNullOrEmpty(key))
            {
                return false;
            }

            string safeName = Path.GetFileName(cfgFileName);
            string fullPath = Path.Combine(configDir, safeName);
            if (!File.Exists(fullPath))
            {
                return false;
            }

            string[] lines = File.ReadAllLines(fullPath, Encoding.UTF8);
            string currentSection = string.Empty;
            bool changed = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[trimmed.Length - 1] == ']')
                {
                    currentSection = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    continue;
                }

                if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed[0] == ';')
                {
                    continue;
                }

                if (!string.Equals(currentSection, section, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int eq = lines[i].IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string lineKey = lines[i].Substring(0, eq).Trim();
                if (!string.Equals(lineKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string curVal = lines[i].Substring(eq + 1).Trim();
                string nextVal = value ?? string.Empty;
                if (!string.Equals(curVal, nextVal, StringComparison.Ordinal))
                {
                    lines[i] = lineKey + " = " + nextVal;
                    changed = true;
                }
                break;
            }

            if (changed)
            {
                File.WriteAllLines(fullPath, lines, new UTF8Encoding(false));
            }

            return changed;
        }

        // ==================== Лёгкий JSON-парсер без внешних зависимостей ====================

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
                if (int.TryParse(parts[i].Trim(), out v))
                {
                    result.Add(v);
                }
            }
            return result;
        }

        private static List<OverrideEntry> ParseOverrideEntries(string json)
        {
            List<OverrideEntry> list = new List<OverrideEntry>();
            int arrStart = FindArrayStart(json, "entries");
            if (arrStart < 0) arrStart = FindArrayStart(json, "overrides");
            if (arrStart < 0) return list;
            int arrEnd = FindMatchingBracket(json, arrStart, '[', ']');
            if (arrEnd <= arrStart) return list;

            ParseOverrideArraySlice(json, arrStart + 1, arrEnd, list);
            return list;
        }

        private static List<ForcedRevision> ParseForcedRevisions(string json)
        {
            List<ForcedRevision> revisions = new List<ForcedRevision>();
            int arrStart = FindArrayStart(json, "revisions");
            if (arrStart < 0) return revisions;
            int arrEnd = FindMatchingBracket(json, arrStart, '[', ']');
            if (arrEnd <= arrStart) return revisions;

            int i = arrStart + 1;
            while (i < arrEnd)
            {
                if (json[i] == '{')
                {
                    int objEnd = FindMatchingBracket(json, i, '{', '}');
                    if (objEnd <= i) break;
                    string objSlice = json.Substring(i, objEnd - i + 1);
                    int revId = ExtractJsonInt(objSlice, "id", 0);
                    if (revId > 0)
                    {
                        ForcedRevision rev = new ForcedRevision { Id = revId };
                        int ovStart = FindArrayStart(objSlice, "overrides");
                        if (ovStart >= 0)
                        {
                            int ovEnd = FindMatchingBracket(objSlice, ovStart, '[', ']');
                            if (ovEnd > ovStart)
                            {
                                ParseOverrideArraySlice(objSlice, ovStart + 1, ovEnd, rev.Overrides);
                            }
                        }
                        revisions.Add(rev);
                    }
                    i = objEnd + 1;
                }
                else
                {
                    i++;
                }
            }

            return revisions;
        }

        private static void ParseOverrideArraySlice(string text, int start, int end, List<OverrideEntry> target)
        {
            int i = start;
            while (i < end)
            {
                if (text[i] == '{')
                {
                    int objEnd = FindMatchingBracket(text, i, '{', '}');
                    if (objEnd <= i || objEnd > end) break;
                    string slice = text.Substring(i, objEnd - i + 1);
                    OverrideEntry entry = new OverrideEntry
                    {
                        File = ExtractJsonString(slice, "file"),
                        Section = ExtractJsonString(slice, "section"),
                        Key = ExtractJsonString(slice, "key"),
                        Value = ExtractJsonString(slice, "value")
                    };
                    if (!string.IsNullOrEmpty(entry.File) && !string.IsNullOrEmpty(entry.Section) && !string.IsNullOrEmpty(entry.Key))
                    {
                        target.Add(entry);
                    }
                    i = objEnd + 1;
                }
                else
                {
                    i++;
                }
            }
        }

        private static int ExtractJsonInt(string json, string propName, int defaultVal)
        {
            string marker = "\"" + propName + "\"";
            int idx = json.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return defaultVal;
            int colon = json.IndexOf(':', idx + marker.Length);
            if (colon < 0) return defaultVal;
            int p = colon + 1;
            while (p < json.Length && char.IsWhiteSpace(json[p])) p++;
            int s = p;
            if (p < json.Length && json[p] == '-') p++;
            while (p < json.Length && char.IsDigit(json[p])) p++;
            int val;
            return int.TryParse(json.Substring(s, p - s), out val) ? val : defaultVal;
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

        private static void SaveF1OverridesFile(string path, bool enabled, HashSet<int> appliedRevs, List<OverrideEntry> entries)
        {
            List<int> revList = new List<int>(appliedRevs);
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
            for (int i = 0; i < entries.Count; i++)
            {
                OverrideEntry e = entries[i];
                sb.Append("    { \"file\": \"").Append(EscapeJson(e.File))
                  .Append("\", \"section\": \"").Append(EscapeJson(e.Section))
                  .Append("\", \"key\": \"").Append(EscapeJson(e.Key))
                  .Append("\", \"value\": \"").Append(EscapeJson(e.Value))
                  .Append(i + 1 < entries.Count ? "\" }," : "\" }")
                  .AppendLine();
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }
    }
}
