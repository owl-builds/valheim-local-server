using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Сведения о свойстве оффлоада сетевого адаптера ZeroTier.
    /// </summary>
    public sealed class AdapterOffloadSetting
    {
        public string RegistryKeyword { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string DisplayValue { get; set; } = string.Empty;
        public string RegistryValue { get; set; } = string.Empty;
        public bool IsEnabled { get; set; }
    }

    /// <summary>
    /// Результат аудита виртуального адаптера ZeroTier и профиля брандмауэра [B-02].
    /// </summary>
    public sealed class ZeroTierAdapterAudit
    {
        public DateTime CheckedAtUtc { get; set; } = DateTime.UtcNow;
        public int GameUdpPort { get; set; } = 2456;

        public bool AdapterFound { get; set; }
        public bool AdapterUp { get; set; }
        public string AdapterName { get; set; } = string.Empty;
        public string AdapterDescription { get; set; } = string.Empty;
        public int InterfaceIndex { get; set; }
        public string ZeroTierIp { get; set; } = string.Empty;

        public string NetworkCategory { get; set; } = "Unknown";
        public string NetworkProfileName { get; set; } = string.Empty;

        public bool FirewallPrivateOk { get; set; }
        public bool FirewallPublicOk { get; set; }
        public bool FirewallBlockedByExplicitBlockRule { get; set; }

        /// <summary>
        /// Тревожный флаг: адаптер ZeroTier свалился в Public, а игровые UDP-порты открыты только для Private или блокируются.
        /// </summary>
        public bool IsPublicProfileTrap { get; set; }
        public string TrapWarningRu { get; set; } = string.Empty;

        public int Mtu { get; set; }
        public bool IsMtuAbnormal { get; set; }
        public string MtuAdviceRu { get; set; } = string.Empty;

        public List<AdapterOffloadSetting> OffloadSettings { get; set; } = new();
        public bool IsUdpLsoActive { get; set; }
        public bool IsIpv4LsoActive { get; set; }
        public string OffloadAdviceRu { get; set; } = string.Empty;

        public string SummaryRu { get; set; } = string.Empty;
        public List<string> Warnings { get; set; } = new();
        public List<string> Recommendations { get; set; } = new();
    }

    /// <summary>
    /// Результат возвышенной операции исправления сетевого профиля ZeroTier.
    /// </summary>
    public sealed class ZeroTierOperationResult
    {
        public bool Ok { get; set; }
        public bool CancelledByUser { get; set; }
        public string Message { get; set; } = string.Empty;
        public string? Details { get; set; }
    }

    /// <summary>
    /// Маршрут до конкретного игрока в сети ZeroTier (DIRECT / RELAY / LAN / UNKNOWN).
    /// </summary>
    public sealed class ZeroTierPeerRoute
    {
        public string InputEndpoint { get; set; } = string.Empty;
        public string IpAddress { get; set; } = string.Empty;
        public string NodeId { get; set; } = string.Empty;
        public string MacAddress { get; set; } = string.Empty;
        public string RouteMode { get; set; } = "UNKNOWN";
        public int? LatencyMs { get; set; }
        public string PreferredPath { get; set; } = string.Empty;
        public string StatusBadgeRu { get; set; } = "Неизвестно";
    }

    /// <summary>
    /// Результат радара маршрутов подключённых игроков [B-01].
    /// </summary>
    public sealed class ZeroTierPeerRadarResult
    {
        public DateTime CheckedAtUtc { get; set; } = DateTime.UtcNow;
        public bool CliFound { get; set; }
        public string CliPath { get; set; } = string.Empty;
        public bool RequiresElevation { get; set; }
        public string? ErrorMessage { get; set; }
        public int TotalPeersKnown { get; set; }
        public Dictionary<string, ZeroTierPeerRoute> RoutesByEndpoint { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ZeroTierPeerRoute> RoutesByIp { get; set; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Сетевой щит ZeroTier: сторож сброса профиля сети Private -> Public [B-02]
    /// и радар маршрутов игроков DIRECT vs RELAY [B-01].
    /// </summary>
    public sealed class ZeroTierShieldService
    {
        private const int NET_FW_IP_PROTOCOL_UDP = 17;
        private const int NET_FW_IP_PROTOCOL_ANY = 256;
        private const int NET_FW_RULE_DIR_IN = 1;
        private const int NET_FW_ACTION_BLOCK = 0;
        private const int NET_FW_ACTION_ALLOW = 1;
        private const int NET_FW_PROFILE2_PRIVATE = 2;
        private const int NET_FW_PROFILE2_PUBLIC = 4;

        private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(3);
        private static readonly Regex Ipv4Regex = new(
            @"(?<!\d)(\d{1,3}(?:\.\d{1,3}){3})(?!\d)",
            RegexOptions.Compiled);

        /// <summary>
        /// Проводит аудит виртуального адаптера ZeroTier: профиль сети (Private/Public),
        /// согласованность с правилами Брандмауэра Windows для UDP port..port+2, MTU и свойства оффлоада.
        /// </summary>
        public async Task<ZeroTierAdapterAudit> AuditZeroTierAdapterAsync(
            int gameUdpPort,
            CancellationToken ct = default)
        {
            var audit = new ZeroTierAdapterAudit
            {
                CheckedAtUtc = DateTime.UtcNow,
                GameUdpPort = gameUdpPort > 0 ? gameUdpPort : 2456
            };

            var adapterInfo = FindZeroTierAdapter();
            if (adapterInfo == null)
            {
                audit.AdapterFound = false;
                audit.SummaryRu = "Сетевой адаптер ZeroTier не найден на этом ПК.";
                return audit;
            }

            audit.AdapterFound = true;
            audit.AdapterUp = adapterInfo.IsUp;
            audit.AdapterName = adapterInfo.Name;
            audit.AdapterDescription = adapterInfo.Description;
            audit.InterfaceIndex = adapterInfo.InterfaceIndex;
            audit.ZeroTierIp = adapterInfo.Ipv4;
            audit.Mtu = adapterInfo.Mtu;

            // 1. Проверка правил Брандмауэра Windows для игровых UDP-портов
            InspectFirewallForUdpRange(audit, audit.GameUdpPort);

            // 2. Проверка сетевой категории, NlMtu и нелокализованных ключей оффлоада (*LsoV2IPv4, *UdpLsoV2IPv4)
            await InspectProfileMtuAndOffloadAsync(audit, ct).ConfigureAwait(false);

            // 3. Оценка ловушки Private -> Public
            bool isPublic = string.Equals(audit.NetworkCategory, "Public", StringComparison.OrdinalIgnoreCase);
            if (isPublic && (!audit.FirewallPublicOk || audit.FirewallBlockedByExplicitBlockRule))
            {
                audit.IsPublicProfileTrap = true;
                audit.TrapWarningRu =
                    $"Адаптер ZeroTier ({audit.AdapterName}) переключился в профиль Public, а правила брандмауэра для UDP {audit.GameUdpPort}-{audit.GameUdpPort + 2} открыты только для Private или блокируются. Друзья не смогут подключиться к серверу.";
                audit.Warnings.Add(audit.TrapWarningRu);
            }
            else if (isPublic)
            {
                audit.Recommendations.Add(
                    $"Адаптер ZeroTier находится в профиле Public. Рекомендуется переключить его в Private для стабильной работы локальных сервисов.");
            }

            // 4. Оценка MTU (стандарт ZeroTier - 2800, безопасный минимум IPv4 - 1280)
            if (audit.Mtu > 0 && (audit.Mtu < 1280 || audit.Mtu > 2800))
            {
                audit.IsMtuAbnormal = true;
                audit.MtuAdviceRu =
                    $"Обнаружен нестандартный MTU ({audit.Mtu}) на адаптере ZeroTier. Ожидаемый диапазон: 1280-2800 (по умолчанию в ZeroTier 2800). При обрывах связи проверьте настройки виртуальной сети.";
                audit.Warnings.Add(audit.MtuAdviceRu);
            }

            // 5. Оценка оффлоада (*LsoV2IPv4, *UdpLsoV2IPv4)
            foreach (var prop in audit.OffloadSettings)
            {
                if (prop.RegistryKeyword.Equals("*UdpLsoV2IPv4", StringComparison.OrdinalIgnoreCase) && prop.IsEnabled)
                {
                    audit.IsUdpLsoActive = true;
                }
                else if (prop.RegistryKeyword.Equals("*LsoV2IPv4", StringComparison.OrdinalIgnoreCase) && prop.IsEnabled)
                {
                    audit.IsIpv4LsoActive = true;
                }
            }

            if (audit.IsUdpLsoActive)
            {
                audit.OffloadAdviceRu =
                    "На адаптере ZeroTier активен UDP Large Send Offload (*UdpLsoV2IPv4). При фризах, потере пакетов или скачках пинга рекомендуется отключить этот параметр в свойствах адаптера.";
                audit.Recommendations.Add(audit.OffloadAdviceRu);
            }
            else if (audit.IsIpv4LsoActive)
            {
                audit.OffloadAdviceRu =
                    "На адаптере ZeroTier активен Large Send Offload v2 IPv4 (*LsoV2IPv4). Если наблюдаются проблемы с веб-пультом или пропускной способностью, попробуйте отключить параметр в свойствах адаптера.";
                audit.Recommendations.Add(audit.OffloadAdviceRu);
            }

            if (audit.IsPublicProfileTrap)
            {
                audit.SummaryRu = "Внимание: профиль ZeroTier сброшен в Public (блокировка UDP-портов).";
            }
            else if (!audit.AdapterUp)
            {
                audit.SummaryRu = $"Адаптер ZeroTier ({audit.AdapterName}) отключён.";
            }
            else if (audit.IsMtuAbnormal)
            {
                audit.SummaryRu = $"Адаптер ZeroTier активен ({audit.NetworkCategory}), но обнаружен аномальный MTU {audit.Mtu}.";
            }
            else
            {
                audit.SummaryRu = $"Адаптер ZeroTier активен: профиль {audit.NetworkCategory}, MTU {audit.Mtu}.";
            }

            return audit;
        }

        /// <summary>
        /// Переводит сетевой профиль адаптера ZeroTier в Private в 1 клик с запросом UAC (runas).
        /// </summary>
        public async Task<ZeroTierOperationResult> FixZeroTierToPrivateUacAsync(
            int interfaceIndex,
            CancellationToken ct = default)
        {
            if (interfaceIndex <= 0)
            {
                return new ZeroTierOperationResult
                {
                    Ok = false,
                    Message = "Некорректный индекс сетевого интерфейса ZeroTier."
                };
            }

            string psCommand =
                $"Set-NetConnectionProfile -InterfaceIndex {interfaceIndex} -NetworkCategory Private -ErrorAction Stop";

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{psCommand}\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return new ZeroTierOperationResult
                    {
                        Ok = false,
                        Message = "Не удалось запустить PowerShell для смены профиля сети."
                    };
                }

                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                return proc.ExitCode == 0
                    ? new ZeroTierOperationResult
                    {
                        Ok = true,
                        Message = $"Профиль интерфейса ZeroTier (индекс {interfaceIndex}) переключён в Private."
                    }
                    : new ZeroTierOperationResult
                    {
                        Ok = false,
                        Message = $"PowerShell завершился с кодом {proc.ExitCode}. Проверьте права администратора и подключение ZeroTier."
                    };
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return new ZeroTierOperationResult
                {
                    Ok = false,
                    CancelledByUser = true,
                    Message = "Операция отменена пользователем в окне UAC."
                };
            }
            catch (OperationCanceledException)
            {
                return new ZeroTierOperationResult
                {
                    Ok = false,
                    Message = "Операция ожидания смены профиля ZeroTier отменена."
                };
            }
            catch (Exception ex)
            {
                return new ZeroTierOperationResult
                {
                    Ok = false,
                    Message = "Ошибка смены профиля ZeroTier на Private.",
                    Details = ex.Message
                };
            }
        }

        /// <summary>
        /// Определяет маршруты (DIRECT / RELAY / LAN / UNKNOWN) и задержку до подключённых игроков.
        /// Корректно обрабатывает необходимость прав администратора для чтения authtoken.secret без выброса исключений.
        /// </summary>
        public async Task<ZeroTierPeerRadarResult> GetPeerRoutesAsync(
            IEnumerable<string> connectedEndpoints,
            CancellationToken ct = default)
        {
            var result = new ZeroTierPeerRadarResult
            {
                CheckedAtUtc = DateTime.UtcNow
            };

            var endpoints = (connectedEndpoints ?? Array.Empty<string>())
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(e => e.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var adapterInfo = FindZeroTierAdapter();
            string? cliPath = FindZeroTierCli();
            result.CliFound = !string.IsNullOrEmpty(cliPath);
            result.CliPath = cliPath ?? string.Empty;

            if (endpoints.Count == 0)
            {
                return result;
            }

            // Предзаполняем базовые маршруты
            foreach (var ep in endpoints)
            {
                string ip = ExtractIpv4(ep);
                var route = new ZeroTierPeerRoute
                {
                    InputEndpoint = ep,
                    IpAddress = ip,
                    RouteMode = ClassifyNonZeroTierRoute(ip, adapterInfo?.Ipv4),
                    StatusBadgeRu = "Неизвестно"
                };

                if (route.RouteMode == "LAN")
                {
                    route.StatusBadgeRu = "LAN";
                }

                result.RoutesByEndpoint[ep] = route;
                if (!string.IsNullOrEmpty(ip) && !result.RoutesByIp.ContainsKey(ip))
                {
                    result.RoutesByIp[ip] = route;
                }
            }

            if (string.IsNullOrEmpty(cliPath))
            {
                result.ErrorMessage = "Утилита zerotier-cli.bat не найдена (ZeroTier не установлен или нестандартный путь).";
                return result;
            }

            // 1. Вызов zerotier-cli listpeers -j с таймаутом 3 с
            var peersCall = await RunZeroTierCliAsync(cliPath, "listpeers -j", ct).ConfigureAwait(false);
            if (peersCall.RequiresElevation)
            {
                result.RequiresElevation = true;
                result.ErrorMessage =
                    "Для чтения маршрутов ZeroTier (authtoken.secret) нужны права администратора. Запустите панель от имени администратора для отображения DIRECT/RELAY.";
                return result;
            }

            if (!peersCall.Ok || string.IsNullOrWhiteSpace(peersCall.StdOut))
            {
                result.ErrorMessage = string.IsNullOrWhiteSpace(peersCall.Error)
                    ? "Не удалось получить список пиров от zerotier-cli."
                    : peersCall.Error;
                return result;
            }

            var peersByNodeId = ParseZeroTierPeers(peersCall.StdOut);
            result.TotalPeersKnown = peersByNodeId.Count;

            if (peersByNodeId.Count == 0)
            {
                return result;
            }

            // 2. Получаем маску XOR для декодирования NodeID из MAC через listnetworks -j + наш MAC
            byte[]? nodeIdXorMask = null;
            byte? expectedFirstMacByte = null;

            var networksCall = await RunZeroTierCliAsync(cliPath, "listnetworks -j", ct).ConfigureAwait(false);
            var statusCall = await RunZeroTierCliAsync(cliPath, "status -j", ct).ConfigureAwait(false);

            if (adapterInfo != null && adapterInfo.MacBytes.Length == 6)
            {
                string? ownNodeIdHex = TryParseOwnNodeId(statusCall.StdOut);
                string? nwidHex = TryFindMatchingNetworkId(networksCall.StdOut, adapterInfo.Ipv4);

                expectedFirstMacByte = adapterInfo.MacBytes[0];
                nodeIdXorMask = DeriveXorMask(adapterInfo.MacBytes, ownNodeIdHex, nwidHex);
            }

            // 3. Читаем таблицу соседей ARP (Get-NetNeighbor с резервом arp -a)
            var arpTable = await GetArpTableAsync(adapterInfo?.InterfaceIndex ?? 0, ct).ConfigureAwait(false);

            foreach (var route in result.RoutesByEndpoint.Values)
            {
                if (string.IsNullOrEmpty(route.IpAddress))
                {
                    continue;
                }

                // Не перетираем явный LAN, если IP не найден в ARP-таблице ZeroTier
                if (!arpTable.TryGetValue(route.IpAddress, out var macBytes))
                {
                    continue;
                }

                route.MacAddress = FormatMac(macBytes);
                if (nodeIdXorMask == null || macBytes.Length != 6)
                {
                    continue;
                }

                if (expectedFirstMacByte.HasValue && macBytes[0] != expectedFirstMacByte.Value)
                {
                    continue;
                }

                string nodeId = DecodeNodeIdFromMac(macBytes, nodeIdXorMask);
                route.NodeId = nodeId;

                if (peersByNodeId.TryGetValue(nodeId, out var peer))
                {
                    route.LatencyMs = peer.LatencyMs >= 0 ? peer.LatencyMs : null;
                    if (!string.IsNullOrEmpty(peer.PreferredPath))
                    {
                        route.RouteMode = "DIRECT";
                        route.PreferredPath = peer.PreferredPath;
                        route.StatusBadgeRu = route.LatencyMs.HasValue
                            ? $"DIRECT {route.LatencyMs.Value} мс"
                            : "DIRECT";
                    }
                    else
                    {
                        route.RouteMode = "RELAY";
                        route.StatusBadgeRu = route.LatencyMs.HasValue
                            ? $"RELAY {route.LatencyMs.Value} мс (ретранслятор)"
                            : "RELAY (ретранслятор)";
                    }
                }
            }

            return result;
        }

        private static ZeroTierNicInfo? FindZeroTierAdapter()
        {
            ZeroTierNicInfo? best = null;
            int bestScore = int.MinValue;

            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    string combined = $"{nic.Name} {nic.Description}";
                    if (!combined.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int score = 0;
                    if (nic.OperationalStatus == OperationalStatus.Up)
                    {
                        score += 100;
                    }

                    IPInterfaceProperties? props = null;
                    try
                    {
                        props = nic.GetIPProperties();
                    }
                    catch (Exception ex)
                    {
                        PanelDiagLog.Warn("ZeroTierShield", ex, "чтение свойств адаптера");
                        continue;
                    }

                    string ipv4 = props.UnicastAddresses
                        .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(u => u.Address)
                        .FirstOrDefault(a => !IPAddress.IsLoopback(a) && !IsApipa(a))
                        ?.ToString() ?? string.Empty;

                    if (!string.IsNullOrEmpty(ipv4))
                    {
                        score += 50;
                    }

                    int ifIndex = 0;
                    int mtu = 0;
                    try
                    {
                        var ip4Props = props.GetIPv4Properties();
                        if (ip4Props != null)
                        {
                            ifIndex = ip4Props.Index;
                            mtu = ip4Props.Mtu;
                        }
                    }
                    catch (Exception ex)
                    {
                        // У выключенного адаптера GetIPv4Properties может бросать исключение
                        PanelDiagLog.Warn("ZeroTierShield", ex, "чтение GetIPv4Properties");
                    }

                    byte[] mac = Array.Empty<byte>();
                    try
                    {
                        mac = nic.GetPhysicalAddress().GetAddressBytes();
                    }
                    catch (Exception ex)
                    {
                        // Игнорируем ошибку чтения MAC
                        PanelDiagLog.Warn("ZeroTierShield", ex, "чтение MAC-адреса");
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = new ZeroTierNicInfo
                        {
                            Name = nic.Name,
                            Description = nic.Description,
                            IsUp = nic.OperationalStatus == OperationalStatus.Up,
                            InterfaceIndex = ifIndex,
                            Ipv4 = ipv4,
                            Mtu = mtu,
                            MacBytes = mac
                        };
                    }
                }
            }
            catch (Exception ex)
            {
                // Возвращаем null при сбое IP Helper API
                PanelDiagLog.Warn("ZeroTierShield", ex, "опрос адаптеров IP Helper");
            }

            return best;
        }

        private static void InspectFirewallForUdpRange(ZeroTierAdapterAudit audit, int basePort)
        {
            int[] requiredPorts = { basePort, basePort + 1, basePort + 2 };
            var privCovered = new HashSet<int>();
            var pubCovered = new HashSet<int>();
            bool explicitPublicBlock = false;

            try
            {
                dynamic? policy = null;
                Type? fwType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                if (fwType != null)
                {
                    policy = Activator.CreateInstance(fwType);
                }

                var (privEnabled, pubEnabled) = NetworkService.ReadFirewallProfileStates((object?)policy);
                if (!privEnabled && !pubEnabled)
                {
                    audit.FirewallPrivateOk = true;
                    audit.FirewallPublicOk = true;
                    audit.FirewallBlockedByExplicitBlockRule = false;
                    return;
                }

                if (policy == null)
                {
                    return;
                }

                foreach (dynamic rule in policy.Rules)
                {
                    try
                    {
                        if (!(bool)rule.Enabled) continue;
                        if ((int)rule.Direction != NET_FW_RULE_DIR_IN) continue;

                        int action = (int)rule.Action;
                        if (action != NET_FW_ACTION_ALLOW && action != NET_FW_ACTION_BLOCK) continue;

                        int proto = (int)rule.Protocol;
                        if (proto != NET_FW_IP_PROTOCOL_UDP && proto != NET_FW_IP_PROTOCOL_ANY) continue;

                        string appName = rule.ApplicationName as string ?? string.Empty;
                        if (!string.IsNullOrEmpty(appName) &&
                            !appName.EndsWith("valheim_server.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string localPorts = rule.LocalPorts as string ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(localPorts)) continue;

                        int profiles = (int)rule.Profiles;
                        bool hasPrivate = (profiles & NET_FW_PROFILE2_PRIVATE) != 0;
                        bool hasPublic = (profiles & NET_FW_PROFILE2_PUBLIC) != 0;
                        if (!hasPrivate && !hasPublic) continue;

                        foreach (int rp in requiredPorts)
                        {
                            if (!PortMatchesSpec(localPorts, rp))
                            {
                                continue;
                            }

                            if (action == NET_FW_ACTION_ALLOW)
                            {
                                if (hasPrivate) privCovered.Add(rp);
                                if (hasPublic) pubCovered.Add(rp);
                            }
                            else if (action == NET_FW_ACTION_BLOCK && hasPublic && pubEnabled &&
                                     !string.IsNullOrEmpty(appName))
                            {
                                explicitPublicBlock = true;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        // Игнорируем отдельное повреждённое правило Брандмауэра Windows
                        PanelDiagLog.Warn("ZeroTierShield", ex, "чтение правила брандмауэра");
                    }
                }

                audit.FirewallPrivateOk = !privEnabled || requiredPorts.All(privCovered.Contains);
                audit.FirewallPublicOk = !pubEnabled || requiredPorts.All(pubCovered.Contains);
                audit.FirewallBlockedByExplicitBlockRule = pubEnabled && explicitPublicBlock;
            }
            catch (Exception ex)
            {
                // Не роняем аудит при ошибке COM Брандмауэра Windows
                PanelDiagLog.Warn("ZeroTierShield", ex, "COM HNetCfg.FwPolicy2");
            }
        }

        private static async Task InspectProfileMtuAndOffloadAsync(ZeroTierAdapterAudit audit, CancellationToken ct)
        {
            string escapedName = EscapePsSingleQuoted(audit.AdapterName);
            string psScript =
                "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n" +
                "$ErrorActionPreference = 'SilentlyContinue'\n" +
                $"$ifIdx = {audit.InterfaceIndex}\n" +
                $"$name = '{escapedName}'\n" +
                "$cat = 'Unknown'\n" +
                "$profName = ''\n" +
                "$nlMtu = 0\n" +
                "if ($ifIdx -gt 0) {\n" +
                "  $prof = Get-NetConnectionProfile -InterfaceIndex $ifIdx -ErrorAction SilentlyContinue | Select-Object -First 1\n" +
                "  if ($null -ne $prof) {\n" +
                "    $cat = [string]$prof.NetworkCategory\n" +
                "    $profName = [string]$prof.Name\n" +
                "  }\n" +
                "  $ipif = Get-NetIPInterface -InterfaceIndex $ifIdx -AddressFamily IPv4 -ErrorAction SilentlyContinue | Select-Object -First 1\n" +
                "  if ($null -ne $ipif -and $null -ne $ipif.NlMtu) { $nlMtu = [int]$ipif.NlMtu }\n" +
                "}\n" +
                "$offload = @()\n" +
                "$props = Get-NetAdapterAdvancedProperty -Name $name -RegistryKeyword '*LsoV2IPv4','*UdpLsoV2IPv4' -ErrorAction SilentlyContinue\n" +
                "foreach ($p in $props) {\n" +
                "  $rv = ''\n" +
                "  if ($null -ne $p.RegistryValue) { $rv = [string]($p.RegistryValue -join ',') }\n" +
                "  $offload += @{ keyword = [string]$p.RegistryKeyword; displayName = [string]$p.DisplayName; displayValue = [string]$p.DisplayValue; registryValue = $rv }\n" +
                "}\n" +
                "@{ category = $cat; profileName = $profName; nlMtu = $nlMtu; offload = $offload } | ConvertTo-Json -Compress -Depth 4\n";

            try
            {
                var (exitCode, stdout, _) = await RunHiddenPowerShellAsync(psScript, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                {
                    return;
                }

                string jsonLine = ExtractJsonObjectLine(stdout);
                if (string.IsNullOrEmpty(jsonLine))
                {
                    return;
                }

                using var doc = JsonDocument.Parse(jsonLine);
                var root = doc.RootElement;

                if (root.TryGetProperty("category", out var catEl) && catEl.ValueKind == JsonValueKind.String)
                {
                    string cat = catEl.GetString() ?? "Unknown";
                    if (!string.IsNullOrWhiteSpace(cat))
                    {
                        audit.NetworkCategory = cat;
                    }
                }

                if (root.TryGetProperty("profileName", out var pnEl) && pnEl.ValueKind == JsonValueKind.String)
                {
                    audit.NetworkProfileName = pnEl.GetString() ?? string.Empty;
                }

                if (root.TryGetProperty("nlMtu", out var mtuEl) && mtuEl.ValueKind == JsonValueKind.Number && mtuEl.TryGetInt32(out int nlMtu) && nlMtu > 0)
                {
                    audit.Mtu = nlMtu;
                }

                if (root.TryGetProperty("offload", out var offEl) && offEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in offEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        string kw = GetJsonString(item, "keyword");
                        string dn = GetJsonString(item, "displayName");
                        string dv = GetJsonString(item, "displayValue");
                        string rv = GetJsonString(item, "registryValue");
                        bool enabled = !string.IsNullOrWhiteSpace(rv) &&
                                       !string.Equals(rv.Trim(), "0", StringComparison.Ordinal);

                        audit.OffloadSettings.Add(new AdapterOffloadSetting
                        {
                            RegistryKeyword = kw,
                            DisplayName = dn,
                            DisplayValue = dv,
                            RegistryValue = rv,
                            IsEnabled = enabled
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                // Не роняем аудит адаптера при сбое PowerShell
                PanelDiagLog.Warn("ZeroTierShield", ex, "аудит MTU и оффлоада");
            }
        }

        private static string? FindZeroTierCli()
        {
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

            var candidates = new[]
            {
                Path.Combine(programData, "ZeroTier", "One", "zerotier-cli.bat"),
                Path.Combine(pf86, "ZeroTier", "One", "zerotier-cli.bat"),
                Path.Combine(pf, "ZeroTier", "One", "zerotier-cli.bat")
            };

            return candidates.FirstOrDefault(File.Exists);
        }

        private static async Task<(bool Ok, bool RequiresElevation, string StdOut, string Error)> RunZeroTierCliAsync(
            string cliPath,
            string arguments,
            CancellationToken ct)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/d /s /c \"\"{cliPath}\" {arguments}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            try
            {
                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    return (false, false, string.Empty, "Не удалось запустить zerotier-cli.bat.");
                }

                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(CliTimeout);

                try
                {
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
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
                        // Игнорируем ошибку завершения
                    }

                    if (ct.IsCancellationRequested)
                    {
                        throw;
                    }

                    return (false, false, string.Empty, "Таймаут вызова zerotier-cli (3 сек).");
                }

                string stdOut = await outTask.ConfigureAwait(false);
                string stdErr = await errTask.ConfigureAwait(false);
                string combined = (stdOut + "\n" + stdErr).Trim();

                if (LooksLikeElevationError(combined))
                {
                    return (false, true, stdOut, "Требуются права администратора для доступа к authtoken.secret.");
                }

                if (proc.ExitCode != 0)
                {
                    return (false, false, stdOut, string.IsNullOrWhiteSpace(combined)
                        ? $"zerotier-cli завершился с кодом {proc.ExitCode}."
                        : combined);
                }

                return (true, false, stdOut, string.Empty);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (false, false, string.Empty, ex.Message);
            }
        }

        private static bool LooksLikeElevationError(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            return text.Contains("authtoken", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("permission denied", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("access denied", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("must be run as administrator", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("missing authentication token", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("could not open", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                   text.Contains("403", StringComparison.OrdinalIgnoreCase);
        }

        private static Dictionary<string, ParsedPeer> ParseZeroTierPeers(string json)
        {
            var dict = new Dictionary<string, ParsedPeer>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string trimmed = json.Trim();
                int arrStart = trimmed.IndexOf('[');
                int arrEnd = trimmed.LastIndexOf(']');
                if (arrStart < 0 || arrEnd <= arrStart)
                {
                    return dict;
                }

                using var doc = JsonDocument.Parse(trimmed.Substring(arrStart, arrEnd - arrStart + 1));
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    string addr = GetJsonString(el, "address").ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(addr)) continue;

                    int latency = -1;
                    if (el.TryGetProperty("latency", out var latEl) && latEl.ValueKind == JsonValueKind.Number && latEl.TryGetInt32(out int lat))
                    {
                        latency = lat;
                    }

                    string preferredPath = string.Empty;
                    if (el.TryGetProperty("paths", out var pathsEl) && pathsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var pathEl in pathsEl.EnumerateArray())
                        {
                            if (pathEl.ValueKind != JsonValueKind.Object) continue;
                            bool active = pathEl.TryGetProperty("active", out var actEl) && actEl.ValueKind == JsonValueKind.True;
                            bool preferred = pathEl.TryGetProperty("preferred", out var prefEl) && prefEl.ValueKind == JsonValueKind.True;
                            string pAddr = GetJsonString(pathEl, "address");
                            if (!string.IsNullOrWhiteSpace(pAddr) && (preferred || (active && string.IsNullOrEmpty(preferredPath))))
                            {
                                preferredPath = pAddr;
                                if (preferred) break;
                            }
                        }
                    }

                    dict[addr] = new ParsedPeer
                    {
                        NodeId = addr,
                        LatencyMs = latency,
                        PreferredPath = preferredPath
                    };
                }
            }
            catch (Exception ex)
            {
                // Не роняем радар при повреждённом JSON от zerotier-cli
                PanelDiagLog.Warn("ZeroTierShield", ex, "разбор JSON zerotier-cli");
            }

            return dict;
        }

        private static string? TryParseOwnNodeId(string statusJson)
        {
            if (string.IsNullOrWhiteSpace(statusJson))
            {
                return null;
            }

            try
            {
                string line = ExtractJsonObjectLine(statusJson);
                if (string.IsNullOrEmpty(line))
                {
                    return null;
                }

                using var doc = JsonDocument.Parse(line);
                string addr = GetJsonString(doc.RootElement, "address");
                return addr.Length == 10 ? addr.ToLowerInvariant() : null;
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ZeroTierShield", ex, "разбор адреса пира ZeroTier");
                return null;
            }
        }

        private static string? TryFindMatchingNetworkId(string networksJson, string ownZtIp)
        {
            if (string.IsNullOrWhiteSpace(networksJson))
            {
                return null;
            }

            try
            {
                string trimmed = networksJson.Trim();
                int arrStart = trimmed.IndexOf('[');
                int arrEnd = trimmed.LastIndexOf(']');
                if (arrStart < 0 || arrEnd <= arrStart)
                {
                    return null;
                }

                string? fallback = null;
                using var doc = JsonDocument.Parse(trimmed.Substring(arrStart, arrEnd - arrStart + 1));
                foreach (var net in doc.RootElement.EnumerateArray())
                {
                    if (net.ValueKind != JsonValueKind.Object) continue;
                    string nwid = GetJsonString(net, "id");
                    if (string.IsNullOrEmpty(nwid))
                    {
                        nwid = GetJsonString(net, "nwid");
                    }

                    if (nwid.Length != 16) continue;
                    fallback ??= nwid;

                    if (!string.IsNullOrEmpty(ownZtIp) &&
                        net.TryGetProperty("assignedAddresses", out var addrsEl) &&
                        addrsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in addrsEl.EnumerateArray())
                        {
                            string raw = a.GetString() ?? string.Empty;
                            string ipPart = raw.Split('/')[0];
                            if (string.Equals(ipPart, ownZtIp, StringComparison.OrdinalIgnoreCase))
                            {
                                return nwid;
                            }
                        }
                    }
                }

                return fallback;
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ZeroTierShield", ex, "чтение свойства пира ZeroTier");
                return null;
            }
        }

        /// <summary>
        /// Вычисляет 5-байтовую маску XOR для декодирования ZeroTier NodeID из байтов MAC[1..5].
        /// При наличии собственного NodeID и MAC выполняет самокалибровку напрямую (не зависит от порядка байтов).
        /// Иначе использует стандартную формулу ZeroTier MAC::fromAddress по 64-битному NetworkID.
        /// </summary>
        private static byte[]? DeriveXorMask(byte[] ownMac, string? ownNodeIdHex, string? nwidHex)
        {
            if (ownMac.Length == 6 && !string.IsNullOrEmpty(ownNodeIdHex) && TryParseHexBytes(ownNodeIdHex, out var ownNodeBytes) && ownNodeBytes.Length == 5)
            {
                return new[]
                {
                    (byte)(ownMac[1] ^ ownNodeBytes[0]),
                    (byte)(ownMac[2] ^ ownNodeBytes[1]),
                    (byte)(ownMac[3] ^ ownNodeBytes[2]),
                    (byte)(ownMac[4] ^ ownNodeBytes[3]),
                    (byte)(ownMac[5] ^ ownNodeBytes[4])
                };
            }

            if (!string.IsNullOrEmpty(nwidHex) && ulong.TryParse(nwidHex, System.Globalization.NumberStyles.HexNumber, null, out ulong nwid))
            {
                return new[]
                {
                    (byte)((nwid >> 8) & 0xFF),
                    (byte)((nwid >> 16) & 0xFF),
                    (byte)((nwid >> 24) & 0xFF),
                    (byte)((nwid >> 32) & 0xFF),
                    (byte)((nwid >> 40) & 0xFF)
                };
            }

            return null;
        }

        private static string DecodeNodeIdFromMac(byte[] mac, byte[] xorMask)
        {
            var nodeBytes = new byte[5];
            for (int i = 0; i < 5; i++)
            {
                nodeBytes[i] = (byte)(mac[i + 1] ^ xorMask[i]);
            }

            return Convert.ToHexString(nodeBytes).ToLowerInvariant();
        }

        private static async Task<Dictionary<string, byte[]>> GetArpTableAsync(int ztInterfaceIndex, CancellationToken ct)
        {
            var table = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            string filter = ztInterfaceIndex > 0 ? $"-InterfaceIndex {ztInterfaceIndex} " : string.Empty;
            string psScript =
                "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n" +
                $"Get-NetNeighbor {filter}-AddressFamily IPv4 -ErrorAction SilentlyContinue | " +
                "Where-Object { $_.LinkLayerAddress -and $_.LinkLayerAddress -ne '00-00-00-00-00-00' -and $_.LinkLayerAddress -ne 'FF-FF-FF-FF-FF-FF' } | " +
                "ForEach-Object { @{ ip = [string]$_.IPAddress; mac = [string]$_.LinkLayerAddress } } | " +
                "ConvertTo-Json -Compress\n";

            try
            {
                var (exitCode, stdout, _) = await RunHiddenPowerShellAsync(psScript, CliTimeout, ct).ConfigureAwait(false);
                if (exitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
                {
                    string trimmed = stdout.Trim();
                    if (trimmed.StartsWith('{'))
                    {
                        trimmed = "[" + trimmed + "]";
                    }

                    int start = trimmed.IndexOf('[');
                    int end = trimmed.LastIndexOf(']');
                    if (start >= 0 && end > start)
                    {
                        using var doc = JsonDocument.Parse(trimmed.Substring(start, end - start + 1));
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            string ip = GetJsonString(el, "ip");
                            string macStr = GetJsonString(el, "mac");
                            if (!string.IsNullOrEmpty(ip) && TryParseMac(macStr, out var macBytes))
                            {
                                table[ip] = macBytes;
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Перейдём к резервному arp -a
                PanelDiagLog.Warn("ZeroTierShield", ex, "опрос таблицы соседей PowerShell");
            }

            if (table.Count > 0)
            {
                return table;
            }

            // Резервный разбор стандартной команды arp -a
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "arp.exe",
                    Arguments = "-a",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    var outTask = proc.StandardOutput.ReadToEndAsync();
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(CliTimeout);
                    await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                    string output = await outTask.ConfigureAwait(false);

                    var arpRegex = new Regex(@"(\d{1,3}(?:\.\d{1,3}){3})\s+([0-9a-fA-F]{2}(?:-[0-9a-fA-F]{2}){5})");
                    foreach (Match m in arpRegex.Matches(output))
                    {
                        string ip = m.Groups[1].Value;
                        if (TryParseMac(m.Groups[2].Value, out var macBytes))
                        {
                            table[ip] = macBytes;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Возвращаем частичную/пустую таблицу ARP
                PanelDiagLog.Warn("ZeroTierShield", ex, "разбор arp -a");
            }

            return table;
        }

        private static string ClassifyNonZeroTierRoute(string ipStr, string? ztIpStr)
        {
            if (string.IsNullOrEmpty(ipStr) || !IPAddress.TryParse(ipStr, out var ip))
            {
                return "UNKNOWN";
            }

            if (IPAddress.IsLoopback(ip))
            {
                return "LAN";
            }

            byte[] b = ip.GetAddressBytes();
            if (b.Length != 4)
            {
                return "UNKNOWN";
            }

            // Если первый октет совпадает с нашим ZeroTier IP (например 10.x.x.x) - пока UNKNOWN до сверки ARP
            if (!string.IsNullOrEmpty(ztIpStr) && IPAddress.TryParse(ztIpStr, out var ztIp))
            {
                byte[] zb = ztIp.GetAddressBytes();
                if (zb.Length == 4 && zb[0] == b[0] && zb[1] == b[1])
                {
                    return "UNKNOWN";
                }
            }

            if (b[0] == 192 && b[1] == 168)
            {
                return "LAN";
            }

            if (b[0] == 172 && b[1] is >= 16 and <= 31)
            {
                return "LAN";
            }

            return "UNKNOWN";
        }

        private static string ExtractIpv4(string endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
            {
                return string.Empty;
            }

            var match = Ipv4Regex.Match(endpoint);
            return match.Success ? match.Groups[1].Value : string.Empty;
        }

        private static bool TryParseMac(string macText, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrWhiteSpace(macText))
            {
                return false;
            }

            string clean = macText.Trim().Replace("-", "").Replace(":", "").Replace(".", "");
            if (clean.Length != 12)
            {
                return false;
            }

            return TryParseHexBytes(clean, out bytes);
        }

        private static bool TryParseHexBytes(string hex, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            if (string.IsNullOrEmpty(hex) || hex.Length % 2 != 0)
            {
                return false;
            }

            try
            {
                bytes = Convert.FromHexString(hex);
                return true;
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("ZeroTierShield", ex, "проверка IP-подсети ZeroTier");
                return false;
            }
        }

        private static string FormatMac(byte[] bytes)
        {
            return string.Join("-", bytes.Select(b => b.ToString("X2")));
        }

        private static bool PortMatchesSpec(string spec, int port)
        {
            if (string.Equals(spec.Trim(), "*", StringComparison.Ordinal))
            {
                return true;
            }

            foreach (string part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part == "*") return true;
                int dash = part.IndexOf('-');
                if (dash > 0)
                {
                    if (int.TryParse(part[..dash], out int start) &&
                        int.TryParse(part[(dash + 1)..], out int end) &&
                        port >= start && port <= end)
                    {
                        return true;
                    }
                }
                else if (int.TryParse(part, out int exact) && exact == port)
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsApipa(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            return b.Length == 4 && b[0] == 169 && b[1] == 254;
        }

        private static string GetJsonString(JsonElement el, string prop)
        {
            if (el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String)
            {
                return val.GetString() ?? string.Empty;
            }

            return string.Empty;
        }

        private static string EscapePsSingleQuoted(string value)
        {
            return value.Replace("'", "''");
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
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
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
                    // Игнорируем ошибку остановки
                }

                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                return (-2, string.Empty, "Таймаут ожидания PowerShell.");
            }
        }

        private sealed class ZeroTierNicInfo
        {
            public string Name { get; init; } = string.Empty;
            public string Description { get; init; } = string.Empty;
            public bool IsUp { get; init; }
            public int InterfaceIndex { get; init; }
            public string Ipv4 { get; init; } = string.Empty;
            public int Mtu { get; init; }
            public byte[] MacBytes { get; init; } = Array.Empty<byte>();
        }

        private sealed class ParsedPeer
        {
            public string NodeId { get; init; } = string.Empty;
            public int LatencyMs { get; init; }
            public string PreferredPath { get; init; } = string.Empty;
        }
    }
}
