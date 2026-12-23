using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Результат проверки готовности Windows-хоста перед запуском сервера.
    /// </summary>
    public sealed class HostReadinessReport
    {
        public DateTime CheckedAtUtc { get; set; } = DateTime.UtcNow;

        public bool PendingReboot { get; set; }
        public List<string> PendingRebootReasons { get; set; } = new();
        public string PendingRebootMessage { get; set; } = string.Empty;

        public bool DefenderChecked { get; set; }
        public bool DefenderAvailable { get; set; }
        public bool DefenderRealTimeEnabled { get; set; }
        public bool DefenderRequiresAdminToInspect { get; set; }
        public bool DefenderTamperProtectionEnabled { get; set; }
        public bool WorldsExcluded { get; set; }
        public bool ServerBepInExExcluded { get; set; }
        public string DefenderStatusMessage { get; set; } = string.Empty;
        public string DefenderNote { get; set; } = string.Empty;

        public List<string> CheckedPaths { get; set; } = new();
        public List<string> MissingExclusionPaths { get; set; } = new();
        public List<string> Recommendations { get; set; } = new();

        public bool HasWarnings => PendingReboot;
    }

    /// <summary>
    /// Результат операции обслуживания хоста (например, добавление исключений Защитника Windows через UAC).
    /// </summary>
    public sealed class HostOperationResult
    {
        public bool Ok { get; set; }
        public bool CancelledByUser { get; set; }
        public bool TamperProtectionBlocked { get; set; }
        public string Message { get; set; } = string.Empty;
        public string? Details { get; set; }
    }

    /// <summary>
    /// Режим «Крепость хоста» [B-04]: защита ПК от засыпания при активном сервере
    /// (монитор может спокойно гаснуть), проверка ожидающей перезагрузки Windows Update
    /// и мягкая проверка/настройка исключений Защитника Windows.
    /// </summary>
    public sealed class HostFortressService : IDisposable
    {
        private const string PendingRebootWarningText =
            "Windows ожидает перезагрузки для установки обновлений (рекомендуется перезагрузить ПК до долгой игровой сессии)";

        private const string DefenderRecommendationText =
            "Добавить папки мира и модов в исключения Защитника Windows для ускорения автосейвов";

        private readonly object _sleepLock = new();
        private readonly ManualResetEventSlim _sleepCommandReady = new(false);
        private readonly ManualResetEventSlim _sleepCommandDone = new(false);
        private Thread? _sleepWorkerThread;
        private bool _sleepWorkerStop;
        private bool _desiredSleepBlock;
        private bool _sleepBlockActive;
        private bool _lastSleepCallOk;
        private int _lastSleepErrorCode;
        private bool _disposed;

        /// <summary>
        /// Признак активной блокировки сна системы (ES_CONTINUOUS | ES_SYSTEM_REQUIRED).
        /// </summary>
        public bool IsSleepBlockActive
        {
            get
            {
                lock (_sleepLock)
                {
                    return _sleepBlockActive;
                }
            }
        }

        /// <summary>
        /// Текст последней ошибки вызова SetThreadExecutionState, если она возникла.
        /// </summary>
        public string? LastSleepError { get; private set; }

        /// <summary>
        /// Запрещает переход Windows в спящий режим при работающем сервере.
        /// Экран монитора при этом может спокойно гаснуть по таймеру Windows.
        /// </summary>
        public bool EngageSleepBlock()
        {
            lock (_sleepLock)
            {
                if (_disposed)
                {
                    LastSleepError = "Сервис HostFortressService уже освобождён.";
                    return false;
                }

                if (_sleepBlockActive)
                {
                    return true;
                }

                EnsureSleepWorkerStartedLocked();
                bool ok = DispatchSleepStateLocked(enableBlock: true);
                if (ok)
                {
                    _sleepBlockActive = true;
                    LastSleepError = null;
                }
                else
                {
                    LastSleepError = $"SetThreadExecutionState завершился ошибкой (код {_lastSleepErrorCode}).";
                }
                return ok;
            }
        }

        /// <summary>
        /// Снимает блокировку сна системы и возвращает стандартное управление питанием Windows.
        /// </summary>
        public bool ReleaseSleepBlock()
        {
            lock (_sleepLock)
            {
                if (_sleepWorkerThread == null)
                {
                    _sleepBlockActive = false;
                    LastSleepError = null;
                    return true;
                }

                bool ok = DispatchSleepStateLocked(enableBlock: false);
                _sleepBlockActive = false;
                LastSleepError = ok ? null : $"Не удалось сбросить SetThreadExecutionState (код {_lastSleepErrorCode}).";
                return ok;
            }
        }

        /// <summary>
        /// Проверяет готовность Windows-хоста: ожидание перезагрузки (PendingReboot).
        /// </summary>
        public Task<HostReadinessReport> CheckHostReadinessAsync(
            string? worldsDir = null,
            string? serverBepInExDir = null,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();

            var report = new HostReadinessReport
            {
                CheckedAtUtc = DateTime.UtcNow
            };

            string resolvedWorlds = ResolveDefaultWorldsDir(worldsDir);
            string resolvedBepInEx = ResolveDefaultServerBepInExDir(serverBepInExDir);

            if (!string.IsNullOrWhiteSpace(resolvedWorlds))
            {
                report.CheckedPaths.Add(resolvedWorlds);
            }

            if (!string.IsNullOrWhiteSpace(resolvedBepInEx))
            {
                report.CheckedPaths.Add(resolvedBepInEx);
            }

            // Быстрая проверка ключей реестра PendingReboot (без опроса Защитника Windows)
            CheckPendingReboot(report);

            return Task.FromResult(report);
        }

        /// <summary>
        /// Добавляет папки мира и модов в исключения Защитника Windows строго по клику пользователя (UAC runas).
        /// Корректно обрабатывает отмену UAC и включённый Tamper Protection.
        /// </summary>
        public async Task<HostOperationResult> AddDefenderExclusionsWithUacAsync(
            string worldsDir,
            string serverBepInExDir,
            CancellationToken ct = default)
        {
            var targets = new List<string>();
            foreach (var raw in new[] { worldsDir, serverBepInExDir })
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                try
                {
                    string normalized = NormalizePath(raw);
                    if (!targets.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                    {
                        targets.Add(normalized);
                    }
                }
                catch (Exception ex)
                {
                    // Пропускаем некорректный путь
                    PanelDiagLog.Warn("HostFortress", ex, "нормализация пути исключения");
                }
            }

            if (targets.Count == 0)
            {
                return new HostOperationResult
                {
                    Ok = false,
                    Message = "Не указаны корректные пути для добавления в исключения Защитника Windows."
                };
            }

            string resultFile = Path.Combine(Path.GetTempPath(), $"vst_defender_{Guid.NewGuid():N}.json");
            try
            {
                string escapedPaths = string.Join(", ", targets.Select(p => "'" + EscapePsSingleQuoted(p) + "'"));
                string escapedResultFile = EscapePsSingleQuoted(resultFile);

                string psScript =
                    "$ErrorActionPreference = 'Stop'\n" +
                    "$paths = @(" + escapedPaths + ")\n" +
                    "$tamper = $false\n" +
                    "try {\n" +
                    "  $st = Get-MpComputerStatus -ErrorAction SilentlyContinue\n" +
                    "  if ($null -ne $st -and $st.IsTamperProtected) { $tamper = $true }\n" +
                    "} catch {}\n" +
                    "try {\n" +
                    "  foreach ($p in $paths) { Add-MpPreference -ExclusionPath $p -ErrorAction Stop }\n" +
                    "  $out = @{ ok = $true; tamper = $tamper; error = '' }\n" +
                    "} catch {\n" +
                    "  $out = @{ ok = $false; tamper = $tamper; error = ($_.Exception.Message | Out-String).Trim() }\n" +
                    "}\n" +
                    "$out | ConvertTo-Json -Compress | Set-Content -LiteralPath '" + escapedResultFile + "' -Encoding UTF8\n";

                string encoded = EncodePowerShellCommand(psScript);
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return new HostOperationResult
                    {
                        Ok = false,
                        Message = "Не удалось запустить PowerShell для настройки исключений Защитника Windows."
                    };
                }

                await proc.WaitForExitAsync(ct).ConfigureAwait(false);

                if (File.Exists(resultFile))
                {
                    string json = await File.ReadAllTextAsync(resultFile, Encoding.UTF8, ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    bool ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                    bool tamper = root.TryGetProperty("tamper", out var tEl) && tEl.ValueKind == JsonValueKind.True;
                    string err = root.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String
                        ? eEl.GetString() ?? string.Empty
                        : string.Empty;

                    if (ok)
                    {
                        return new HostOperationResult
                        {
                            Ok = true,
                            Message = "Папки мира и модов добавлены в исключения Защитника Windows.",
                            Details = string.Join("; ", targets)
                        };
                    }

                    bool isTamperBlock = tamper ||
                                         err.Contains("tamper", StringComparison.OrdinalIgnoreCase) ||
                                         err.Contains("подделк", StringComparison.OrdinalIgnoreCase) ||
                                         err.Contains("защит", StringComparison.OrdinalIgnoreCase) ||
                                         err.Contains("0x80070005", StringComparison.OrdinalIgnoreCase) ||
                                         err.Contains("access is denied", StringComparison.OrdinalIgnoreCase) ||
                                         err.Contains("not authorized", StringComparison.OrdinalIgnoreCase);

                    if (isTamperBlock)
                    {
                        return new HostOperationResult
                        {
                            Ok = false,
                            TamperProtectionBlocked = true,
                            Message = "Защита от подделки (Tamper Protection) или политики Windows не позволили добавить исключения автоматически. Добавьте папки вручную: Безопасность Windows -> Защита от вирусов и угроз -> Управление настройками -> Исключения.",
                            Details = string.IsNullOrWhiteSpace(err) ? string.Join("; ", targets) : err
                        };
                    }

                    return new HostOperationResult
                    {
                        Ok = false,
                        Message = "Не удалось добавить исключения в Защитник Windows.",
                        Details = err
                    };
                }

                return proc.ExitCode == 0
                    ? new HostOperationResult
                    {
                        Ok = true,
                        Message = "Команда добавления исключений Защитника Windows выполнена.",
                        Details = string.Join("; ", targets)
                    }
                    : new HostOperationResult
                    {
                        Ok = false,
                        Message = $"PowerShell завершился с кодом {proc.ExitCode}. Возможно, добавление исключений заблокировано политикой или Защитой от подделки (Tamper Protection)."
                    };
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return new HostOperationResult
                {
                    Ok = false,
                    CancelledByUser = true,
                    Message = "Операция отменена пользователем в окне UAC."
                };
            }
            catch (OperationCanceledException)
            {
                return new HostOperationResult
                {
                    Ok = false,
                    Message = "Операция ожидания настройки Защитника Windows отменена."
                };
            }
            catch (Exception ex)
            {
                return new HostOperationResult
                {
                    Ok = false,
                    Message = "Ошибка при добавлении исключений Защитника Windows.",
                    Details = ex.Message
                };
            }
            finally
            {
                TryDeleteFile(resultFile);
            }
        }

        private static void CheckPendingReboot(HostReadinessReport report)
        {
            var keys = new (string SubKey, string Reason)[]
            {
                (@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired",
                    "Windows Update (RebootRequired)"),
                (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending",
                    "Component Based Servicing (RebootPending)")
            };

            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                foreach (var (subKey, reason) in keys)
                {
                    try
                    {
                        using var key = hklm.OpenSubKey(subKey, writable: false);
                        if (key != null)
                        {
                            report.PendingReboot = true;
                            report.PendingRebootReasons.Add(reason);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Нет доступа к ветке реестра - не роняем проверку
                        PanelDiagLog.Warn("HostFortress", ex, "чтение ветки реестра перезагрузки");
                    }
                }
            }
            catch (Exception ex)
            {
                // Игнорируем недоступность реестра в нестандартной среде
                PanelDiagLog.Warn("HostFortress", ex, "проверка ожидания перезагрузки");
            }

            if (report.PendingReboot)
            {
                report.PendingRebootMessage = PendingRebootWarningText;
                report.Recommendations.Add(PendingRebootWarningText);
            }
        }

        private static async Task CheckDefenderExclusionsAsync(
            HostReadinessReport report,
            string worldsDir,
            string serverBepInExDir,
            CancellationToken ct)
        {
            const string psScript =
                "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n" +
                "$ErrorActionPreference = 'Stop'\n" +
                "$statusOk = $false\n" +
                "$avEnabled = $false\n" +
                "$rtEnabled = $false\n" +
                "$amServiceEnabled = $false\n" +
                "$tamper = $false\n" +
                "$statusError = ''\n" +
                "try {\n" +
                "  $st = Get-MpComputerStatus -ErrorAction Stop\n" +
                "  if ($null -ne $st) {\n" +
                "    $statusOk = $true\n" +
                "    $avEnabled = [bool]$st.AntivirusEnabled\n" +
                "    $rtEnabled = [bool]$st.RealTimeProtectionEnabled\n" +
                "    $amServiceEnabled = [bool]$st.AMServiceEnabled\n" +
                "    $tamper = [bool]$st.IsTamperProtected\n" +
                "  }\n" +
                "} catch {\n" +
                "  $statusError = ($_.Exception.Message | Out-String).Trim()\n" +
                "}\n" +
                "$regDisabled = $false\n" +
                "$regChecks = @(\n" +
                "  @{ Path = 'HKLM:\\SOFTWARE\\Microsoft\\Windows Defender'; Name = 'DisableAntiSpyware' },\n" +
                "  @{ Path = 'HKLM:\\SOFTWARE\\Microsoft\\Windows Defender\\Real-Time Protection'; Name = 'DisableRealtimeMonitoring' },\n" +
                "  @{ Path = 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender'; Name = 'DisableAntiSpyware' },\n" +
                "  @{ Path = 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows Defender\\Real-Time Protection'; Name = 'DisableRealtimeMonitoring' }\n" +
                ")\n" +
                "foreach ($rc in $regChecks) {\n" +
                "  try {\n" +
                "    if (Test-Path $rc.Path) {\n" +
                "      $val = (Get-ItemProperty -Path $rc.Path -Name $rc.Name -ErrorAction SilentlyContinue).$($rc.Name)\n" +
                "      if ($null -ne $val -and [int]$val -eq 1) { $regDisabled = $true }\n" +
                "    }\n" +
                "  } catch {}\n" +
                "}\n" +
                "$prefOk = $false\n" +
                "$prefError = ''\n" +
                "$ex = @()\n" +
                "try {\n" +
                "  $pref = Get-MpPreference -ErrorAction Stop\n" +
                "  $prefOk = $true\n" +
                "  if ($null -ne $pref.ExclusionPath) { $ex = @($pref.ExclusionPath) }\n" +
                "} catch {\n" +
                "  $prefError = ($_.Exception.Message | Out-String).Trim()\n" +
                "}\n" +
                "@{ statusOk = $statusOk; avEnabled = $avEnabled; rtEnabled = $rtEnabled; amServiceEnabled = $amServiceEnabled; tamper = $tamper; statusError = $statusError; regDisabled = $regDisabled; prefOk = $prefOk; prefError = $prefError; exclusions = $ex } | ConvertTo-Json -Compress -Depth 3\n";

            try
            {
                var (exitCode, stdout, _) = await RunHiddenPowerShellAsync(psScript, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                report.DefenderChecked = true;

                if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                {
                    report.DefenderAvailable = false;
                    report.DefenderRealTimeEnabled = false;
                    report.DefenderRequiresAdminToInspect = false;
                    report.MissingExclusionPaths.Clear();
                    report.DefenderStatusMessage = "Не удалось прочитать настройки Защитника Windows (нет прав или используется сторонний антивирус).";
                    return;
                }

                string jsonLine = ExtractJsonObjectLine(stdout);
                if (string.IsNullOrEmpty(jsonLine))
                {
                    report.DefenderAvailable = false;
                    report.DefenderRealTimeEnabled = false;
                    report.DefenderRequiresAdminToInspect = false;
                    report.MissingExclusionPaths.Clear();
                    report.DefenderStatusMessage = "Защитник Windows недоступен или вернул нестандартный ответ.";
                    return;
                }

                using var doc = JsonDocument.Parse(jsonLine);
                var root = doc.RootElement;
                bool statusOk = root.TryGetProperty("statusOk", out var soEl) && soEl.ValueKind == JsonValueKind.True;
                bool avEnabled = root.TryGetProperty("avEnabled", out var avEl) && avEl.ValueKind == JsonValueKind.True;
                bool rtEnabled = root.TryGetProperty("rtEnabled", out var rtEl) && rtEl.ValueKind == JsonValueKind.True;
                bool amServiceEnabled = root.TryGetProperty("amServiceEnabled", out var amEl) && amEl.ValueKind == JsonValueKind.True;
                bool regDisabled = root.TryGetProperty("regDisabled", out var rdEl) && rdEl.ValueKind == JsonValueKind.True;
                bool tamper = root.TryGetProperty("tamper", out var tEl) && tEl.ValueKind == JsonValueKind.True;
                bool prefOk = root.TryGetProperty("prefOk", out var poEl) && poEl.ValueKind == JsonValueKind.True;
                string statusErr = root.TryGetProperty("statusError", out var seEl) && seEl.ValueKind == JsonValueKind.String
                    ? seEl.GetString() ?? string.Empty
                    : string.Empty;
                string prefErr = root.TryGetProperty("prefError", out var peEl) && peEl.ValueKind == JsonValueKind.String
                    ? peEl.GetString() ?? string.Empty
                    : string.Empty;

                report.DefenderTamperProtectionEnabled = tamper;

                if (regDisabled || (statusOk && (!avEnabled || !rtEnabled || !amServiceEnabled)))
                {
                    report.DefenderAvailable = false;
                    report.DefenderRealTimeEnabled = false;
                    report.DefenderRequiresAdminToInspect = false;
                    report.MissingExclusionPaths.Clear();
                    report.DefenderStatusMessage = "Защитник Windows выключен - сохранения мира не замедляются";
                    report.DefenderNote = string.Empty;
                    return;
                }

                if (!statusOk && !prefOk)
                {
                    report.DefenderAvailable = false;
                    report.DefenderRealTimeEnabled = false;
                    report.DefenderRequiresAdminToInspect = false;
                    report.MissingExclusionPaths.Clear();
                    report.DefenderStatusMessage = "Не удалось прочитать настройки Защитника Windows (нет прав или используется сторонний антивирус).";
                    report.DefenderNote = string.IsNullOrWhiteSpace(statusErr) ? prefErr : statusErr;
                    return;
                }

                var exclusions = new List<string>();
                if (root.TryGetProperty("exclusions", out var exEl))
                {
                    if (exEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in exEl.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                            {
                                var s = item.GetString();
                                if (!string.IsNullOrWhiteSpace(s))
                                {
                                    exclusions.Add(s);
                                }
                            }
                        }
                    }
                    else if (exEl.ValueKind == JsonValueKind.String)
                    {
                        var s = exEl.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            exclusions.Add(s);
                        }
                    }
                }

                bool hasAdminPlaceholder = exclusions.Any(s =>
                    s.StartsWith("N/A:", StringComparison.OrdinalIgnoreCase) ||
                    s.Contains("Must be an administrator", StringComparison.OrdinalIgnoreCase));

                bool prefAccessError = !prefOk && (
                    prefErr.Contains("Must be an administrator", StringComparison.OrdinalIgnoreCase) ||
                    prefErr.Contains("Access", StringComparison.OrdinalIgnoreCase) ||
                    prefErr.Contains("отказано", StringComparison.OrdinalIgnoreCase) ||
                    prefErr.Contains("прав", StringComparison.OrdinalIgnoreCase) ||
                    prefErr.Contains("0x800106ba", StringComparison.OrdinalIgnoreCase) ||
                    prefErr.Contains("0x80070005", StringComparison.OrdinalIgnoreCase) ||
                    prefErr.Contains("administrator", StringComparison.OrdinalIgnoreCase));

                if (hasAdminPlaceholder || prefAccessError || !prefOk)
                {
                    report.DefenderAvailable = true;
                    report.DefenderRealTimeEnabled = true;
                    report.DefenderRequiresAdminToInspect = true;
                    report.MissingExclusionPaths.Clear();
                    report.DefenderStatusMessage = "Защитник Windows включён; чтобы проверить или добавить папки мира в исключения, нажмите кнопку ниже";
                    report.DefenderNote = "Без прав администратора Windows скрывает список текущих исключений.";
                    return;
                }

                report.DefenderAvailable = true;
                report.DefenderRealTimeEnabled = true;
                report.DefenderRequiresAdminToInspect = false;

                report.WorldsExcluded = string.IsNullOrWhiteSpace(worldsDir) || IsPathCoveredByExclusions(worldsDir, exclusions);
                report.ServerBepInExExcluded = string.IsNullOrWhiteSpace(serverBepInExDir) || IsPathCoveredByExclusions(serverBepInExDir, exclusions);

                if (!string.IsNullOrWhiteSpace(worldsDir) && !report.WorldsExcluded)
                {
                    report.MissingExclusionPaths.Add(NormalizePath(worldsDir));
                }

                if (!string.IsNullOrWhiteSpace(serverBepInExDir) && !report.ServerBepInExExcluded)
                {
                    report.MissingExclusionPaths.Add(NormalizePath(serverBepInExDir));
                }

                if (report.MissingExclusionPaths.Count > 0)
                {
                    report.DefenderStatusMessage = "Рекомендуется добавить исключения Защитника Windows.";
                    report.DefenderNote = DefenderRecommendationText;
                    report.Recommendations.Add(DefenderRecommendationText);
                }
                else
                {
                    report.DefenderStatusMessage = "Папки мира и модов уже находятся в исключениях Защитника Windows.";
                    report.DefenderNote = string.Empty;
                }
            }
            catch (OperationCanceledException)
            {
                report.DefenderChecked = false;
                report.DefenderAvailable = false;
                report.DefenderRealTimeEnabled = false;
                report.DefenderRequiresAdminToInspect = false;
                report.DefenderStatusMessage = "Проверка Защитника Windows отменена.";
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("HostFortress", ex, "проверка исключений Защитника Windows");
                report.DefenderChecked = true;
                report.DefenderAvailable = false;
                report.DefenderRealTimeEnabled = false;
                report.DefenderRequiresAdminToInspect = false;
                report.DefenderStatusMessage = "Проверка исключений Защитника Windows недоступна.";
                report.DefenderNote = ex.Message;
            }
        }

        private void EnsureSleepWorkerStartedLocked()
        {
            if (_sleepWorkerThread != null && _sleepWorkerThread.IsAlive)
            {
                return;
            }

            _sleepWorkerStop = false;
            _sleepCommandReady.Reset();
            _sleepCommandDone.Reset();
            _sleepWorkerThread = new Thread(SleepWorkerLoop)
            {
                IsBackground = true,
                Name = "HostFortressSleepGuard"
            };
            _sleepWorkerThread.Start();
        }

        private bool DispatchSleepStateLocked(bool enableBlock)
        {
            if (_sleepWorkerThread == null || !_sleepWorkerThread.IsAlive)
            {
                return !enableBlock;
            }

            _desiredSleepBlock = enableBlock;
            _sleepCommandDone.Reset();
            _sleepCommandReady.Set();

            if (_sleepCommandDone.Wait(TimeSpan.FromSeconds(2)))
            {
                return _lastSleepCallOk;
            }

            _lastSleepErrorCode = -1;
            return false;
        }

        private void SleepWorkerLoop()
        {
            while (true)
            {
                _sleepCommandReady.Wait();
                _sleepCommandReady.Reset();

                bool stop = _sleepWorkerStop;
                bool enable = !stop && _desiredSleepBlock;
                uint flags = enable
                    ? SleepInterop.ES_CONTINUOUS | SleepInterop.ES_SYSTEM_REQUIRED
                    : SleepInterop.ES_CONTINUOUS;

                uint result = SleepInterop.SetThreadExecutionState(flags);
                if (result == 0)
                {
                    _lastSleepCallOk = false;
                    _lastSleepErrorCode = Marshal.GetLastWin32Error();
                }
                else
                {
                    _lastSleepCallOk = true;
                    _lastSleepErrorCode = 0;
                }

                _sleepCommandDone.Set();
                if (stop)
                {
                    break;
                }
            }
        }

        public void Dispose()
        {
            Thread? workerToJoin = null;
            lock (_sleepLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (_sleepWorkerThread != null && _sleepWorkerThread.IsAlive)
                {
                    _sleepWorkerStop = true;
                    _desiredSleepBlock = false;
                    _sleepCommandDone.Reset();
                    _sleepCommandReady.Set();
                    _sleepCommandDone.Wait(TimeSpan.FromSeconds(2));
                    workerToJoin = _sleepWorkerThread;
                }

                _sleepBlockActive = false;
                _sleepWorkerThread = null;
            }

            if (workerToJoin != null)
            {
                try
                {
                    workerToJoin.Join(TimeSpan.FromSeconds(1));
                }
                catch (Exception ex)
                {
                    // Игнорируем ошибку ожидания фонового потока при завершении приложения
                    PanelDiagLog.Warn("HostFortress", ex, "ожидание потока энергосбережения");
                }
            }

            _sleepCommandReady.Dispose();
            _sleepCommandDone.Dispose();
        }

        private static bool IsPathCoveredByExclusions(string targetPath, IEnumerable<string> exclusions)
        {
            string normTarget;
            try
            {
                normTarget = NormalizePath(targetPath);
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("HostFortress", ex, "нормализация целевого пути");
                return false;
            }

            foreach (var rawEx in exclusions)
            {
                if (string.IsNullOrWhiteSpace(rawEx))
                {
                    continue;
                }

                // Не пытаемся интерпретировать маску с * как абсолютный путь, но учитываем простое совпадение
                string trimmed = rawEx.Trim().Trim('"');
                if (trimmed.Contains('*') || trimmed.Contains('?'))
                {
                    continue;
                }

                try
                {
                    string normEx = NormalizePath(trimmed);
                    if (string.Equals(normTarget, normEx, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    string exWithSep = normEx.EndsWith(Path.DirectorySeparatorChar)
                        ? normEx
                        : normEx + Path.DirectorySeparatorChar;
                    if (normTarget.StartsWith(exWithSep, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    // Игнорируем экзотические записи исключений
                    PanelDiagLog.Warn("HostFortress", ex, "проверка записи исключения");
                }
            }

            return false;
        }

        private static string ResolveDefaultWorldsDir(string? worldsDir)
        {
            if (!string.IsNullOrWhiteSpace(worldsDir))
            {
                return NormalizePathSafe(worldsDir);
            }

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                return Path.Combine(userProfile, "AppData", "LocalLow", "IronGate", "Valheim", "worlds_local");
            }

            return string.Empty;
        }

        private static string ResolveDefaultServerBepInExDir(string? serverBepInExDir)
        {
            if (!string.IsNullOrWhiteSpace(serverBepInExDir))
            {
                return NormalizePathSafe(serverBepInExDir);
            }

            var starts = new[] { AppContext.BaseDirectory, Environment.CurrentDirectory };
            foreach (var start in starts)
            {
                try
                {
                    var dir = new DirectoryInfo(start);
                    for (int depth = 0; depth < 6 && dir != null; depth++)
                    {
                        string candidate = Path.Combine(dir.FullName, "server_bepinex");
                        if (Directory.Exists(candidate))
                        {
                            return candidate;
                        }
                        dir = dir.Parent;
                    }
                }
                catch (Exception ex)
                {
                    // Игнорируем недоступные каталоги
                    PanelDiagLog.Warn("HostFortress", ex, "сканирование каталога");
                }
            }

            return Path.Combine(AppContext.BaseDirectory, "server_bepinex");
        }

        private static string NormalizePath(string path)
        {
            return Path.GetFullPath(path.Trim().Trim('"')).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string NormalizePathSafe(string path)
        {
            try
            {
                return NormalizePath(path);
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("HostFortress", ex, "нормализация пути");
                return path.Trim();
            }
        }

        private static string EscapePsSingleQuoted(string value)
        {
            return value.Replace("'", "''");
        }

        private static string EncodePowerShellCommand(string script)
        {
            return Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        }

        private static string ExtractJsonObjectLine(string output)
        {
            var lines = output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
                {
                    return trimmed;
                }
            }
            return string.Empty;
        }

        private static async Task<(int ExitCode, string StdOut, string StdErr)> RunHiddenPowerShellAsync(
            string script,
            TimeSpan timeout,
            CancellationToken ct)
        {
            string encoded = EncodePowerShellCommand(script);
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                return (-1, string.Empty, "Не удалось запустить powershell.exe");
            }

            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                string stdOut = await outTask.ConfigureAwait(false);
                string stdErr = await errTask.ConfigureAwait(false);
                return (proc.ExitCode, stdOut, stdErr);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Игнорируем ошибку остановки дочернего процесса
                }

                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                return (-2, string.Empty, "Превышен таймаут ожидания PowerShell.");
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                // Игнорируем невозможность удалить временный файл
                PanelDiagLog.Warn("HostFortress", ex, "удаление временного файла");
            }
        }

        private static class SleepInterop
        {
            internal const uint ES_CONTINUOUS = 0x80000000u;
            internal const uint ES_SYSTEM_REQUIRED = 0x00000001u;

            [DllImport("kernel32.dll", SetLastError = true)]
            internal static extern uint SetThreadExecutionState(uint esFlags);
        }
    }
}
