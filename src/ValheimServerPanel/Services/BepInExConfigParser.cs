using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ValheimServerPanel.Models;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Парсер и безопасный редактор BepInEx .cfg файлов с полным сохранением комментариев и форматирования.
    /// </summary>
    public static class BepInExConfigParser
    {
        private static readonly Regex RxCreatedBy = new(@"created by plugin\s+(.+?)\s+v([^\s]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxGuid = new(@"Plugin GUID:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxSection = new(@"^\[([^\]]+)\]\s*$", RegexOptions.Compiled);
        private static readonly Regex RxRange = new(@"From\s+([-+]?\d+(?:[.,]\d+)?)\s+to\s+([-+]?\d+(?:[.,]\d+)?)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly JsonSerializerOptions CatalogJsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly HashSet<string> DefaultSystemConfigFiles = new(StringComparer.OrdinalIgnoreCase)
        {
            "BepInEx.cfg",
            "com.valheimservertools.panelbridge.cfg",
            "com.jotunn.jotunn.cfg",
            "_shudnal.ConditionalConfigSync.cfg"
        };

        public static HashSet<string> LoadHiddenConfigFiles(string? toolsRoot = null)
        {
            var result = new HashSet<string>(DefaultSystemConfigFiles, StringComparer.OrdinalIgnoreCase);
            var candidates = new List<string>
            {
                Path.Combine(AppContext.BaseDirectory, "config_catalog_ru.json")
            };
            if (!string.IsNullOrWhiteSpace(toolsRoot))
                candidates.Add(Path.Combine(toolsRoot, "config_catalog_ru.json"));
            candidates.Add(Path.Combine(Environment.CurrentDirectory, "config_catalog_ru.json"));

            string? path = candidates.FirstOrDefault(File.Exists);
            if (string.IsNullOrEmpty(path))
                return result;

            try
            {
                string json = File.ReadAllText(path, Encoding.UTF8);
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                if (doc.RootElement.TryGetProperty("hiddenFiles", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    var fromCatalog = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (JsonElement el in arr.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String)
                        {
                            string? fn = el.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(fn))
                                fromCatalog.Add(fn);
                        }
                    }
                    if (fromCatalog.Count > 0)
                        return fromCatalog;
                }
            }
            catch
            {
                // Возвращаем базовый список служебных файлов при ошибке чтения каталога
            }

            return result;
        }

        public static bool IsSystemConfigFile(string fileName, HashSet<string>? hiddenFiles = null)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return false;
            return (hiddenFiles ?? DefaultSystemConfigFiles).Contains(fileName);
        }

        public static List<BepInExConfigFile> LoadAllConfigs(string configDir, bool includeSystem = false)
        {
            string? toolsRoot = string.IsNullOrWhiteSpace(configDir)
                ? null
                : Directory.GetParent(configDir)?.Parent?.FullName;
            return LoadAllConfigs(configDir, includeSystem, LoadHiddenConfigFiles(toolsRoot));
        }

        public static List<BepInExConfigFile> LoadAllConfigs(string configDir, bool includeSystem, HashSet<string>? hiddenFiles)
        {
            var result = new List<BepInExConfigFile>();
            if (string.IsNullOrWhiteSpace(configDir) || !Directory.Exists(configDir))
                return result;

            var hidden = hiddenFiles ?? DefaultSystemConfigFiles;
            foreach (string path in Directory.GetFiles(configDir, "*.cfg", SearchOption.TopDirectoryOnly).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                string fileName = Path.GetFileName(path);
                if (!includeSystem && hidden.Contains(fileName))
                    continue;

                try
                {
                    var parsed = ParseFile(path);
                    if (parsed.Sections.Count > 0)
                        result.Add(parsed);
                }
                catch { }
            }

            return result.OrderBy(f => f.DisplayTitle, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static BepInExConfigFile ParseFile(string path)
        {
            string raw = File.ReadAllText(path, Encoding.UTF8);
            string newLine = raw.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            string[] lines = raw.Replace("\r\n", "\n").Split('\n');

            var file = new BepInExConfigFile
            {
                FullPath = path,
                FileName = Path.GetFileName(path),
                NewLine = newLine
            };
            file.RawLines.AddRange(lines);

            BepInExConfigSection? currentSection = null;
            var descLines = new List<string>();
            string settingType = "";
            string defaultValue = "";
            string acceptableValues = "";
            string acceptableRange = "";

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.Trim();

                if (trimmed.StartsWith("##", StringComparison.Ordinal))
                {
                    string comment = trimmed[2..].Trim();
                    var mCreated = RxCreatedBy.Match(comment);
                    if (mCreated.Success && string.IsNullOrEmpty(file.PluginName))
                    {
                        file.PluginName = mCreated.Groups[1].Value.Trim();
                        file.PluginVersion = mCreated.Groups[2].Value.Trim();
                        continue;
                    }
                    var mGuid = RxGuid.Match(comment);
                    if (mGuid.Success && string.IsNullOrEmpty(file.PluginGuid))
                    {
                        file.PluginGuid = mGuid.Groups[1].Value.Trim();
                        continue;
                    }

                    if (currentSection != null && !string.IsNullOrEmpty(comment))
                        descLines.Add(comment);
                    continue;
                }

                if (trimmed.StartsWith('#'))
                {
                    string meta = trimmed[1..].Trim();
                    if (meta.StartsWith("Setting type:", StringComparison.OrdinalIgnoreCase))
                        settingType = meta["Setting type:".Length..].Trim();
                    else if (meta.StartsWith("Default value:", StringComparison.OrdinalIgnoreCase))
                        defaultValue = meta["Default value:".Length..].Trim();
                    else if (meta.StartsWith("Acceptable values:", StringComparison.OrdinalIgnoreCase))
                        acceptableValues = meta["Acceptable values:".Length..].Trim();
                    else if (meta.StartsWith("Acceptable value range:", StringComparison.OrdinalIgnoreCase))
                        acceptableRange = meta["Acceptable value range:".Length..].Trim();
                    continue;
                }

                if (trimmed.Length == 0)
                    continue;

                var mSec = RxSection.Match(trimmed);
                if (mSec.Success)
                {
                    currentSection = new BepInExConfigSection { Name = mSec.Groups[1].Value.Trim() };
                    file.Sections.Add(currentSection);
                    descLines.Clear();
                    settingType = "";
                    defaultValue = "";
                    acceptableValues = "";
                    acceptableRange = "";
                    continue;
                }

                int eqIdx = line.IndexOf('=');
                if (eqIdx > 0 && currentSection != null)
                {
                    string key = line[..eqIdx].Trim();
                    string val = line[(eqIdx + 1)..].Trim();

                    string rawDesc = string.Join(" ", descLines);
                    string syncScope = "";
                    if (rawDesc.Contains("[Synced with Server]", StringComparison.OrdinalIgnoreCase))
                    {
                        syncScope = "Synced";
                        rawDesc = rawDesc.Replace("[Synced with Server]", "", StringComparison.OrdinalIgnoreCase);
                    }
                    else if (rawDesc.Contains("[Not Synced with Server]", StringComparison.OrdinalIgnoreCase))
                    {
                        syncScope = "Local";
                        rawDesc = rawDesc.Replace("[Not Synced with Server]", "", StringComparison.OrdinalIgnoreCase);
                    }
                    rawDesc = Regex.Replace(rawDesc, @"\s{2,}", " ").Trim();

                    var entry = new BepInExConfigEntry
                    {
                        Section = currentSection.Name,
                        Key = key,
                        Description = rawDesc,
                        SyncScope = syncScope,
                        SettingType = string.IsNullOrWhiteSpace(settingType) ? "String" : settingType,
                        DefaultValue = defaultValue,
                        LineIndex = i
                    };
                    entry.OriginalValue = val;
                    entry.Value = val;

                    ConfigureEditorKind(entry, acceptableValues, acceptableRange, val);
                    currentSection.Entries.Add(entry);

                    descLines.Clear();
                    settingType = "";
                    defaultValue = "";
                    acceptableValues = "";
                    acceptableRange = "";
                }
            }

            // Удаляем пустые секции
            file.Sections.RemoveAll(s => s.Entries.Count == 0);
            return file;
        }

        private static void ConfigureEditorKind(BepInExConfigEntry entry, string acceptableValues, string acceptableRange, string currentValue)
        {
            string t = entry.SettingType.ToLowerInvariant();
            if (t == "boolean" || t == "bool")
            {
                bool upper = (!string.IsNullOrEmpty(currentValue) && char.IsUpper(currentValue[0]))
                          || (!string.IsNullOrEmpty(entry.DefaultValue) && char.IsUpper(entry.DefaultValue[0]));
                entry.BoolTrueToken = upper ? "True" : "true";
                entry.BoolFalseToken = upper ? "False" : "false";
                entry.EditorKind = ConfigEditorKind.Bool;
                return;
            }

            if (!string.IsNullOrWhiteSpace(acceptableValues))
            {
                var parsedVals = new List<string>();
                foreach (string part in acceptableValues.Split(','))
                {
                    string clean = part.Trim();
                    if (!string.IsNullOrEmpty(clean) && !parsedVals.Contains(clean))
                        parsedVals.Add(clean);
                }

                if (TryDetectBoolPair(parsedVals, out string trueTok, out string falseTok))
                {
                    entry.BoolTrueToken = trueTok;
                    entry.BoolFalseToken = falseTok;
                    entry.EditorKind = ConfigEditorKind.Bool;
                    return;
                }

                foreach (string clean in parsedVals)
                    entry.AcceptableValues.Add(clean);

                if (entry.AcceptableValues.Count > 0)
                {
                    if (!string.IsNullOrEmpty(currentValue) && !entry.AcceptableValues.Contains(currentValue))
                        entry.AcceptableValues.Insert(0, currentValue);
                    entry.EditorKind = ConfigEditorKind.EnumDropdown;
                    return;
                }
            }

            if (t == "toggle")
            {
                bool lower = (!string.IsNullOrEmpty(currentValue) && char.IsLower(currentValue[0]))
                          || (string.IsNullOrEmpty(currentValue) && !string.IsNullOrEmpty(entry.DefaultValue) && char.IsLower(entry.DefaultValue[0]));
                entry.BoolTrueToken = lower ? "on" : "On";
                entry.BoolFalseToken = lower ? "off" : "Off";
                entry.EditorKind = ConfigEditorKind.Bool;
                return;
            }

            if (string.IsNullOrWhiteSpace(acceptableValues) &&
                TryDetectBoolPairFromSingleValue(currentValue, entry.DefaultValue, out string sTrue, out string sFalse))
            {
                entry.BoolTrueToken = sTrue;
                entry.BoolFalseToken = sFalse;
                entry.EditorKind = ConfigEditorKind.Bool;
                return;
            }

            bool isInt = t is "int32" or "int64" or "int16" or "byte" or "uint32" or "uint64" or "int" or "long";
            bool isFloat = t is "single" or "double" or "float" or "decimal";

            if (!string.IsNullOrWhiteSpace(acceptableRange))
            {
                var mRange = RxRange.Match(acceptableRange);
                if (mRange.Success)
                {
                    string sMin = mRange.Groups[1].Value;
                    string sMax = mRange.Groups[2].Value;
                    entry.UseCommaDecimal = currentValue.Contains(',') || sMin.Contains(',') || sMax.Contains(',');
                    if (double.TryParse(sMin.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double minV) &&
                        double.TryParse(sMax.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double maxV) &&
                        maxV > minV)
                    {
                        entry.RangeMin = minV;
                        entry.RangeMax = maxV;
                        entry.IsIntegerRange = isInt;
                        entry.EditorKind = ConfigEditorKind.NumberRange;
                        return;
                    }
                }
            }

            if (isInt || isFloat)
            {
                entry.IsIntegerRange = isInt;
                entry.UseCommaDecimal = currentValue.Contains(',');
                entry.EditorKind = ConfigEditorKind.Number;
                return;
            }

            entry.EditorKind = ConfigEditorKind.Text;
        }

        private static bool TryDetectBoolPairFromSingleValue(string? currentValue, string? defaultValue, out string trueToken, out string falseToken)
        {
            trueToken = "true";
            falseToken = "false";
            string probe = !string.IsNullOrWhiteSpace(currentValue) ? currentValue.Trim() : (defaultValue ?? "").Trim();
            if (string.IsNullOrEmpty(probe)) return false;

            if (string.Equals(probe, "on", StringComparison.OrdinalIgnoreCase) || string.Equals(probe, "off", StringComparison.OrdinalIgnoreCase))
            {
                bool lower = char.IsLower(probe[0]);
                trueToken = lower ? "on" : "On";
                falseToken = lower ? "off" : "Off";
                return true;
            }
            if (string.Equals(probe, "enabled", StringComparison.OrdinalIgnoreCase) || string.Equals(probe, "disabled", StringComparison.OrdinalIgnoreCase))
            {
                bool lower = char.IsLower(probe[0]);
                trueToken = lower ? "enabled" : "Enabled";
                falseToken = lower ? "disabled" : "Disabled";
                return true;
            }
            return false;
        }

        private static bool TryDetectBoolPair(List<string> vals, out string trueToken, out string falseToken)
        {
            trueToken = "true";
            falseToken = "false";
            if (vals.Count != 2) return false;
            var pairs = new (string T, string F)[]
            {
                ("On", "Off"),
                ("True", "False"),
                ("Enabled", "Disabled"),
                ("Yes", "No")
            };
            foreach (var (pT, pF) in pairs)
            {
                string? mT = vals.FirstOrDefault(v => string.Equals(v, pT, StringComparison.OrdinalIgnoreCase));
                string? mF = vals.FirstOrDefault(v => string.Equals(v, pF, StringComparison.OrdinalIgnoreCase));
                if (mT != null && mF != null)
                {
                    trueToken = mT;
                    falseToken = mF;
                    return true;
                }
            }
            return false;
        }

        public static void SaveFile(BepInExConfigFile file)
        {
            foreach (var sec in file.Sections)
            {
                foreach (var entry in sec.Entries)
                {
                    if (!entry.IsModified) continue;
                    if (entry.LineIndex >= 0 && entry.LineIndex < file.RawLines.Count)
                    {
                        file.RawLines[entry.LineIndex] = $"{entry.Key} = {entry.Value}";
                    }
                    entry.OriginalValue = entry.Value;
                }
            }

            string content = string.Join(file.NewLine, file.RawLines);
            File.WriteAllText(file.FullPath, content, new UTF8Encoding(false));
            file.NotifyDirtyChanged();
        }
    }
}
