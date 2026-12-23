using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using ValheimServerPanel.Models;

namespace ValheimServerPanel.Services
{
    public enum DoctorCheckStatus
    {
        Ok,
        Info,
        Warning,
        Error
    }

    public sealed class DoctorCheckItem
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public DoctorCheckStatus Status { get; init; } = DoctorCheckStatus.Ok;
        public string Summary { get; init; } = "";
        public string Details { get; init; } = "";
        public string Advice { get; init; } = "";
        public bool CanAutoFixFirewall { get; init; }
        public bool CanAutoFixZeroTierPrivate { get; init; }
        public int ZeroTierInterfaceIndex { get; init; }
    }

    public sealed class DoctorReport
    {
        public DateTime CheckedAtLocal { get; init; } = DateTime.Now;
        public List<DoctorCheckItem> Checks { get; } = new();
        public int OkCount => Checks.Count(c => c.Status == DoctorCheckStatus.Ok);
        public int WarningCount => Checks.Count(c => c.Status == DoctorCheckStatus.Warning);
        public int ErrorCount => Checks.Count(c => c.Status == DoctorCheckStatus.Error);
    }

    /// <summary>
    /// Глубокая проверка сети ZeroTier, брандмауэра Windows, занятости UDP-портов,
    /// свободного места на дисках и целостности сохранения мира Valheim 1.0 (чанк-формат).
    /// </summary>
    public sealed class WorldAndNetworkDoctorService
    {
        private const int AF_INET = 2;
        private const int UDP_TABLE_OWNER_PID = 1;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;
        private const int NET_FW_RULE_DIR_IN = 1;
        private const int NET_FW_ACTION_BLOCK = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct MibUdpRowOwnerPid
        {
            public uint localAddr;
            public uint localPort;
            public uint owningPid;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedUdpTable(
            IntPtr pUdpTable,
            ref int dwOutBufLen,
            [MarshalAs(UnmanagedType.Bool)] bool sort,
            int ipVersion,
            int tblClass,
            uint reserved);

        public async Task<DoctorReport> RunFullCheckAsync(
            ServerConfig config,
            string worldsLocalDir,
            string backupsDir,
            bool serverRunning,
            string? serverBepInExDir = null,
            CancellationToken ct = default)
        {
            return await Task.Run(async () =>
            {
                var report = new DoctorReport();
                int port = config.Port > 0 ? config.Port : 2456;
                var netService = new NetworkService();
                var netDiag = netService.Inspect(port);

                ct.ThrowIfCancellationRequested();
                // 1. Адаптер и сеть ZeroTier One
                report.Checks.Add(CheckZeroTier(netDiag));

                ct.ThrowIfCancellationRequested();
                // 2. Правила Windows Firewall для UDP Port..Port+2 (Private + Public)
                report.Checks.Add(CheckFirewallPorts(netDiag, port));

                ct.ThrowIfCancellationRequested();
                // 3. Правила брандмауэра для valheim_server.exe (нет ли Block)
                report.Checks.Add(CheckExecutableFirewallRules(config.ServerDir, netDiag));

                ct.ThrowIfCancellationRequested();
                // 4. Конфликт / занятость UDP-портов Port и Port+1
                report.Checks.Add(CheckUdpPortConflicts(port, serverRunning));

                ct.ThrowIfCancellationRequested();
                // 5. Свободное место на системном диске миров (обычно C:)
                report.Checks.Add(CheckDriveSpace(
                    id: "disk_worlds",
                    title: "Диск сохранений мира",
                    targetPath: worldsLocalDir,
                    warnBelowGb: 10.0,
                    errorBelowGb: 2.0,
                    extraInfo: "Папка сохранений игры."));

                ct.ThrowIfCancellationRequested();
                // 6. Свободное место на диске бэкапов (обычно D:) и размер архивов
                report.Checks.Add(CheckBackupsDrive(backupsDir));

                ct.ThrowIfCancellationRequested();
                // 7. Целостность сохранения мира Valheim 1.0 (чанк-папка)
                report.Checks.Add(CheckWorldIntegrity(worldsLocalDir, config.WorldName));

                // 8. Щит ZeroTier: профиль Private/Public, MTU и оффлоад LSO
                ct.ThrowIfCancellationRequested();
                var ztShield = new ZeroTierShieldService();
                var ztAudit = await ztShield.AuditZeroTierAdapterAsync(port, ct).ConfigureAwait(false);
                if (!ztAudit.AdapterFound)
                {
                    report.Checks.Add(new DoctorCheckItem
                    {
                        Id = "zt_shield",
                        Title = "Настройки сети ZeroTier",
                        Status = DoctorCheckStatus.Warning,
                        Summary = "ZeroTier не найден",
                        Details = "Сетевой адаптер ZeroTier не установлен или выключен.",
                        Advice = "Установите ZeroTier One и подключитесь к общей сети."
                    });
                }
                else
                {
                    var st = ztAudit.FirewallBlockedByExplicitBlockRule
                        ? DoctorCheckStatus.Error
                        : (ztAudit.IsPublicProfileTrap || ztAudit.IsMtuAbnormal || ztAudit.IsUdpLsoActive
                            ? DoctorCheckStatus.Warning
                            : DoctorCheckStatus.Ok);
                    string shortSummary = ztAudit.FirewallBlockedByExplicitBlockRule
                        ? "Брандмауэр блокирует ZeroTier"
                        : ztAudit.IsPublicProfileTrap
                            ? "Сеть помечена как публичная"
                            : ztAudit.IsMtuAbnormal
                                ? $"Нестандартный размер пакета (MTU {ztAudit.Mtu})"
                                : ztAudit.IsUdpLsoActive
                                    ? "Включено ускорение UDP LSO"
                                    : "Параметры сети в норме";
                    string details = $"Профиль: {ztAudit.NetworkCategory} | MTU: {(ztAudit.Mtu > 0 ? ztAudit.Mtu.ToString() : "-")} | UDP LSO: {(ztAudit.IsUdpLsoActive ? "Вкл" : "Выкл")}";
                    string advice = ztAudit.FirewallBlockedByExplicitBlockRule
                        ? "Уберите запрещающее правило для ZeroTier в брандмауэре."
                        : ztAudit.IsPublicProfileTrap
                            ? "Переведите сеть ZeroTier в частную, чтобы друзья зашли."
                            : ztAudit.IsMtuAbnormal
                                ? "Проверьте настройки сети ZeroTier, если есть разрывы связи."
                                : ztAudit.IsUdpLsoActive
                                    ? "При лагах отключите UDP LSO в свойствах адаптера."
                                    : "Адаптер ZeroTier настроен правильно.";
                    report.Checks.Add(new DoctorCheckItem
                    {
                        Id = "zt_shield",
                        Title = "Настройки сети ZeroTier",
                        Status = st,
                        Summary = shortSummary,
                        Details = details,
                        Advice = advice,
                        CanAutoFixZeroTierPrivate = ztAudit.IsPublicProfileTrap && ztAudit.InterfaceIndex > 0,
                        ZeroTierInterfaceIndex = ztAudit.InterfaceIndex
                    });
                }

                // 9. Проверка ожидающей перезагрузки Windows
                ct.ThrowIfCancellationRequested();
                string bepDir = !string.IsNullOrWhiteSpace(serverBepInExDir)
                    ? serverBepInExDir
                    : Path.Combine(Path.GetDirectoryName(backupsDir.TrimEnd('\\', '/')) ?? backupsDir, "server_bepinex");
                using var fortress = new HostFortressService();
                var hostRep = await fortress.CheckHostReadinessAsync(worldsLocalDir, bepDir, ct).ConfigureAwait(false);

                report.Checks.Add(new DoctorCheckItem
                {
                    Id = "host_reboot",
                    Title = "Перезагрузка Windows",
                    Status = hostRep.PendingReboot ? DoctorCheckStatus.Warning : DoctorCheckStatus.Ok,
                    Summary = hostRep.PendingReboot ? "Нужна перезагрузка ПК" : "Перезагрузка не нужна",
                    Details = hostRep.PendingReboot ? hostRep.PendingRebootMessage : "Ожидающих обновлений системы нет.",
                    Advice = hostRep.PendingReboot
                        ? "Перезагрузите ПК после игры, чтобы не выбило сервер."
                        : "Система готова к долгой игре."
                });

                return report;
            }, ct).ConfigureAwait(false);
        }

        private static DoctorCheckItem CheckZeroTier(NetworkDiagnosticResult netDiag)
        {
            var zt = ClientPackExporter.DetectZeroTierNetworkInfo(netDiag);
            if (zt.Connected && !string.IsNullOrWhiteSpace(zt.IpAddress))
            {
                string maskText = string.IsNullOrWhiteSpace(zt.SubnetMask) ? "-" : zt.SubnetMask;
                string mtuText = zt.Mtu > 0 ? zt.Mtu.ToString() : "-";
                string netIdText = string.IsNullOrWhiteSpace(zt.NetworkId) ? "не определён" : zt.NetworkId;
                return new DoctorCheckItem
                {
                    Id = "zerotier",
                    Title = "Сеть ZeroTier One",
                    Status = DoctorCheckStatus.Ok,
                    Summary = $"Подключено: {zt.IpAddress}",
                    Details = $"Сеть: {netIdText} | Маска: {maskText} | MTU: {mtuText}",
                    Advice = "Друзья подключаются по этому IP без настройки роутера."
                };
            }

            if (!string.IsNullOrWhiteSpace(zt.AdapterName))
            {
                return new DoctorCheckItem
                {
                    Id = "zerotier",
                    Title = "Сеть ZeroTier One",
                    Status = DoctorCheckStatus.Warning,
                    Summary = "Нет IP-адреса ZeroTier",
                    Details = $"Адаптер найден ({zt.AdapterName}), но адрес не выдан.",
                    Advice = "Проверьте, что сеть включена и одобрена в ZeroTier."
                };
            }

            return new DoctorCheckItem
            {
                Id = "zerotier",
                Title = "Сеть ZeroTier One",
                Status = DoctorCheckStatus.Warning,
                Summary = "ZeroTier не найден",
                Details = !string.IsNullOrWhiteSpace(netDiag.LanIp)
                    ? $"Сейчас доступна только локальная сеть ({netDiag.LanIp})."
                    : "Сетевой адаптер ZeroTier в системе не обнаружен.",
                Advice = "Для игры через интернет установите ZeroTier One."
            };
        }

        private static DoctorCheckItem CheckFirewallPorts(NetworkDiagnosticResult netDiag, int port)
        {
            if (netDiag.FirewallDisabledOnActiveProfiles)
            {
                return new DoctorCheckItem
                {
                    Id = "firewall_ports",
                    Title = $"Брандмауэр: порты {port}-{port + 2}",
                    Status = DoctorCheckStatus.Ok,
                    Summary = "Брандмауэр выключен",
                    Details = $"Порты UDP {port}-{port + 2} доступны для подключения.",
                    Advice = "Ничего настраивать не нужно.",
                    CanAutoFixFirewall = false
                };
            }

            if (netDiag.FirewallAllOk)
            {
                return new DoctorCheckItem
                {
                    Id = "firewall_ports",
                    Title = $"Брандмауэр: порты {port}-{port + 2}",
                    Status = DoctorCheckStatus.Ok,
                    Summary = "Порты открыты",
                    Details = netDiag.FirewallDetails,
                    Advice = "Друзья могут свободно подключаться."
                };
            }

            var status = (!netDiag.FirewallPrivateOk && !netDiag.FirewallPublicOk)
                ? DoctorCheckStatus.Error
                : DoctorCheckStatus.Warning;

            return new DoctorCheckItem
            {
                Id = "firewall_ports",
                Title = $"Брандмауэр: порты {port}-{port + 2}",
                Status = status,
                Summary = "Нужно открыть порты",
                Details = netDiag.FirewallDetails,
                Advice = "Нажмите кнопку справа, чтобы открыть порты автоматически.",
                CanAutoFixFirewall = true
            };
        }

        private static DoctorCheckItem CheckExecutableFirewallRules(string serverDir, NetworkDiagnosticResult netDiag)
        {
            string exePath = string.IsNullOrWhiteSpace(serverDir)
                ? ""
                : Path.Combine(serverDir, "valheim_server.exe");

            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                return new DoctorCheckItem
                {
                    Id = "firewall_exe",
                    Title = "Брандмауэр: valheim_server.exe",
                    Status = DoctorCheckStatus.Error,
                    Summary = "Файл сервера не найден",
                    Details = string.IsNullOrWhiteSpace(exePath) ? "Путь не задан." : exePath,
                    Advice = "Укажите папку сервера в разделе Настройки."
                };
            }

            if (netDiag.FirewallDisabledOnActiveProfiles)
            {
                return new DoctorCheckItem
                {
                    Id = "firewall_exe",
                    Title = "Брандмауэр: valheim_server.exe",
                    Status = DoctorCheckStatus.Ok,
                    Summary = "Брандмауэр выключен",
                    Details = exePath,
                    Advice = "Файл сервера найден, блокировок нет."
                };
            }

            try
            {
                Type? fwType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                if (fwType == null)
                {
                    return new DoctorCheckItem
                    {
                        Id = "firewall_exe",
                        Title = "Брандмауэр: valheim_server.exe",
                        Status = DoctorCheckStatus.Warning,
                        Summary = "COM HNetCfg.FwPolicy2 недоступен",
                        Details = $"Исполняемый файл на месте: {exePath}",
                        Advice = "Проверьте правила для valheim_server.exe вручную в Брандмауэре Защитника Windows."
                    };
                }

                dynamic? policy = Activator.CreateInstance(fwType);
                if (policy == null)
                {
                    return new DoctorCheckItem
                    {
                        Id = "firewall_exe",
                        Title = "Брандмауэр: valheim_server.exe",
                        Status = DoctorCheckStatus.Warning,
                        Summary = "Не удалось прочитать правила",
                        Details = exePath,
                        Advice = "Перезапустите панель или проверьте службу брандмауэра Windows."
                    };
                }

                int allowCount = 0;
                int blockCount = 0;
                string blockNames = "";

                foreach (dynamic rule in policy.Rules)
                {
                    try
                    {
                        if (!(bool)rule.Enabled) continue;
                        if ((int)rule.Direction != NET_FW_RULE_DIR_IN) continue;
                        string app = rule.ApplicationName as string ?? "";
                        if (string.IsNullOrEmpty(app) || !app.EndsWith("valheim_server.exe", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if ((int)rule.Action == NET_FW_ACTION_BLOCK)
                        {
                            blockCount++;
                            string name = rule.Name as string ?? "rule";
                            if (blockNames.Length < 120)
                                blockNames += (blockNames.Length > 0 ? ", " : "") + name;
                        }
                        else
                        {
                            allowCount++;
                        }
                    }
                    catch (Exception ex)
                    {
                        PanelDiagLog.Warn("Doctor", ex, "чтение правила брандмауэра для exe");
                    }
                }

                if (blockCount > 0)
                {
                    return new DoctorCheckItem
                    {
                        Id = "firewall_exe",
                        Title = "Брандмауэр: valheim_server.exe",
                        Status = DoctorCheckStatus.Error,
                        Summary = $"Сервер заблокирован ({blockCount})",
                        Details = $"Мешают правила: {blockNames}",
                        Advice = "Удалите запрещающие правила в Брандмауэре Windows."
                    };
                }

                if (allowCount > 0)
                {
                    return new DoctorCheckItem
                    {
                        Id = "firewall_exe",
                        Title = "Брандмауэр: valheim_server.exe",
                        Status = DoctorCheckStatus.Ok,
                        Summary = $"Доступ разрешён ({allowCount} правил)",
                        Details = exePath,
                        Advice = "Запрещающих правил нет."
                    };
                }

                return new DoctorCheckItem
                {
                    Id = "firewall_exe",
                    Title = "Брандмауэр: valheim_server.exe",
                    Status = DoctorCheckStatus.Warning,
                    Summary = "Нет отдельного правила для exe",
                    Details = exePath,
                    Advice = "Обычно достаточно открытых портов, но можно добавить exe."
                };
            }
            catch (Exception ex)
            {
                return new DoctorCheckItem
                {
                    Id = "firewall_exe",
                    Title = "Брандмауэр: valheim_server.exe",
                    Status = DoctorCheckStatus.Warning,
                    Summary = "Ошибка чтения правил",
                    Details = ex.Message,
                    Advice = "Проверьте права доступа или службу Брандмауэр Windows."
                };
            }
        }

        private static DoctorCheckItem CheckUdpPortConflicts(int basePort, bool serverRunning)
        {
            int[] ports = { basePort, basePort + 1 };
            try
            {
                var bindings = ReadUdpBindings();
                var hits = new List<string>();
                bool foreignConflict = false;

                foreach (int p in ports)
                {
                    foreach (int pid in bindings.Where(b => b.Port == p).Select(b => b.Pid).Distinct())
                    {
                        string procName = TryGetProcessName(pid);
                        bool isValheim = procName.Contains("valheim_server", StringComparison.OrdinalIgnoreCase);
                        hits.Add($"UDP {p} -> {procName} (PID {pid})");
                        if (!serverRunning || !isValheim)
                            foreignConflict = true;
                    }
                }

                if (hits.Count == 0)
                {
                    return new DoctorCheckItem
                    {
                        Id = "udp_ports",
                        Title = $"Порты сервера {basePort}/{basePort + 1}",
                        Status = serverRunning ? DoctorCheckStatus.Warning : DoctorCheckStatus.Ok,
                        Summary = serverRunning ? "Порты ещё открываются" : "Порты свободны",
                        Details = serverRunning
                            ? $"Сервер запущен, но порты {basePort}/{basePort + 1} пока не отвечают."
                            : $"Других программ на портах {basePort} и {basePort + 1} нет.",
                        Advice = serverRunning
                            ? "Если сервер только стартует, проверьте снова через 20 секунд."
                            : "Можно запускать сервер без конфликтов."
                    };
                }

                if (foreignConflict)
                {
                    return new DoctorCheckItem
                    {
                        Id = "udp_ports",
                        Title = $"Порты сервера {basePort}/{basePort + 1}",
                        Status = DoctorCheckStatus.Error,
                        Summary = "Порт занят другой программой",
                        Details = string.Join("; ", hits),
                        Advice = serverRunning
                            ? "Проверьте сторонний процесс, занявший порт сервера."
                            : "Закройте лишнюю программу или смените порт в Настройках."
                    };
                }

                return new DoctorCheckItem
                {
                    Id = "udp_ports",
                    Title = $"Порты сервера {basePort}/{basePort + 1}",
                    Status = DoctorCheckStatus.Ok,
                    Summary = "Порты заняты сервером",
                    Details = string.Join("; ", hits),
                    Advice = "Сервер штатно принимает подключения."
                };
            }
            catch (Exception ex)
            {
                return new DoctorCheckItem
                {
                    Id = "udp_ports",
                    Title = $"Занятость UDP-портов {basePort}/{basePort + 1}",
                    Status = DoctorCheckStatus.Warning,
                    Summary = "Не удалось опросить таблицу UDP",
                    Details = ex.Message,
                    Advice = "Проверьте порты командой netstat -ano -p UDP."
                };
            }
        }

        public static string FormatDiskSpaceSummary(double freeGb, double totalGb, string driveLabel) =>
            $"Свободно {freeGb:0.0} ГБ из {totalGb:0.0} ГБ ({driveLabel.TrimEnd('\\')})";

        public static string FormatArchiveSizeMb(int count, double mb) =>
            count > 0 ? $"Архивов в папке: {count} шт. ({mb:0.0} МБ)." : "Архивов бэкапа пока нет.";

        private static DoctorCheckItem CheckDriveSpace(
            string id,
            string title,
            string targetPath,
            double warnBelowGb,
            double errorBelowGb,
            string extraInfo)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(targetPath)) ?? "C:\\";
                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                {
                    return new DoctorCheckItem
                    {
                        Id = id,
                        Title = title,
                        Status = DoctorCheckStatus.Error,
                        Summary = $"Диск {root} недоступен",
                        Details = targetPath,
                        Advice = "Проверьте подключение диска и права доступа к каталогу."
                    };
                }

                double freeGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                double totalGb = drive.TotalSize / (1024.0 * 1024.0 * 1024.0);
                DoctorCheckStatus status = freeGb < errorBelowGb
                    ? DoctorCheckStatus.Error
                    : (freeGb < warnBelowGb ? DoctorCheckStatus.Warning : DoctorCheckStatus.Ok);

                string summary = FormatDiskSpaceSummary(freeGb, totalGb, root);
                string advice = status switch
                {
                    DoctorCheckStatus.Error => "Срочно освободите место, иначе мир не сохранится.",
                    DoctorCheckStatus.Warning => "Места маловато: удалите лишние файлы или старые бэкапы.",
                    _ => "Места хватает для стабильных сохранений."
                };

                return new DoctorCheckItem
                {
                    Id = id,
                    Title = title,
                    Status = status,
                    Summary = summary,
                    Details = $"{targetPath} | {extraInfo}",
                    Advice = advice
                };
            }
            catch (Exception ex)
            {
                return new DoctorCheckItem
                {
                    Id = id,
                    Title = title,
                    Status = DoctorCheckStatus.Warning,
                    Summary = "Не удалось проверить диск",
                    Details = ex.Message,
                    Advice = "Убедитесь, что путь существует и доступен."
                };
            }
        }

        private static DoctorCheckItem CheckBackupsDrive(string backupsDir)
        {
            int count = 0;
            long totalBytes = 0;
            try
            {
                if (Directory.Exists(backupsDir))
                {
                    var zips = new DirectoryInfo(backupsDir).GetFiles("*.zip");
                    count = zips.Length;
                    totalBytes = zips.Sum(f => f.Length);
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("Doctor", ex, "подсчёт архивов бэкапа");
            }

            double mb = totalBytes / (1024.0 * 1024.0);
            string extra = FormatArchiveSizeMb(count, mb);

            return CheckDriveSpace(
                id: "disk_backups",
                title: "Диск и хранилище бэкапов",
                targetPath: backupsDir,
                warnBelowGb: 5.0,
                errorBelowGb: 1.0,
                extraInfo: extra);
        }

        private static DoctorCheckItem CheckWorldIntegrity(string worldsLocalDir, string worldName)
        {
            if (string.IsNullOrWhiteSpace(worldName))
            {
                return new DoctorCheckItem
                {
                    Id = "world_integrity",
                    Title = "Целостность мира Valheim 1.0",
                    Status = DoctorCheckStatus.Warning,
                    Summary = "Не задано имя мира",
                    Details = "Поле WorldName в конфигурации пустое.",
                    Advice = "Укажите имя игрового мира в разделе Настройки."
                };
            }

            string v1Dir = Path.Combine(worldsLocalDir, worldName);
            if (Directory.Exists(v1Dir))
            {
                try
                {
                    var allFiles = new DirectoryInfo(v1Dir).GetFiles("*", SearchOption.AllDirectories);
                    var fwl2 = allFiles.Where(f => f.Extension.Equals(".fwl2", StringComparison.OrdinalIgnoreCase)).ToList();
                    var db2 = allFiles.Where(f => f.Extension.Equals(".db2", StringComparison.OrdinalIgnoreCase)).ToList();
                    var chunks = allFiles.Where(f => f.Extension.Equals(".chunk", StringComparison.OrdinalIgnoreCase)).ToList();
                    var chunksMeta = allFiles.Where(f => f.Extension.Equals(".chunks", StringComparison.OrdinalIgnoreCase)).ToList();

                    // Исключаем маркерные .ok, которые по формату могут быть пустыми
                    var zeroFiles = allFiles
                        .Where(f => !f.Extension.Equals(".ok", StringComparison.OrdinalIgnoreCase) && f.Length == 0)
                        .Select(f => f.Name)
                        .ToList();

                    long totalBytes = allFiles.Sum(f => f.Length);
                    double mb = totalBytes / (1024.0 * 1024.0);
                    DateTime latest = allFiles.Length > 0 ? allFiles.Max(f => f.LastWriteTime) : DateTime.MinValue;

                    string details =
                        $"Формат: чанки Valheim 1.0 | Файлов: .fwl2={fwl2.Count}, .db2={db2.Count}, .chunk={chunks.Count}, .chunks={chunksMeta.Count} | " +
                        $"Вес: {mb:0.00} МБ | Последнее сохранение: {(latest == DateTime.MinValue ? "-" : latest.ToString("dd.MM.yyyy HH:mm:ss"))}";

                    if (zeroFiles.Count > 0)
                    {
                        string sample = string.Join(", ", zeroFiles.Take(5));
                        return new DoctorCheckItem
                        {
                            Id = "world_integrity",
                            Title = $"Целостность мира \"{worldName}\"",
                            Status = DoctorCheckStatus.Error,
                            Summary = $"Найдены пустые файлы ({zeroFiles.Count})",
                            Details = $"{details} | 0 байт: {sample}",
                            Advice = "Восстановите рабочую копию из раздела Бэкапы."
                        };
                    }

                    if (fwl2.Count == 0 || db2.Count == 0)
                    {
                        return new DoctorCheckItem
                        {
                            Id = "world_integrity",
                            Title = $"Целостность мира \"{worldName}\"",
                            Status = DoctorCheckStatus.Error,
                            Summary = "Не хватает файлов мира",
                            Details = details,
                            Advice = "Проверьте свежие резервные копии в разделе Бэкапы."
                        };
                    }

                    return new DoctorCheckItem
                    {
                        Id = "world_integrity",
                        Title = $"Целостность мира \"{worldName}\"",
                        Status = DoctorCheckStatus.Ok,
                        Summary = $"Мир цел: {chunks.Count} чанков, {mb:0.00} МБ",
                        Details = details,
                        Advice = "Битых файлов нет, сохранение в порядке."
                    };
                }
                catch (Exception ex)
                {
                    return new DoctorCheckItem
                    {
                        Id = "world_integrity",
                        Title = $"Целостность мира \"{worldName}\"",
                        Status = DoctorCheckStatus.Warning,
                        Summary = "Ошибка чтения папки мира",
                        Details = ex.Message,
                        Advice = "Проверьте права доступа к папке worlds_local."
                    };
                }
            }

            // Фолбэк: проверка legacy-формата (.fwl + .db)
            string legacyFwl = Path.Combine(worldsLocalDir, worldName + ".fwl");
            string legacyDb = Path.Combine(worldsLocalDir, worldName + ".db");
            if (File.Exists(legacyFwl) && File.Exists(legacyDb))
            {
                var fi1 = new FileInfo(legacyFwl);
                var fi2 = new FileInfo(legacyDb);
                bool broken = fi1.Length == 0 || fi2.Length == 0;
                double mb = (fi1.Length + fi2.Length) / (1024.0 * 1024.0);
                DateTime latest = fi1.LastWriteTime > fi2.LastWriteTime ? fi1.LastWriteTime : fi2.LastWriteTime;

                return new DoctorCheckItem
                {
                    Id = "world_integrity",
                    Title = $"Целостность мира \"{worldName}\"",
                    Status = broken ? DoctorCheckStatus.Error : DoctorCheckStatus.Ok,
                    Summary = broken ? "Обнаружен пустой legacy-файл мира" : $"Legacy-мир цел: {mb:0.00} МБ",
                    Details = $"Формат: legacy (.fwl/.db) | Последнее сохранение: {latest:dd.MM.yyyy HH:mm:ss}",
                    Advice = broken
                        ? "Восстановите мир из последнего рабочего бэкапа."
                        : "При первом запуске на Valheim 1.0 мир будет автоматически конвертирован в чанк-формат."
                };
            }

            return new DoctorCheckItem
            {
                Id = "world_integrity",
                Title = $"Целостность мира \"{worldName}\"",
                Status = DoctorCheckStatus.Warning,
                Summary = "Сохранение ещё не создано",
                Details = $"Папка мира не найдена в {worldsLocalDir}.",
                Advice = "Это нормально для нового мира: файлы появятся после первого запуска и сохранения."
            };
        }

        private static List<(int Port, int Pid)> ReadUdpBindings()
        {
            var result = new List<(int, int)>();
            int bufSize = 0;
            uint ret = GetExtendedUdpTable(IntPtr.Zero, ref bufSize, true, AF_INET, UDP_TABLE_OWNER_PID, 0);
            if (ret != ERROR_INSUFFICIENT_BUFFER && ret != 0)
                return result;

            IntPtr buffer = Marshal.AllocHGlobal(bufSize);
            try
            {
                ret = GetExtendedUdpTable(buffer, ref bufSize, true, AF_INET, UDP_TABLE_OWNER_PID, 0);
                if (ret != 0)
                    return result;

                int rowCount = Marshal.ReadInt32(buffer);
                int rowSize = Marshal.SizeOf<MibUdpRowOwnerPid>();
                IntPtr rowPtr = IntPtr.Add(buffer, sizeof(int));

                for (int i = 0; i < rowCount; i++)
                {
                    var row = Marshal.PtrToStructure<MibUdpRowOwnerPid>(IntPtr.Add(rowPtr, i * rowSize));
                    int port = ((int)(row.localPort & 0xFF) << 8) | (int)((row.localPort >> 8) & 0xFF);
                    result.Add((port, unchecked((int)row.owningPid)));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return result;
        }

        private static string TryGetProcessName(int pid)
        {
            if (pid <= 0) return "System";
            try
            {
                using var proc = Process.GetProcessById(pid);
                return proc.ProcessName;
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("Doctor", ex, "имя процесса по PID");
                return "Unknown";
            }
        }
    }
}
