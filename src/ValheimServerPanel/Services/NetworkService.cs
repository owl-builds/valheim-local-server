using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.Win32;
using ValheimServerPanel.Models;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Автоматическое определение ZeroTier / LAN IPv4 и проверка/открытие правил Брандмауэра Windows (UDP Port..Port+2, Private + Public).
    /// </summary>
    public sealed class NetworkService
    {
        private const int NET_FW_IP_PROTOCOL_UDP = 17;
        private const int NET_FW_IP_PROTOCOL_ANY = 256;
        private const int NET_FW_RULE_DIR_IN = 1;
        private const int NET_FW_ACTION_ALLOW = 1;
        private const int NET_FW_PROFILE2_PRIVATE = 2;
        private const int NET_FW_PROFILE2_PUBLIC = 4;

        public NetworkDiagnosticResult Inspect(int basePort)
        {
            var result = new NetworkDiagnosticResult { Port = basePort };

            try
            {
                var nics = NetworkInterface.GetAllNetworkInterfaces();
                foreach (var nic in nics)
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                        continue;

                    var ipv4 = nic.GetIPProperties().UnicastAddresses
                        .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(u => u.Address)
                        .FirstOrDefault(a => !IPAddress.IsLoopback(a) && !IsApipa(a));

                    if (ipv4 == null) continue;

                    string nameDesc = $"{nic.Name} {nic.Description}";
                    if (nameDesc.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase))
                    {
                        result.ZeroTierConnected = true;
                        result.ZeroTierIp = ipv4.ToString();
                        result.ZeroTierAdapter = nic.Name;
                    }
                    else if (string.IsNullOrEmpty(result.LanIp) &&
                             !nameDesc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) &&
                             !nameDesc.Contains("VMware", StringComparison.OrdinalIgnoreCase) &&
                             !nameDesc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) &&
                             !nameDesc.Contains("WSL", StringComparison.OrdinalIgnoreCase))
                    {
                        result.LanIp = ipv4.ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("NetworkService", ex, "опрос сетевых интерфейсов");
            }

            InspectFirewall(result, basePort);
            return result;
        }

        private static bool IsApipa(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            return b.Length == 4 && b[0] == 169 && b[1] == 254;
        }

        /// <summary>
        /// Читает фактическое состояние профилей Private и Public Брандмауэра Windows.
        /// Сначала через COM HNetCfg.FwPolicy2, при сбое - через реестр и статус службы MpsSvc.
        /// </summary>
        internal static (bool PrivateEnabled, bool PublicEnabled) ReadFirewallProfileStates(object? policyObj)
        {
            bool? priv = null;
            bool? pub = null;
            dynamic? policy = policyObj;

            if (policy != null)
            {
                try
                {
                    priv = (bool)policy.FirewallEnabled[NET_FW_PROFILE2_PRIVATE];
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("NetworkService", ex, "COM FirewallEnabled[Private]");
                }

                try
                {
                    pub = (bool)policy.FirewallEnabled[NET_FW_PROFILE2_PUBLIC];
                }
                catch (Exception ex)
                {
                    PanelDiagLog.Warn("NetworkService", ex, "COM FirewallEnabled[Public]");
                }

                if (priv.HasValue && pub.HasValue)
                {
                    return (priv.Value, pub.Value);
                }
            }

            bool serviceDisabled = false;
            try
            {
                using var svcKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\MpsSvc");
                if (svcKey?.GetValue("Start") is int startVal && startVal == 4)
                {
                    serviceDisabled = true;
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("NetworkService", ex, "чтение службы MpsSvc");
            }

            if (serviceDisabled)
            {
                return (false, false);
            }

            if (!priv.HasValue)
            {
                priv = ReadFirewallProfileRegistry(
                    @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\StandardProfile",
                    defaultValue: true);
            }

            if (!pub.HasValue)
            {
                pub = ReadFirewallProfileRegistry(
                    @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\PublicProfile",
                    defaultValue: true);
            }

            return (priv.Value, pub.Value);
        }

        private static bool ReadFirewallProfileRegistry(string subKeyPath, bool defaultValue)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(subKeyPath);
                if (key?.GetValue("EnableFirewall") is int enabled)
                {
                    return enabled != 0;
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("NetworkService", ex, $"чтение реестра {subKeyPath}");
            }

            return defaultValue;
        }

        private static void InspectFirewall(NetworkDiagnosticResult res, int basePort)
        {
            int[] requiredPorts = { basePort, basePort + 1, basePort + 2 };
            var privCovered = new HashSet<int>();
            var pubCovered = new HashSet<int>();

            try
            {
                dynamic? policy = null;
                Type? fwType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                if (fwType != null)
                {
                    policy = Activator.CreateInstance(fwType);
                }

                var (privEnabled, pubEnabled) = ReadFirewallProfileStates((object?)policy);
                res.FirewallPrivateEnabled = privEnabled;
                res.FirewallPublicEnabled = pubEnabled;

                if (!privEnabled && !pubEnabled)
                {
                    res.FirewallPrivateOk = true;
                    res.FirewallPublicOk = true;
                    res.FirewallStatusText = "Брандмауэр выключен";
                    res.FirewallDetails = "Брандмауэр Windows выключен - порты сервера не блокируются";
                    return;
                }

                if (policy == null)
                {
                    res.FirewallStatusText = "Не проверено";
                    res.FirewallDetails = "COM HNetCfg.FwPolicy2 недоступен";
                    return;
                }

                foreach (dynamic rule in policy.Rules)
                {
                    try
                    {
                        if (!(bool)rule.Enabled) continue;
                        if ((int)rule.Direction != NET_FW_RULE_DIR_IN) continue;
                        if ((int)rule.Action != NET_FW_ACTION_ALLOW) continue;

                        int proto = (int)rule.Protocol;
                        if (proto != NET_FW_IP_PROTOCOL_UDP && proto != NET_FW_IP_PROTOCOL_ANY) continue;

                        // Пропускаем правила, жёстко привязанные к чужой программе (оставляем портовые правила без AppName или для valheim_server.exe)
                        string appName = rule.ApplicationName as string ?? "";
                        if (!string.IsNullOrEmpty(appName) &&
                            !appName.EndsWith("valheim_server.exe", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string localPorts = rule.LocalPorts as string ?? "";
                        if (string.IsNullOrWhiteSpace(localPorts)) continue;

                        int profiles = (int)rule.Profiles;
                        bool hasPrivate = (profiles & NET_FW_PROFILE2_PRIVATE) != 0;
                        bool hasPublic = (profiles & NET_FW_PROFILE2_PUBLIC) != 0;
                        if (!hasPrivate && !hasPublic) continue;

                        foreach (int rp in requiredPorts)
                        {
                            if (PortMatchesSpec(localPorts, rp))
                            {
                                if (hasPrivate) privCovered.Add(rp);
                                if (hasPublic) pubCovered.Add(rp);
                            }
                        }

                        if ((!privEnabled || privCovered.Count == requiredPorts.Length) &&
                            (!pubEnabled || pubCovered.Count == requiredPorts.Length))
                            break;
                    }
                    catch (Exception ex)
                    {
                        PanelDiagLog.Warn("NetworkService", ex, "чтение правила брандмауэра");
                    }
                }

                res.FirewallPrivateOk = !privEnabled || requiredPorts.All(privCovered.Contains);
                res.FirewallPublicOk = !pubEnabled || requiredPorts.All(pubCovered.Contains);

                if (res.FirewallAllOk)
                {
                    res.FirewallStatusText = $"Открыты UDP {basePort}-{basePort + 2}";
                    if (privEnabled && pubEnabled)
                    {
                        res.FirewallDetails = "Входящие правила активны для профилей Private и Public (совместимо с ZeroTier).";
                    }
                    else if (privEnabled)
                    {
                        res.FirewallDetails = "Входящие правила активны для включённого профиля Private (профиль Public выключен).";
                    }
                    else
                    {
                        res.FirewallDetails = "Входящие правила активны для включённого профиля Public (профиль Private выключен).";
                    }
                }
                else if (res.FirewallPrivateOk && !res.FirewallPublicOk)
                {
                    res.FirewallStatusText = "Закрыт для Public";
                    res.FirewallDetails = $"UDP {basePort}-{basePort + 2} открыты для Private, но НЕ для Public: Windows часто относит ZeroTier к сети Public и блокирует вход друзей.";
                }
                else if (!res.FirewallPrivateOk && res.FirewallPublicOk)
                {
                    res.FirewallStatusText = "Закрыт для Private";
                    res.FirewallDetails = $"UDP {basePort}-{basePort + 2} открыты только для Public, но не для Private.";
                }
                else
                {
                    res.FirewallStatusText = $"Закрыт ({basePort}-{basePort + 2})";
                    res.FirewallDetails = $"Нет разрешающих входящих UDP-правил для {basePort}-{basePort + 2} в активных профилях брандмауэра Windows.";
                }
            }
            catch (Exception ex)
            {
                PanelDiagLog.Warn("NetworkService", ex, "проверка брандмауэра");
                res.FirewallStatusText = "Ошибка проверки";
                res.FirewallDetails = ex.Message;
            }
        }

        private static bool PortMatchesSpec(string spec, int port)
        {
            if (string.Equals(spec.Trim(), "*", StringComparison.Ordinal))
                return true;

            foreach (string part in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part == "*") return true;
                int dash = part.IndexOf('-');
                if (dash > 0)
                {
                    if (int.TryParse(part[..dash], out int start) && int.TryParse(part[(dash + 1)..], out int end))
                    {
                        if (port >= start && port <= end) return true;
                    }
                }
                else if (int.TryParse(part, out int exact) && exact == port)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Открывает UDP Port..Port+2 в Брандмауэре Windows для Private и Public через возвышенный PowerShell (UAC).
        /// </summary>
        public async Task<(bool Ok, string Message)> OpenFirewallPortsElevatedAsync(int basePort)
        {
            int endPort = basePort + 2;
            string ruleName = $"Valheim Dedicated Server (UDP {basePort}-{endPort})";
            string psCommand =
                $"Remove-NetFirewallRule -DisplayName '{ruleName}' -ErrorAction SilentlyContinue; " +
                $"New-NetFirewallRule -DisplayName '{ruleName}' -Direction Inbound -Action Allow " +
                $"-Protocol UDP -LocalPort '{basePort}-{endPort}' -Profile Private,Public " +
                $"-Description 'ValheimServerPanel: UDP game/query ports for LAN and ZeroTier' | Out-Null";

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{psCommand}\"",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                    return (false, "Не удалось запустить процесс PowerShell для настройки Брандмауэра Windows.");

                await proc.WaitForExitAsync();
                return proc.ExitCode == 0
                    ? (true, $"Правило Брандмауэра Windows для UDP {basePort}-{endPort} (Private + Public) добавлено.")
                    : (false, $"PowerShell завершился с кодом {proc.ExitCode}.");
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return (false, "Операция отменена пользователем в окне UAC.");
            }
            catch (Exception ex)
            {
                return (false, "Ошибка открытия портов: " + ex.Message);
            }
        }
    }
}
