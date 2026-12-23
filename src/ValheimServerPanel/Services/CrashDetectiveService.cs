using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Описание установленного мода для сопоставления стектрейсов и ошибок с конкретной DLL.
    /// </summary>
    public sealed class CrashModDescriptor
    {
        public string PackageId { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string Version { get; init; } = "";
        public string Scope { get; init; } = "Unknown";
        public string ConfigFileName { get; init; } = "";
        public IReadOnlyList<string> DllNames { get; init; } = Array.Empty<string>();
        public string PrimaryDll => DllNames.Count > 0 ? DllNames[0] : "";
        public bool IsLibrary { get; init; }
        public IReadOnlyList<string> Tokens { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Карточка диагноза падения или критической ошибки сервера/модов на понятном русском языке.
    /// </summary>
    public sealed class CrashDiagnosisCard
    {
        public string Severity { get; init; } = "Ok";
        public string Category { get; init; } = "Healthy";
        public string TitleRu { get; init; } = "";
        public string SuspectModName { get; init; } = "";
        public string SuspectPackageId { get; init; } = "";
        public string SuspectDll { get; init; } = "";
        public int Confidence { get; init; }
        public string PlainExplanationRu { get; init; } = "";
        public string[] ActionStepsRu { get; init; } = Array.Empty<string>();
        public string EvidenceSnippet { get; init; } = "";
        public string SourceLabel { get; init; } = "";
        public int FilteredNoiseLines { get; init; }
        public string[] Candidates { get; init; } = Array.Empty<string>();

        public bool IsActionable => !string.Equals(Category, "Healthy", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Сводный результат анализа логов Детективом падений.
    /// </summary>
    public sealed class CrashAnalysisSummary
    {
        public IReadOnlyList<CrashDiagnosisCard> Cards { get; init; } = Array.Empty<CrashDiagnosisCard>();
        public int FilteredNoiseLines { get; init; }
        public int ModWarningsCount { get; init; }
        public IReadOnlyList<string> ModWarningsSample { get; init; } = Array.Empty<string>();
        public bool HasCriticalOrHigh => Cards.Any(c =>
            string.Equals(c.Severity, "Critical", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Severity, "High", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Нативный C# детектив падений и исключений Valheim/BepInEx (порт и развитие базы crash_detective.py).
    /// Фильтрует штатный шум headless Unity, сопоставляет стектрейсы с реальными DLL в plugins
    /// и возвращает карточки с понятным объяснением и 3 шагами лечения.
    /// </summary>
    public sealed class CrashDetectiveService
    {
        private static readonly Regex[] HeadlessNoisePatterns =
        {
            new(@"AsyncResourceUpload failed", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"HDR Render Texture not supported", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"Hidden/VideoDecode|Hidden/VideoComposite|video decode shader pass", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"custom render path shader needs to have at least 1 passes", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"AmplifyOcclusion.*(?:CopyTexture|GBuffer Normals)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"Failed to play intro cinematic", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"Missing audio clip in music respawn", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"SFX mixer group was not found", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"The image effect Main Camera .* has been disabled", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"fallback shader 'Diffuse' not found", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"Available space to current user:.*Saving is blocked if below", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"WARNING: Shader Unsupported:", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"The referenced script on this Behaviour", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            new(@"Only custom filters can be played", RegexOptions.IgnoreCase | RegexOptions.Compiled)
        };

        private static readonly HashSet<string> LibraryTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            "jotunn", "yamldotnet", "yamldotnetdetector", "newtonsoftjson", "newtonsoftjsondetector",
            "conditionalconfigsync", "harmony", "0harmony", "bepinex", "mono", "monomod", "unityburst",
            "unitymathematics", "unityburstunsafe"
        };

        private static readonly HashSet<string> StopTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            "mods", "valheim", "plugin", "unity", "burst", "unsafe", "mathematics", "config", "core", "client", "server", "patch"
        };

        private static readonly Regex RxModWarning = new(@"\[(Warning|Error)\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxUnityLogTag = new(@"Unity Log", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxTokenSplit = new(@"[-_.\s]+", RegexOptions.Compiled);
        private static readonly Regex RxNonAlnum = new(@"[^a-z0-9]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxPrefabGuard = new(
            // Проверяем, чтобы [Info] строка создания/проверки эталона не давала ложное срабатывание
            @"\[PREFAB GUARD\][^\r\n]*(?:TRIPPED|заблокирован|пропал|missing|blocked|сработал|ошибк|alert|наруш|потерян)[^\r\n]*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxWorldSaveBlocked = new(
            @"(Saving is blocked because|disk full|Not enough space on the disk|IOException.*(?:\.db2|\.fwl2|\.chunk|\.chunks)|Sharing violation on path.*worlds_local)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxPortInUse = new(
            @"(Only one usage of each socket address|Address already in use|SocketException.*(?:2456|2457|2458|bind)|Failed to bind.*port\s*\d+|Unable to bind socket)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxOutOfMemory = new(
            @"(OutOfMemoryException|Could not allocate memory|DynamicHeapAllocator out of memory|GC failed to allocate)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxZRoutedRpc = new(
            @"(ZRoutedRpc.*mismatch|ServerSync.*(?:version|mismatch|incompatible)|Incompatible version|Jotunn.*(?:version mismatch|missing mod|incompatible)|RPC.*not registered|Peer.*disconnected.*version)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxMissingDependency = new(
            @"(Could not load file or assembly\s+'?(?<asm1>[^',\r\n]+)|FileNotFoundException:\s*Could not load file or assembly\s+'?(?<asm2>[^',\r\n]+)|Could not load \[[^\]]+\] because it has missing dependencies:\s*(?<asm3>[^\r\n]+))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxMissingMethod = new(
            @"MissingMethodException[^\r\n]*",
            RegexOptions.Compiled);

        private static readonly Regex RxTypeLoad = new(
            @"(TypeLoadException[^\r\n]*|HarmonyException[^\r\n]*|InvalidProgramException[^\r\n]*|PatchingException[^\r\n]*)",
            RegexOptions.Compiled);

        private static readonly Regex RxNullRef = new(
            @"NullReferenceException[^\r\n]*",
            RegexOptions.Compiled);

        private static readonly Regex RxGuiHeadless = new(
            @"(OnGUI|Main Camera|AudioSource|SoundMix|Shader|Canvas|Input\.|Cursor\.)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private sealed class SyncModMeta
        {
            public string PackageId { get; set; } = "";
            public string DisplayName { get; set; } = "";
            public string Version { get; set; } = "";
            public string Scope { get; set; } = "Unknown";
            public string ConfigFileName { get; set; } = "";
        }

        private sealed class CandidateScore
        {
            public CrashModDescriptor Mod { get; init; } = new();
            public double Score { get; init; }
            public string[] Hits { get; init; } = Array.Empty<string>();
        }

        /// <summary>
        /// Строит индекс модов из папки server_bepinex\plugins и опционального last_sync_report.json.
        /// </summary>
        public static IReadOnlyList<CrashModDescriptor> BuildPluginIndex(string? pluginsDir, string? syncReportPath = null)
        {
            var metaByPkg = new Dictionary<string, SyncModMeta>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(syncReportPath) && File.Exists(syncReportPath))
            {
                try
                {
                    using var stream = new FileStream(syncReportPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var doc = JsonDocument.Parse(stream);
                    if (doc.RootElement.TryGetProperty("mods", out var modsEl) && modsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in modsEl.EnumerateArray())
                        {
                            string pid = ReadJsonString(item, "packageId");
                            if (string.IsNullOrWhiteSpace(pid))
                                continue;
                            metaByPkg[pid] = new SyncModMeta
                            {
                                PackageId = pid,
                                DisplayName = ReadJsonString(item, "displayName"),
                                Version = ReadJsonString(item, "version"),
                                Scope = ReadJsonString(item, "scope"),
                                ConfigFileName = ReadJsonString(item, "configFileName")
                            };
                        }
                    }
                }
                catch
                {
                    // Повреждённый отчёт не мешает сканировать реальную папку plugins.
                }
            }

            var result = new List<CrashModDescriptor>();
            if (string.IsNullOrWhiteSpace(pluginsDir) || !Directory.Exists(pluginsDir))
                return result;

            try
            {
                var dirs = Directory.GetDirectories(pluginsDir)
                    .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase);

                foreach (string pkgDir in dirs)
                {
                    string pkgId = Path.GetFileName(pkgDir);
                    if (string.IsNullOrWhiteSpace(pkgId))
                        continue;

                    metaByPkg.TryGetValue(pkgId, out var meta);
                    var dlls = new List<string>();
                    try
                    {
                        dlls = Directory.GetFiles(pkgDir, "*.dll", SearchOption.AllDirectories)
                            .Select(Path.GetFileName)
                            .Where(n => !string.IsNullOrWhiteSpace(n) && !n.EndsWith(".old", StringComparison.OrdinalIgnoreCase))
                            .Select(n => n!)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                            .ToList();
                    }
                    catch
                    {
                        // Игнорируем недоступные подпапки.
                    }

                    result.Add(CreateDescriptor(
                        pkgId,
                        meta?.DisplayName ?? pkgId,
                        meta?.Version ?? "",
                        meta?.Scope ?? "Unknown",
                        meta?.ConfigFileName ?? "",
                        dlls));
                }
            }
            catch
            {
                // Возвращаем то, что успели проиндексировать.
            }

            return result;
        }

        /// <summary>
        /// Создаёт дескриптор мода из явного списка (папка -> DLL -> DisplayName).
        /// </summary>
        public static CrashModDescriptor CreateDescriptor(
            string packageId,
            string displayName,
            string version,
            string scope,
            string configFileName,
            IReadOnlyList<string> dllNames)
        {
            var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in RxTokenSplit.Split(packageId))
            {
                if (part.Length >= 4)
                    tokens.Add(part.ToLowerInvariant());
            }

            foreach (string dll in dllNames)
            {
                string stem = Path.GetFileNameWithoutExtension(dll);
                if (stem.Length >= 4)
                    tokens.Add(stem.ToLowerInvariant());
                foreach (string part in RxTokenSplit.Split(stem))
                {
                    if (part.Length >= 5)
                        tokens.Add(part.ToLowerInvariant());
                }
            }

            if (!string.IsNullOrWhiteSpace(displayName))
            {
                string compact = RxNonAlnum.Replace(displayName.ToLowerInvariant(), "");
                if (compact.Length >= 4)
                    tokens.Add(compact);
                tokens.Add(displayName.ToLowerInvariant());
            }

            bool isBridge = string.Equals(packageId, "_ValheimPanelBridge", StringComparison.OrdinalIgnoreCase);
            if (isBridge)
                tokens.Add("valheimpanelbridge");

            bool allDllsAreLibs = dllNames.Count > 0 && dllNames.All(d =>
                LibraryTokens.Contains(RxNonAlnum.Replace(Path.GetFileNameWithoutExtension(d).ToLowerInvariant(), "")));

            bool isLib = !isBridge && (
                scope.Contains("library", StringComparison.OrdinalIgnoreCase) ||
                packageId.StartsWith("valheimmodding-", StringComparison.OrdinalIgnoreCase) ||
                packageId.Contains("conditionalconfigsync", StringComparison.OrdinalIgnoreCase) ||
                allDllsAreLibs);

            var cleanTokens = tokens
                .Where(t => t.Length >= 4 && !StopTokens.Contains(t))
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new CrashModDescriptor
            {
                PackageId = packageId,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? packageId : displayName,
                Version = version,
                Scope = string.IsNullOrWhiteSpace(scope) ? "Unknown" : scope,
                ConfigFileName = configFileName,
                DllNames = dllNames,
                IsLibrary = isLib,
                Tokens = cleanTokens
            };
        }

        /// <summary>
        /// Возвращает true, если строка относится к безвредному шуму headless Unity.
        /// </summary>
        public static bool IsHeadlessNoise(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return false;
            foreach (var rx in HeadlessNoisePatterns)
            {
                if (rx.IsMatch(line))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Анализирует массив строк лога и возвращает список найденных карточек диагнозов.
        /// Если критических сбоев нет, возвращает пустой список.
        /// </summary>
        public static List<CrashDiagnosisCard> AnalyzeLogs(
            IReadOnlyList<string> logLines,
            IReadOnlyList<CrashModDescriptor> installedMods,
            string sourceLabel = "")
        {
            return AnalyzeLogsWithSummary(logLines, installedMods, sourceLabel)
                .Cards
                .Where(c => c.IsActionable)
                .ToList();
        }

        /// <summary>
        /// Упрощённая перегрузка: строит индекс модов прямо из папки plugins и last_sync_report.json.
        /// </summary>
        public static List<CrashDiagnosisCard> AnalyzeLogsFromDisk(
            IReadOnlyList<string> logLines,
            string? pluginsDir,
            string? syncReportPath = null,
            string sourceLabel = "")
        {
            var index = BuildPluginIndex(pluginsDir, syncReportPath);
            return AnalyzeLogs(logLines, index, sourceLabel);
        }

        /// <summary>
        /// Читает LogOutput.log и server_latest.log из указанного корня инструментов и возвращает полный анализ.
        /// </summary>
        public static CrashAnalysisSummary AnalyzeServerLogs(string toolsRoot)
        {
            string pluginsDir = Path.Combine(toolsRoot, "server_bepinex", "plugins");
            string syncReport = Path.Combine(toolsRoot, "logs", "last_sync_report.json");
            var index = BuildPluginIndex(pluginsDir, syncReport);

            var combinedCards = new List<CrashDiagnosisCard>();
            int totalNoise = 0;
            int totalWarnings = 0;
            var warningSamples = new List<string>();

            string[] candidateLogs =
            {
                Path.Combine(toolsRoot, "server_bepinex", "LogOutput.log"),
                Path.Combine(toolsRoot, "logs", "server_latest.log")
            };

            foreach (string path in candidateLogs)
            {
                if (!File.Exists(path))
                    continue;

                var lines = ReadLinesShared(path);
                var summary = AnalyzeLogsWithSummary(lines, index, Path.GetFileName(path));
                totalNoise += summary.FilteredNoiseLines;
                totalWarnings += summary.ModWarningsCount;
                foreach (string w in summary.ModWarningsSample)
                {
                    if (warningSamples.Count < 8 && !warningSamples.Contains(w, StringComparer.Ordinal))
                        warningSamples.Add(w);
                }

                foreach (var card in summary.Cards.Where(c => c.IsActionable))
                {
                    bool duplicate = combinedCards.Any(existing =>
                        string.Equals(existing.Category, card.Category, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(existing.SuspectPackageId, card.SuspectPackageId, StringComparison.OrdinalIgnoreCase));
                    if (!duplicate)
                        combinedCards.Add(card);
                }
            }

            if (combinedCards.Count == 0)
            {
                combinedCards.Add(BuildHealthyCard(totalNoise, totalWarnings, warningSamples.FirstOrDefault() ?? "OK", "server_logs"));
            }

            return new CrashAnalysisSummary
            {
                Cards = combinedCards.OrderByDescending(c => SeverityRank(c.Severity)).ThenByDescending(c => c.Confidence).ToList(),
                FilteredNoiseLines = totalNoise,
                ModWarningsCount = totalWarnings,
                ModWarningsSample = warningSamples
            };
        }

        /// <summary>
        /// Полный анализ массива строк с фильтрацией шума и формированием всех обнаруженных карточек.
        /// </summary>
        public static CrashAnalysisSummary AnalyzeLogsWithSummary(
            IReadOnlyList<string> logLines,
            IReadOnlyList<CrashModDescriptor> installedMods,
            string sourceLabel = "")
        {
            int noiseCount = 0;
            var relevantLines = new List<string>(logLines.Count);
            var modWarnings = new List<string>();

            foreach (string rawLine in logLines)
            {
                string line = rawLine ?? "";
                if (IsHeadlessNoise(line))
                {
                    noiseCount++;
                    continue;
                }

                relevantLines.Add(line);
                if (RxModWarning.IsMatch(line) && !RxUnityLogTag.IsMatch(line))
                    modWarnings.Add(line.Trim());
            }

            string cleanText = string.Join("\n", relevantLines);
            var cards = new List<CrashDiagnosisCard>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void TryAddCard(CrashDiagnosisCard card)
            {
                string key = $"{card.Category}|{card.SuspectPackageId}|{card.SuspectDll}";
                if (seenKeys.Add(key))
                    cards.Add(card);
            }

            // 1. Срабатывание [PREFAB GUARD]
            var mPrefab = RxPrefabGuard.Match(cleanText);
            if (mPrefab.Success)
            {
                string evidence = ExtractContext(relevantLines, mPrefab.Value, 2, 4);
                var (culprit, cands) = MatchCulpritInText(evidence, installedMods);
                string suspect = culprit != null ? culprit.DisplayName : "Предохранитель префабов мира";
                string modId = culprit?.PackageId ?? "";
                string dll = culprit?.PrimaryDll ?? "";

                TryAddCard(new CrashDiagnosisCard
                {
                    Severity = "Critical",
                    Category = "PrefabGuard",
                    TitleRu = "Сработал предохранитель префабов [PREFAB GUARD]",
                    SuspectModName = suspect,
                    SuspectPackageId = modId,
                    SuspectDll = dll,
                    Confidence = culprit != null ? 95 : 92,
                    PlainExplanationRu = "Обнаружена пропажа одного или нескольких зарегистрированных префабов модов перед загрузкой или сохранением мира. Сохранение заблокировано, чтобы лошади, бочки, порталы и постройки из модов не исчезли из мира бесследно.",
                    ActionStepsRu = new[]
                    {
                        "Не перезаписывайте мир и не отключайте предупреждение: проверьте, какой мод не загрузился в LogOutput.log.",
                        culprit != null
                            ? $"Проверьте наличие, версию и зависимости мода {culprit.DisplayName} ({culprit.PackageId}) в Gale, затем выполните sync_mods.ps1."
                            : "Сравните снимки сборки через окно «Что изменилось» (ModDiffWindow) и восстановите пропавший или обновлённый мод.",
                        "Если проблема возникла после обновления, откатите сервер к одному из закреплённых здоровых бэкапов в разделе «Бэкапы»."
                    },
                    EvidenceSnippet = Truncate(evidence, 500),
                    SourceLabel = sourceLabel,
                    FilteredNoiseLines = noiseCount,
                    Candidates = cands
                });
            }

            // 2. Блокировка сохранения мира (диск заполнен или файл удерживается)
            var mSave = RxWorldSaveBlocked.Match(cleanText);
            if (mSave.Success)
            {
                string evidence = ExtractContext(relevantLines, mSave.Value, 2, 2);
                var (culprit, cands) = MatchCulpritInText(evidence, installedMods);

                TryAddCard(new CrashDiagnosisCard
                {
                    Severity = "Critical",
                    Category = "WorldSaveBlocked",
                    TitleRu = "Сохранение мира заблокировано (диск или блокировка файла)",
                    SuspectModName = "Система / Диск сохранений",
                    SuspectPackageId = culprit?.PackageId ?? "",
                    SuspectDll = culprit?.PrimaryDll ?? "",
                    Confidence = 96,
                    PlainExplanationRu = "Сервер Valheim не смог записать файлы чанк-мира (_main.<N>.db2 / .chunk) из-за нехватки свободного места на диске или блокировки файла антивирусом/другим процессом.",
                    ActionStepsRu = new[]
                    {
                        "Освободите минимум 5-10 ГБ на системном диске (%USERPROFILE%\\AppData\\LocalLow\\IronGate\\Valheim\\worlds_local) и в папке backups\\.",
                        "Проверьте, что архиватор, бэкап-скрипт или Защитник Windows не удерживают файлы мира в момент автосохранения.",
                        "Выполните ручную проверку целостности мира в разделе «Автоматизация и Доктор», перезапустите сервер и убедитесь в появлении _main.<N>.ok."
                    },
                    EvidenceSnippet = Truncate(evidence, 500),
                    SourceLabel = sourceLabel,
                    FilteredNoiseLines = noiseCount,
                    Candidates = cands
                });
            }

            // 3. Занятый UDP-порт / SocketException
            var mPort = RxPortInUse.Match(cleanText);
            if (mPort.Success)
            {
                string evidence = ExtractContext(relevantLines, mPort.Value, 2, 2);

                TryAddCard(new CrashDiagnosisCard
                {
                    Severity = "Critical",
                    Category = "PortInUse",
                    TitleRu = "Сетевой порт UDP (2456-2457) уже занят",
                    SuspectModName = "Сетевой порт / Зависший процесс",
                    SuspectPackageId = "",
                    SuspectDll = "",
                    Confidence = 97,
                    PlainExplanationRu = "Другой процесс (чаще всего зависший старый экземпляр valheim_server.exe) уже удерживает UDP-порт 2456 или 2457, поэтому новый сервер не может открыться для игроков.",
                    ActionStepsRu = new[]
                    {
                        "Проверьте в Диспетчере задач или через Get-Process valheim_server, не остался ли висеть старый процесс сервера, и завершите его.",
                        "Найдите владельца порта командой netstat -ano -p udp | findstr :2456 и закройте конфликтующую программу.",
                        "Если порт занят постоянно, измените Port в server_config.json (например, на 2466) и обновите правила Firewall UDP."
                    },
                    EvidenceSnippet = Truncate(evidence, 500),
                    SourceLabel = sourceLabel,
                    FilteredNoiseLines = noiseCount,
                    Candidates = Array.Empty<string>()
                });
            }

            // 4. OutOfMemoryException
            var mOom = RxOutOfMemory.Match(cleanText);
            if (mOom.Success)
            {
                string evidence = ExtractContext(relevantLines, mOom.Value, 2, 4);
                var (culprit, cands) = MatchCulpritInText(evidence, installedMods);

                TryAddCard(new CrashDiagnosisCard
                {
                    Severity = "Critical",
                    Category = "OutOfMemory",
                    TitleRu = "Исчерпана оперативная память (OutOfMemoryException)",
                    SuspectModName = culprit?.DisplayName ?? "Память Mono / Unity Heap",
                    SuspectPackageId = culprit?.PackageId ?? "",
                    SuspectDll = culprit?.PrimaryDll ?? "",
                    Confidence = culprit != null ? 92 : 88,
                    PlainExplanationRu = "Серверу не хватило доступной ОЗУ при выделении памяти под объекты мира (ZDO), ресурсы модов или автосохранение. Часто возникает при утечке памяти в моде или заниженном лимите.",
                    ActionStepsRu = new[]
                    {
                        "Закройте тяжёлые фоновые программы на ПК хоста и увеличьте RamBudgetGb (минимум 6-8 ГБ для сборки из 20+ модов).",
                        culprit != null
                            ? $"Проверьте наличие обновления мода {culprit.DisplayName} с исправлением утечек памяти или временно отключите его в Gale."
                            : "Откройте журнал и проверьте, после какого действия (сейв, телепорт, вход игрока) резко растёт потребление ОЗУ.",
                        "Выполните мягкий перезапуск сервера после /save и /gc, чтобы очистить фрагментацию памяти Mono."
                    },
                    EvidenceSnippet = Truncate(evidence, 500),
                    SourceLabel = sourceLabel,
                    FilteredNoiseLines = noiseCount,
                    Candidates = cands
                });
            }

            // 5. ZRoutedRpc / ServerSync / Incompatible version
            var mRpc = RxZRoutedRpc.Match(cleanText);
            if (mRpc.Success)
            {
                string evidence = ExtractContext(relevantLines, mRpc.Value, 2, 3);
                var (culprit, cands) = MatchCulpritInText(evidence, installedMods);

                TryAddCard(new CrashDiagnosisCard
                {
                    Severity = "High",
                    Category = "ZRoutedRpcMismatch",
                    TitleRu = "Рассинхрон сетевых версий модов (ZRoutedRpc / ServerSync)",
                    SuspectModName = culprit?.DisplayName ?? "Несовпадение версий клиент-сервер",
                    SuspectPackageId = culprit?.PackageId ?? "",
                    SuspectDll = culprit?.PrimaryDll ?? "",
                    Confidence = culprit != null ? 93 : 86,
                    PlainExplanationRu = "Версия мода или сетевого пакета RPC на сервере не совпадает с версией у подключающегося игрока (либо мод отсутствует на одной из сторон). Игра отклоняет подключение, чтобы защитить мир.",
                    ActionStepsRu = new[]
                    {
                        "Запустите у друга чекер готовности Проверить_Готовность_К_Игре.bat из архива приглашения, чтобы мгновенно увидеть расходящийся мод.",
                        "Сверьте версии в Gale и выполните синхронизацию sync_mods.ps1 на сервере, чтобы версии и хэши DLL совпадали 1-в-1.",
                        "Убедитесь, что серверный или ServerSync-мод случайно не добавлен в ForceClientOnlyMods в server_config.json."
                    },
                    EvidenceSnippet = Truncate(evidence, 500),
                    SourceLabel = sourceLabel,
                    FilteredNoiseLines = noiseCount,
                    Candidates = cands
                });
            }

            // 6. FileNotFoundException / missing dependencies
            foreach (Match mDep in RxMissingDependency.Matches(cleanText))
            {
                string evidence = ExtractContext(relevantLines, mDep.Value, 2, 4);
                string missingName = FirstNonEmpty(
                    mDep.Groups["asm1"].Value,
                    mDep.Groups["asm2"].Value,
                    mDep.Groups["asm3"].Value).Trim();

                string ctxWithoutMissing = !string.IsNullOrEmpty(missingName)
                    ? evidence.Replace(missingName, "", StringComparison.OrdinalIgnoreCase)
                    : evidence;

                var (culprit, cands) = MatchCulpritInText(ctxWithoutMissing, installedMods);
                if (culprit == null)
                    (culprit, cands) = MatchCulpritInText(evidence, installedMods);

                string label = string.IsNullOrWhiteSpace(missingName) ? "DLL" : missingName;
                TryAddCard(new CrashDiagnosisCard
                {
                    Severity = "Critical",
                    Category = "MissingDependency",
                    TitleRu = $"Отсутствует обязательная зависимость ({Truncate(label, 64)})",
                    SuspectModName = culprit?.DisplayName ?? $"Отсутствует {label}",
                    SuspectPackageId = culprit?.PackageId ?? "",
                    SuspectDll = culprit?.PrimaryDll ?? label,
                    Confidence = culprit != null ? 91 : 85,
                    PlainExplanationRu = $"Загрузчик BepInEx не смог запустить мод, так как в папке server_bepinex\\plugins не найдена необходимая библиотека или зависимость ({label}).",
                    ActionStepsRu = new[]
                    {
                        $"Установите недостающую зависимость ({label}) в профиль Gale (например, ValheimModding-Jotunn или актуальный YamlDotNet).",
                        "Проверьте, что зависимость не выключена в Gale и не внесена случайно в список ForceClientOnlyMods в server_config.json.",
                        "Запустите sync_mods.ps1 и перезапустите сервер, убедившись, что ошибка Chainloader исчезла."
                    },
                    EvidenceSnippet = Truncate(evidence, 500),
                    SourceLabel = sourceLabel,
                    FilteredNoiseLines = noiseCount,
                    Candidates = cands
                });
            }

            // 7. MissingMethodException
            foreach (Match mMm in RxMissingMethod.Matches(cleanText))
            {
                string evidence = ExtractContext(relevantLines, mMm.Value, 2, 6);
                var (culprit, cands) = MatchCulpritInText(evidence, installedMods);
                string modName = culprit?.DisplayName ?? "Неизвестный мод";

                TryAddCard(new CrashDiagnosisCard
                {
                    Severity = "Critical",
                    Category = "MissingMethodException",
                    TitleRu = "Несовместимость мода с Valheim 1.0.32 (MissingMethodException)",
                    SuspectModName = modName,
                    SuspectPackageId = culprit?.PackageId ?? "",
                    SuspectDll = culprit?.PrimaryDll ?? "",
                    Confidence = culprit != null ? 94 : 72,
                    PlainExplanationRu = $"Мод {modName} пытается вызвать метод игры или библиотеки, который изменился либо был удалён в обновлении Valheim 1.0.32 (или установлена устаревшая версия DLL).",
                    ActionStepsRu = new[]
                    {
                        $"Обновите мод {modName} в Gale (Thunderstore/Hexium) до версии, поддерживающей Valheim 1.0.x.",
                        "Если обновления пока нет, временно отключите мод (или откатите его версию) и пересинхронизируйте сервер через sync_mods.ps1.",
                        "Перед запуском на основном мире проверьте сохранение и свежие бэкапы в разделе «Бэкапы»."
                    },
                    EvidenceSnippet = Truncate(evidence, 500),
                    SourceLabel = sourceLabel,
                    FilteredNoiseLines = noiseCount,
                    Candidates = cands
                });
            }

            // 8. TypeLoadException / Harmony DMD conflict
            foreach (Match mTl in RxTypeLoad.Matches(cleanText))
            {
                string evidence = ExtractContext(relevantLines, mTl.Value, 2, 6);
                var (culprit, cands) = MatchCulpritInText(evidence, installedMods);
                string modName = culprit?.DisplayName ?? "Конфликт Harmony-патчей";
                string shortType = mTl.Value.Split(':')[0].Trim();

                TryAddCard(new CrashDiagnosisCard
                {
                    Severity = "Critical",
                    Category = "TypeLoadException",
                    TitleRu = $"Конфликт типов или Harmony-патчей ({Truncate(shortType, 48)})",
                    SuspectModName = modName,
                    SuspectPackageId = culprit?.PackageId ?? "",
                    SuspectDll = culprit?.PrimaryDll ?? "",
                    Confidence = culprit != null ? 90 : 75,
                    PlainExplanationRu = $"Во время загрузки или применения Harmony-патчей возникла несовместимость типа в {modName} либо конфликт двух модов, меняющих один и тот же метод игры.",
                    ActionStepsRu = new[]
                    {
                        $"Проверьте совместимость {modName} с Valheim 1.0.32 и обновите все его библиотеки-зависимости.",
                        "Сверьте список кандидатов ниже (если два мода патчат один класс через Harmony) и временно отключите последний добавленный мод.",
                        "Выполните sync_mods.ps1 и запустите сервер, убедившись в отсутствии ошибок Chainloader."
                    },
                    EvidenceSnippet = Truncate(evidence, 500),
                    SourceLabel = sourceLabel,
                    FilteredNoiseLines = noiseCount,
                    Candidates = cands
                });
            }

            // 9. NullReferenceException со стектрейсом
            foreach (Match mNre in RxNullRef.Matches(cleanText))
            {
                string evidence = ExtractContext(relevantLines, mNre.Value, 2, 7);
                var (culprit, cands) = MatchCulpritInText(evidence, installedMods);
                string modName = culprit?.DisplayName ?? "Неизвестный плагин";
                bool isGuiHeadless = RxGuiHeadless.IsMatch(evidence);
                string extraNote = isGuiHeadless
                    ? " Ошибка возникла в клиентской подсистеме (UI, камера, звук или рендер) на сервере без видеокарты."
                    : "";

                string step1 = isGuiHeadless && culprit != null
                    ? $"Поскольку это клиентский вызов в headless-режиме, добавьте {culprit.PackageId} в ForceClientOnlyMods в server_config.json."
                    : culprit != null
                        ? $"Проверьте настройки {(!string.IsNullOrWhiteSpace(culprit.ConfigFileName) ? culprit.ConfigFileName : culprit.DisplayName)} и последние обновления мода."
                        : "Проверьте последний добавленный или обновлённый мод перед появлением ошибки.";

                TryAddCard(new CrashDiagnosisCard
                {
                    Severity = "High",
                    Category = "NullReferenceException",
                    TitleRu = $"Обращение к пустому объекту (NullReferenceException) в {modName}",
                    SuspectModName = modName,
                    SuspectPackageId = culprit?.PackageId ?? "",
                    SuspectDll = culprit?.PrimaryDll ?? "",
                    Confidence = culprit != null ? 88 : 55,
                    PlainExplanationRu = $"В коде {modName} произошла попытка обращения к несуществующему объекту (null).{extraNote}",
                    ActionStepsRu = new[]
                    {
                        step1,
                        "Запустите sync_mods.ps1 (особенно если меняли ForceClientOnlyMods) и проверьте, исчезла ли ошибка при повторном запуске.",
                        "Если сбой повторяется на серверном моде, обновите его в Gale или откатите на предыдущую стабильную версию."
                    },
                    EvidenceSnippet = Truncate(evidence, 500),
                    SourceLabel = sourceLabel,
                    FilteredNoiseLines = noiseCount,
                    Candidates = cands
                });
            }

            if (cards.Count == 0)
            {
                cards.Add(BuildHealthyCard(noiseCount, modWarnings.Count, modWarnings.FirstOrDefault() ?? "OK", sourceLabel));
            }
            else
            {
                cards = cards
                    .OrderByDescending(c => SeverityRank(c.Severity))
                    .ThenByDescending(c => c.Confidence)
                    .ToList();
            }

            return new CrashAnalysisSummary
            {
                Cards = cards,
                FilteredNoiseLines = noiseCount,
                ModWarningsCount = modWarnings.Count,
                ModWarningsSample = modWarnings.Take(5).ToList()
            };
        }

        private static (CrashModDescriptor? Culprit, string[] Candidates) MatchCulpritInText(
            string text,
            IReadOnlyList<CrashModDescriptor> pluginIndex)
        {
            if (string.IsNullOrWhiteSpace(text) || pluginIndex.Count == 0)
                return (null, Array.Empty<string>());

            string textLower = text.ToLowerInvariant();
            var scores = new List<CandidateScore>();

            foreach (var entry in pluginIndex)
            {
                double rawScore = 0.0;
                var hits = new List<string>();

                // 1. Прямое совпадение имени DLL (максимальный вес)
                foreach (string dll in entry.DllNames)
                {
                    string dllLower = dll.ToLowerInvariant();
                    string stemLower = Path.GetFileNameWithoutExtension(dll).ToLowerInvariant();

                    if (textLower.Contains(dllLower, StringComparison.Ordinal))
                    {
                        rawScore += 20.0;
                        hits.Add($"DLL:{dll}");
                    }
                    else if (stemLower.Length >= 5 && ContainsWordBoundary(textLower, stemLower))
                    {
                        rawScore += 12.0;
                        hits.Add($"Type:{stemLower}");
                    }
                }

                // 2. Совпадение packageId
                if (!string.IsNullOrWhiteSpace(entry.PackageId) &&
                    textLower.Contains(entry.PackageId.ToLowerInvariant(), StringComparison.Ordinal))
                {
                    rawScore += 15.0;
                    hits.Add($"Pkg:{entry.PackageId}");
                }

                // 3. Токены неймспейсов, классов и displayName
                foreach (string tok in entry.Tokens)
                {
                    if (tok.Length >= 5 && !hits.Contains(tok, StringComparer.OrdinalIgnoreCase) && ContainsWordBoundary(textLower, tok))
                    {
                        rawScore += 4.5;
                        hits.Add(tok);
                    }
                }

                if (rawScore > 0)
                {
                    double weight = entry.IsLibrary ? 0.3 : 1.0;
                    scores.Add(new CandidateScore
                    {
                        Mod = entry,
                        Score = Math.Round(rawScore * weight, 2),
                        Hits = hits.Take(4).ToArray()
                    });
                }
            }

            if (scores.Count == 0)
                return (null, Array.Empty<string>());

            var ordered = scores.OrderByDescending(s => s.Score).ToList();
            string[] candidates = ordered.Take(5)
                .Select(s => $"{s.Mod.DisplayName} ({s.Mod.PrimaryDll}, вес {s.Score:0.0})")
                .ToArray();

            return (ordered[0].Mod, candidates);
        }

        private static bool ContainsWordBoundary(string haystackLower, string needleLower)
        {
            int start = 0;
            while (start <= haystackLower.Length - needleLower.Length)
            {
                int idx = haystackLower.IndexOf(needleLower, start, StringComparison.Ordinal);
                if (idx < 0)
                    return false;

                bool leftOk = idx == 0 || !IsAlphaNum(haystackLower[idx - 1]);
                int rightPos = idx + needleLower.Length;
                bool rightOk = rightPos >= haystackLower.Length || !IsAlphaNum(haystackLower[rightPos]);

                if (leftOk && rightOk)
                    return true;

                start = idx + 1;
            }
            return false;
        }

        private static bool IsAlphaNum(char c) => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');

        private static string ExtractContext(IReadOnlyList<string> lines, string needle, int before, int after)
        {
            if (lines.Count == 0 || string.IsNullOrEmpty(needle))
                return needle;

            string needleFirstLine = needle.Split('\n', '\r')[0];
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].Contains(needleFirstLine, StringComparison.OrdinalIgnoreCase))
                {
                    int start = Math.Max(0, i - before);
                    int end = Math.Min(lines.Count - 1, i + after);
                    var slice = new List<string>(end - start + 1);
                    for (int j = start; j <= end; j++)
                        slice.Add(lines[j]);
                    return string.Join("\n", slice);
                }
            }
            return needle;
        }

        private static CrashDiagnosisCard BuildHealthyCard(int noiseCount, int warningsCount, string sample, string sourceLabel)
        {
            return new CrashDiagnosisCard
            {
                Severity = "Ok",
                Category = "Healthy",
                TitleRu = "Критических падений не обнаружено",
                SuspectModName = "Нет виновного мода",
                SuspectPackageId = "",
                SuspectDll = "",
                Confidence = 100,
                PlainExplanationRu = $"В логе не найдено фатальных исключений. Отфильтровано {noiseCount} строк штатного шума headless Unity; предупреждений от модов: {warningsCount}.",
                ActionStepsRu = new[]
                {
                    "Критическое вмешательство не требуется, сервер отработал штатно.",
                    "При необходимости проверьте единичные предупреждения модов во вкладке «Проблемы».",
                    "Регулярно обновляйте бэкапы мира и запускайте проверку после каждого Update All в Gale."
                },
                EvidenceSnippet = Truncate(sample, 240),
                SourceLabel = sourceLabel,
                FilteredNoiseLines = noiseCount,
                Candidates = Array.Empty<string>()
            };
        }

        private static int SeverityRank(string severity) => severity switch
        {
            "Critical" => 3,
            "High" => 2,
            "Warning" => 1,
            _ => 0
        };

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (string v in values)
            {
                if (!string.IsNullOrWhiteSpace(v))
                    return v;
            }
            return "";
        }

        private static string Truncate(string text, int maxLen)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxLen)
                return text;
            return text[..maxLen] + "...";
        }

        private static string ReadJsonString(JsonElement obj, string propertyName)
        {
            if (obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString() ?? "";
            return "";
        }

        internal static List<string> ReadLinesShared(string path)
        {
            var lines = new List<string>();
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var sr = new StreamReader(fs);
                string? line;
                while ((line = sr.ReadLine()) != null)
                    lines.Add(line);
            }
            catch
            {
                // Возвращаем уже прочитанные строки при блокировке.
            }
            return lines;
        }
    }
}
