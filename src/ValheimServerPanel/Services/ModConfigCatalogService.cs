using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using ValheimServerPanel.Models;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Загружает config_catalog_ru.json и обогащает конфиги модов русскими названиями,
    /// описаниями, шаблонным переводом повторяющихся секций/ключей, закрепами и рекомендациями.
    /// </summary>
    public sealed class ModConfigCatalogService
    {
        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private CatalogRoot _root = new();
        private readonly Dictionary<string, ModCatalogEntry> _modsByFile = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(Regex Rx, PatternRule Rule)> _commonSectionRx = new();
        private readonly List<(Regex Rx, PatternRule Rule)> _commonKeyRx = new();
        private readonly Dictionary<string, List<(Regex Rx, PatternRule Rule)>> _modKeyRx = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _wordMap = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _enumLabels = new(StringComparer.OrdinalIgnoreCase);

        public bool IsLoaded { get; private set; }
        public string LoadedPath { get; private set; } = "";

        public static ModConfigCatalogService Load(string? toolsRoot = null)
        {
            var svc = new ModConfigCatalogService();
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(toolsRoot))
                candidates.Add(Path.Combine(toolsRoot, "config_catalog_ru.json"));
            candidates.Add(Path.Combine(AppContext.BaseDirectory, "config_catalog_ru.json"));
            candidates.Add(Path.Combine(Environment.CurrentDirectory, "config_catalog_ru.json"));

            string? path = candidates.FirstOrDefault(File.Exists);
            if (string.IsNullOrEmpty(path)) return svc;

            try
            {
                string json = File.ReadAllText(path, System.Text.Encoding.UTF8);
                var root = JsonSerializer.Deserialize<CatalogRoot>(json, JsonOpts);
                if (root == null) return svc;

                svc._root = root;
                svc.LoadedPath = path;
                svc.IsLoaded = true;

                if (root.WordMapRu != null)
                {
                    foreach (var kv in root.WordMapRu)
                        svc._wordMap[kv.Key] = kv.Value;
                }

                if (root.EnumValueLabelsRu != null)
                {
                    foreach (var kv in root.EnumValueLabelsRu)
                        svc._enumLabels[kv.Key] = kv.Value;
                }

                if (root.CommonSectionTemplates != null)
                {
                    foreach (var r in root.CommonSectionTemplates)
                    {
                        if (string.IsNullOrWhiteSpace(r.Regex)) continue;
                        try { svc._commonSectionRx.Add((new Regex(r.Regex, RegexOptions.IgnoreCase | RegexOptions.Compiled), r)); } catch { }
                    }
                }

                if (root.CommonKeyRules != null)
                {
                    foreach (var r in root.CommonKeyRules)
                    {
                        if (string.IsNullOrWhiteSpace(r.Regex)) continue;
                        try { svc._commonKeyRx.Add((new Regex(r.Regex, RegexOptions.IgnoreCase | RegexOptions.Compiled), r)); } catch { }
                    }
                }

                if (root.Mods != null)
                {
                    foreach (var kv in root.Mods)
                    {
                        svc._modsByFile[kv.Key] = kv.Value;
                        if (kv.Value.KeyPatterns != null && kv.Value.KeyPatterns.Count > 0)
                        {
                            var list = new List<(Regex Rx, PatternRule Rule)>();
                            foreach (var kp in kv.Value.KeyPatterns)
                            {
                                if (string.IsNullOrWhiteSpace(kp.Regex)) continue;
                                try { list.Add((new Regex(kp.Regex, RegexOptions.IgnoreCase | RegexOptions.Compiled), kp)); } catch { }
                            }
                            svc._modKeyRx[kv.Key] = list;
                        }
                    }
                }
            }
            catch
            {
                svc.IsLoaded = false;
            }

            return svc;
        }

        public void ApplyCatalog(List<BepInExConfigFile> files)
        {
            foreach (var file in files)
            {
                _modsByFile.TryGetValue(file.FileName, out ModCatalogEntry? modMeta);
                if (modMeta != null)
                {
                    if (!string.IsNullOrWhiteSpace(modMeta.DisplayNameRu))
                        file.DisplayTitleRu = modMeta.DisplayNameRu;
                    if (!string.IsNullOrWhiteSpace(modMeta.SummaryRu))
                        file.SummaryRu = modMeta.SummaryRu;
                }

                var sectionMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (modMeta?.Sections != null)
                {
                    foreach (var kv in modMeta.Sections)
                        sectionMap[kv.Key] = kv.Value;
                }

                var entryMap = new Dictionary<string, EntryCatalogMeta>(StringComparer.OrdinalIgnoreCase);
                if (modMeta?.Entries != null)
                {
                    foreach (var kv in modMeta.Entries)
                        entryMap[kv.Key] = kv.Value;
                }

                _modKeyRx.TryGetValue(file.FileName, out var modPatterns);

                foreach (var sec in file.Sections)
                {
                    if (sectionMap.TryGetValue(sec.Name, out string? secRu) && !string.IsNullOrWhiteSpace(secRu))
                    {
                        sec.DisplayNameRu = secRu;
                    }
                    else
                    {
                        sec.DisplayNameRu = TranslateSectionFallback(sec.Name);
                    }

                    foreach (var entry in sec.Entries)
                    {
                        entry.SectionLabelRu = sec.EffectiveName;
                        entry.EnumLabelsRu = _enumLabels;

                        string exactKey = $"{sec.Name}::{entry.Key}";
                        string wildKey = $"*::{entry.Key}";
                        if (!entryMap.TryGetValue(exactKey, out EntryCatalogMeta? meta))
                            entryMap.TryGetValue(wildKey, out meta);

                        if (meta != null)
                        {
                            if (!string.IsNullOrWhiteSpace(meta.LabelRu))
                                entry.DisplayLabelRu = meta.LabelRu;
                            if (!string.IsNullOrWhiteSpace(meta.DescRu))
                                entry.DisplayDescriptionRu = meta.DescRu;
                            if (meta.IsPinned)
                                entry.IsPinned = true;
                            if (!string.IsNullOrWhiteSpace(meta.RecommendedValue))
                                entry.RecommendedValue = meta.RecommendedValue;
                            if (!string.IsNullOrWhiteSpace(meta.RecommendationNoteRu))
                                entry.RecommendationNoteRu = meta.RecommendationNoteRu;
                            if (!string.IsNullOrWhiteSpace(meta.SyncScope))
                                entry.SyncScope = meta.SyncScope;
                        }

                        if (string.IsNullOrWhiteSpace(entry.DisplayLabelRu) || string.IsNullOrWhiteSpace(entry.DisplayDescriptionRu))
                        {
                            ApplyPatternFallback(entry, sec.EffectiveName, modPatterns);
                        }

                        if (string.IsNullOrWhiteSpace(entry.DisplayLabelRu))
                        {
                            entry.DisplayLabelRu = TranslateKeyTokens(entry.Key);
                        }

                        if (string.IsNullOrWhiteSpace(entry.DisplayDescriptionRu))
                        {
                            entry.DisplayDescriptionRu = BuildNeutralRussianDesc(entry);
                        }
                    }
                }
            }
        }

        private string TranslateSectionFallback(string sectionName)
        {
            foreach (var (rx, rule) in _commonSectionRx)
            {
                var m = rx.Match(sectionName);
                if (m.Success)
                {
                    return FormatTemplate(rule.LabelRu, m, sectionName);
                }
            }
            return TranslatePhrase(sectionName);
        }

        private void ApplyPatternFallback(BepInExConfigEntry entry, string sectionRu, List<(Regex Rx, PatternRule Rule)>? modPatterns)
        {
            if (modPatterns != null)
            {
                foreach (var (rx, rule) in modPatterns)
                {
                    var m = rx.Match(entry.Key);
                    if (m.Success)
                    {
                        if (string.IsNullOrWhiteSpace(entry.DisplayLabelRu) && !string.IsNullOrWhiteSpace(rule.LabelRu))
                            entry.DisplayLabelRu = FormatTemplate(rule.LabelRu, m, sectionRu);
                        if (string.IsNullOrWhiteSpace(entry.DisplayDescriptionRu) && !string.IsNullOrWhiteSpace(rule.DescRu))
                            entry.DisplayDescriptionRu = FormatTemplate(rule.DescRu, m, sectionRu);
                        if (rule.IsPinned) entry.IsPinned = true;
                        return;
                    }
                }
            }

            foreach (var (rx, rule) in _commonKeyRx)
            {
                var m = rx.Match(entry.Key);
                if (m.Success)
                {
                    if (string.IsNullOrWhiteSpace(entry.DisplayLabelRu) && !string.IsNullOrWhiteSpace(rule.LabelRu))
                        entry.DisplayLabelRu = FormatTemplate(rule.LabelRu, m, sectionRu);
                    if (string.IsNullOrWhiteSpace(entry.DisplayDescriptionRu) && !string.IsNullOrWhiteSpace(rule.DescRu))
                        entry.DisplayDescriptionRu = FormatTemplate(rule.DescRu, m, sectionRu);
                    return;
                }
            }
        }

        private string FormatTemplate(string template, Match m, string sectionRu)
        {
            if (string.IsNullOrEmpty(template)) return "";
            string res = template.Replace("{section}", sectionRu, StringComparison.OrdinalIgnoreCase);
            for (int i = 1; i < m.Groups.Count; i++)
            {
                string raw = m.Groups[i].Value.Trim();
                string translated = TranslatePhrase(raw);
                res = res.Replace($"${i}", translated, StringComparison.Ordinal);
                res = res.Replace($"{{raw{i}}}", raw, StringComparison.OrdinalIgnoreCase);
            }
            return Regex.Replace(res, @"\s{2,}", " ").Trim();
        }

        private string TranslatePhrase(string input)
        {
            if (string.IsNullOrWhiteSpace(input)) return input;
            string trimmed = input.Trim();
            if (_wordMap.TryGetValue(trimmed, out string? direct))
                return direct;

            string spaced = Regex.Replace(trimmed, @"([a-z])([A-Z])", "$1 $2");
            spaced = spaced.Replace('_', ' ');
            if (_wordMap.TryGetValue(spaced, out string? spacedDirect))
                return spacedDirect;

            string[] tokens = spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool anyTranslated = false;
            for (int i = 0; i < tokens.Length; i++)
            {
                if (_wordMap.TryGetValue(tokens[i], out string? w))
                {
                    tokens[i] = w;
                    anyTranslated = true;
                }
            }
            return anyTranslated ? string.Join(" ", tokens) : trimmed;
        }

        private string TranslateKeyTokens(string key)
        {
            string res = Regex.Replace(key, @"([a-z])([A-Z])", "$1 $2").Replace('_', ' ');
            res = Regex.Replace(res, @"\s{2,}", " ").Trim();
            if (_wordMap.TryGetValue(res, out string? exact))
                return exact;
            return TranslatePhrase(res);
        }

        private static string BuildNeutralRussianDesc(BepInExConfigEntry entry)
        {
            return entry.EditorKind switch
            {
                ConfigEditorKind.Bool => $"Включает или отключает параметр в разделе \"{entry.SectionLabelRu}\".",
                ConfigEditorKind.EnumDropdown => $"Выбор режима работы в разделе \"{entry.SectionLabelRu}\".",
                ConfigEditorKind.Number or ConfigEditorKind.NumberRange => $"Числовое значение для раздела \"{entry.SectionLabelRu}\".",
                _ => $"Значение параметра в разделе \"{entry.SectionLabelRu}\"."
            };
        }

        private sealed class CatalogRoot
        {
            public Dictionary<string, string>? WordMapRu { get; set; }
            public Dictionary<string, string>? EnumValueLabelsRu { get; set; }
            public List<PatternRule>? CommonSectionTemplates { get; set; }
            public List<PatternRule>? CommonKeyRules { get; set; }
            public Dictionary<string, ModCatalogEntry>? Mods { get; set; }
        }

        private sealed class ModCatalogEntry
        {
            public string DisplayNameRu { get; set; } = "";
            public string SummaryRu { get; set; } = "";
            public Dictionary<string, string>? Sections { get; set; }
            public Dictionary<string, EntryCatalogMeta>? Entries { get; set; }
            public List<PatternRule>? KeyPatterns { get; set; }
        }

        private sealed class EntryCatalogMeta
        {
            public string LabelRu { get; set; } = "";
            public string DescRu { get; set; } = "";
            public bool IsPinned { get; set; }
            public string? RecommendedValue { get; set; }
            public string RecommendationNoteRu { get; set; } = "";
            public string SyncScope { get; set; } = "";
        }

        private sealed class PatternRule
        {
            public string Regex { get; set; } = "";
            public string LabelRu { get; set; } = "";
            public string DescRu { get; set; } = "";
            public bool IsPinned { get; set; }
        }
    }
}
