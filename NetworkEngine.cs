using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.AspNetCore.SignalR.Client;

namespace agilicomsptoolkit
{
    public sealed class DiagnosticCheckResult
    {
        public string Name { get; set; } = string.Empty;
        public bool Executed { get; set; }
        public bool Passed { get; set; }
        public int Weight { get; set; }
        public long DurationMs { get; set; }
        public string Remediation { get; set; } = string.Empty;
    }

    public sealed class DiagnosticSummary
    {
        public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
        public int Score { get; set; }
        public bool AllPassed { get; set; }
        public string Grade { get; set; } = string.Empty;
        public string PublicIpAddress { get; set; } = "-";
        public double DownloadMbps { get; set; }
        public double UploadMbps { get; set; }
        public List<DiagnosticCheckResult> Checks { get; set; } = new List<DiagnosticCheckResult>();
        public List<string> Remediations { get; set; } = new List<string>();

        public string ToMarkdown()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# Agilico Network Diagnostic Report ({Score}/100 - {Grade})");
            sb.AppendLine($"- **Generated (UTC):** {GeneratedAtUtc:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"- **Public IP:** {PublicIpAddress}");
            if (DownloadMbps > 0 || UploadMbps > 0)
            {
                sb.AppendLine($"- **Speed Test:** {DownloadMbps:F1} Mbps Down / {UploadMbps:F1} Mbps Up");
            }
            sb.AppendLine();
            sb.AppendLine("| Check | Status | Weight | Duration |");
            sb.AppendLine("|---|---|---:|---:|");
            foreach (var c in Checks)
            {
                string status = !c.Executed ? "Skipped" : (c.Passed ? "Passed" : "Failed");
                sb.AppendLine($"| {c.Name} | {status} | {c.Weight} | {c.DurationMs} ms |");
            }
            if (Remediations.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Recommended Remediations");
                foreach (var r in Remediations)
                {
                    sb.AppendLine($"- {r}");
                }
            }
            return sb.ToString();
        }
    }

    public class NetworkEngine
    {
        public delegate void LogHandler(string message, bool isError = false);
        public delegate void ProgressHandler(string testName, string status, string details);
        public delegate void TestCompleteHandler(bool success, int score);

        public event LogHandler? OnLog;
        public event ProgressHandler? OnProgress;
        public event TestCompleteHandler? OnComplete;

        private CancellationTokenSource? _cts;

        // Configuration defaults from official Agilico Network Guidance
        public string DomainToCheck { get; set; } = "customerportal.hp2k.co.uk";
        public string LocalSipPortStr { get; set; } = "5060";
        public string SipAlgServer { get; set; } = "sip.linphone.org";
        public int SipAlgPort { get; set; } = 5060;
        public int LocalSipPort { get; set; } = 5060;
        public string StunServer { get; set; } = "stun-gb-a.hp2k.co.uk";
        public int StunPort { get; set; } = 3478;
        public bool IsSimulationMode { get; set; } = false;
        public string PublicIpAddress { get; set; } = "-";
        
        public double LastDownloadMbps { get; set; } = 0;
        public double LastUploadMbps { get; set; } = 0;
        public DiagnosticSummary? LastDiagnosticSummary { get; private set; }

        // Selected tests to run (index 0 to 9)
        public bool[] SelectedTests { get; set; } = new bool[10] { true, true, true, true, true, true, true, true, true, true };

        // Packet Capture Service
        public PcapCapturer Pcap { get; } = new PcapCapturer();

        // Live settings loaded from softphone registry
        public string ServerUsername { get; set; } = "";
        public string ClientToken { get; private set; } = "";
        public int ClientUserId { get; set; } = 0;
        public string PresenceUrl { get; set; } = "http://v3.presence.eu-beta.hp2k.co.uk/Presence";
        public string SignallingUrl { get; set; } = "http://v1.softsignalling.eu-j.hp2k.co.uk/Signals";
        public string RoomsUrl { get; set; } = "http://v1.rooms.eu-beta.hp2k.co.uk/Rooms";

        public bool HasLocalConnectivityIssue { get; private set; } = false;
        public string LocalConnectivityIssueReason { get; private set; } = "";

        // Google DNS servers mentioned in the guide
        private readonly string[] GoogleDnsServers = { "8.8.8.8", "8.8.4.4" };

        // STUN Servers mentioned in the guide
        private readonly (string host, string ip)[] AgilicoStunServers = new[]
        {
            ("stun-gb-a.hp2k.co.uk", "109.73.119.38"),
            ("stun-gb-b.hp2k.co.uk", "109.73.119.39"),
            ("stun-eu-a.hp2k.co.uk", "109.73.119.38"),
            ("stun-eu-b.hp2k.co.uk", "109.73.119.39")
        };

        private readonly (string host, string ip)[] GoogleStunServers = new[]
        {
            ("stun.l.google.com", "74.125.250.129"),
            ("stun1.l.google.com", "74.125.250.129"),
            ("stun2.l.google.com", "74.125.250.129"),
            ("stun3.l.google.com", "74.125.250.129"),
            ("stun4.l.google.com", "74.125.250.129")
        };

        public NetworkEngine()
        {
            // Load registry options if available
            LoadSettingsFromRegistry();
        }

        private void LoadSettingsFromRegistry()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\DMC\WindowsSoftphone\v1"))
                {
                    if (key != null)
                    {
                        ServerUsername = key.GetValue("ServerUsername")?.ToString() ?? "";
                        ClientToken = key.GetValue("ClientToken")?.ToString() ?? "";
                        if (int.TryParse(key.GetValue("ClientUserID")?.ToString(), out int uId))
                        {
                            ClientUserId = uId;
                        }
                    }
                }

                using (var servicesKey = Registry.CurrentUser.OpenSubKey(@"Software\DMC\WindowsSoftphone\v1\Services"))
                {
                    if (servicesKey != null)
                    {
                        PresenceUrl = servicesKey.GetValue("Presence")?.ToString() ?? PresenceUrl;
                        SignallingUrl = servicesKey.GetValue("Signalling")?.ToString() ?? SignallingUrl;
                        RoomsUrl = servicesKey.GetValue("Rooms")?.ToString() ?? RoomsUrl;
                    }
                }
                Log($"Registry configuration loaded. Username: {ServerUsername}, UserID: {ClientUserId}");
            }
            catch (Exception ex)
            {
                Log($"Failed to load registry settings: {ex.Message}", true);
            }
        }

        private async Task RunEnvironmentScanAsync(CancellationToken token)
        {
            await Task.Run(() =>
            {
                Log("=================================================================");
                Log("ENVIRONMENT & NETWORK ADAPTER SCAN");
                Log("=================================================================");

                if (!string.IsNullOrEmpty(ServerUsername))
                {
                    bool hasToken = !string.IsNullOrEmpty(ClientToken);
                    Log($"Registry credentials: Username={ServerUsername}, UserID={ClientUserId}, AuthTokenPresent={hasToken}");
                }
                else
                {
                    Log("Registry credentials: None found. Softphone may not be registered.");
                }

                try
                {
                    bool procFound = false;
                    int currentPid = Environment.ProcessId;
                    foreach (var proc in System.Diagnostics.Process.GetProcesses())
                    {
                        using (proc)
                        {
                            try
                            {
                                if (proc.Id == currentPid) continue;
                                string name = proc.ProcessName.ToLower();
                                if (name.Contains("toolkit")) continue;
                                if (name.Contains("agilicoconnect") || name.Contains("softphone") || name.Contains("dmc") || (name.Contains("agilico") && !name.Contains("toolkit")))
                                {
                                    Log($"Active Softphone Process: '{proc.ProcessName}' (PID: {proc.Id}) is running.");
                                    procFound = true;
                                }
                            }
                            catch { }
                        }
                    }
                    if (!procFound) Log("Active Softphone Process: No running softphone processes detected.");
                }
                catch (Exception ex)
                {
                    Log($"Error scanning processes: {ex.Message}");
                }

                try
                {
                    Log("Scanning network adapters for DHCP, IP and gateway configuration...");
                    var interfaces = NetworkInterface.GetAllNetworkInterfaces();
                    int upAdapters = 0;
                    int validConfiguredAdapters = 0;
                    var issueReasons = new List<string>();

                    foreach (var ni in interfaces)
                    {
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                            continue;

                        string adapterName = ni.Name;
                        string adapterDesc = ni.Description;
                        Log($"Adapter: '{adapterName}' ({adapterDesc})");
                        string speedStr = (ni.Speed > 0) ? $"{(ni.Speed / 1000000.0):0} Mbps" : "Unknown";
                        Log($"  Status: {ni.OperationalStatus}, Type: {ni.NetworkInterfaceType}, Speed: {speedStr}");

                        if (ni.OperationalStatus != OperationalStatus.Up)
                        {
                            Log($"  [INFO] Adapter is offline/disconnected.");
                            continue;
                        }

                        upAdapters++;
                        var props = ni.GetIPProperties();
                        
                        bool isDhcpEnabled = false;
                        try
                        {
                            var ipv4Props = props.GetIPv4Properties();
                            if (ipv4Props != null) isDhcpEnabled = ipv4Props.IsDhcpEnabled;
                        }
                        catch { }

                        Log($"  DHCP Configuration: {(isDhcpEnabled ? "Enabled (Dynamic IP)" : "Disabled (Static IP)")}");

                        var dhcpServers = new List<string>();
                        foreach (var dhcp in props.DhcpServerAddresses) dhcpServers.Add(dhcp.ToString());
                        if (isDhcpEnabled && dhcpServers.Count > 0) Log($"  DHCP Server: {string.Join(", ", dhcpServers)}");

                        var gateways = new List<string>();
                        foreach (var gw in props.GatewayAddresses) gateways.Add(gw.Address.ToString());
                        Log($"  Default Gateway: {(gateways.Count > 0 ? string.Join(", ", gateways) : "NONE (No connection to router)")}");

                        var ipv4Addresses = new List<string>();
                        bool hasApipa = false;
                        bool hasZeroIp = false;

                        foreach (var addr in props.UnicastAddresses)
                        {
                            if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                            {
                                string ipStr = addr.Address.ToString();
                                ipv4Addresses.Add(ipStr);
                                if (ipStr.StartsWith("169.254")) hasApipa = true;
                                if (ipStr == "0.0.0.0") hasZeroIp = true;
                            }
                        }

                        Log($"  IP Addresses: {(ipv4Addresses.Count > 0 ? string.Join(", ", ipv4Addresses) : "None assigned")}");

                        var dnsServers = new List<string>();
                        foreach (var dns in props.DnsAddresses) dnsServers.Add(dns.ToString());
                        Log($"  DNS Servers: {(dnsServers.Count > 0 ? string.Join(", ", dnsServers) : "NONE configured")}");

                        string descLower = adapterDesc.ToLower();
                        string nameLower = adapterName.ToLower();
                        bool isVpn = ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel || ni.NetworkInterfaceType == NetworkInterfaceType.Ppp || 
                            nameLower.Contains("vpn") || nameLower.Contains("tap") || nameLower.Contains("tun") || nameLower.Contains("globalprotect") || 
                            nameLower.Contains("cisco") || nameLower.Contains("anyconnect") || nameLower.Contains("fortinet") || nameLower.Contains("forticlient") || 
                            nameLower.Contains("wireguard") || nameLower.Contains("tailscale") || nameLower.Contains("zerotier") || nameLower.Contains("checkpoint") || 
                            nameLower.Contains("sonicwall") || nameLower.Contains("pulse") || descLower.Contains("vpn") || descLower.Contains("tap") || 
                            descLower.Contains("tun") || descLower.Contains("virtual adapter") || descLower.Contains("fortinet") || descLower.Contains("globalprotect");

                        if (isVpn)
                        {
                            Log($"  [WARNING] Active VPN/Virtual adapter detected. Active VPNs can introduce routing overhead, packet loss, and MTU issues.", true);
                        }

                        if (hasApipa)
                        {
                            string msg = $"Adapter '{adapterName}' has a self-assigned APIPA IP address ({string.Join(", ", ipv4Addresses)}). DHCP server failed to assign an IP address. Check local router connection.";
                            Log($"  [CRITICAL] {msg}", true);
                            issueReasons.Add(msg);
                        }
                        else if (hasZeroIp || ipv4Addresses.Count == 0)
                        {
                            string msg = $"Adapter '{adapterName}' has no valid IP address assigned (0.0.0.0 or empty). Check physical cable or Wi-Fi router connection.";
                            Log($"  [CRITICAL] {msg}", true);
                            issueReasons.Add(msg);
                        }
                        else if (gateways.Count == 0 && !isVpn)
                        {
                            string msg = $"Adapter '{adapterName}' is active but has no Default Gateway configured. It cannot route traffic to the internet or Agilico portal.";
                            Log($"  [CRITICAL] {msg}", true);
                            issueReasons.Add(msg);
                        }
                        else if (dnsServers.Count == 0 && !isVpn)
                        {
                            string msg = $"Adapter '{adapterName}' has no DNS servers configured. Domain resolution will fail.";
                            Log($"  [CRITICAL] {msg}", true);
                            issueReasons.Add(msg);
                        }
                        else
                        {
                            if (!isVpn) validConfiguredAdapters++;
                        }
                    }

                    if (upAdapters == 0)
                    {
                        HasLocalConnectivityIssue = true;
                        LocalConnectivityIssueReason = "All network adapters are offline/disconnected. Check your network cables or Wi-Fi status.";
                        Log($"[CRITICAL] {LocalConnectivityIssueReason}", true);
                    }
                    else if (validConfiguredAdapters == 0)
                    {
                        HasLocalConnectivityIssue = true;
                        LocalConnectivityIssueReason = issueReasons.Count > 0 ? string.Join(" | ", issueReasons) : "No network adapter has a valid IP address, Gateway, and DNS server configuration to connect to the router/internet.";
                        Log($"[CRITICAL] Local connectivity issue: {LocalConnectivityIssueReason}", true);
                    }
                    else
                    {
                        HasLocalConnectivityIssue = false;
                        LocalConnectivityIssueReason = "";
                        Log($"Network scan completed. Found {validConfiguredAdapters} active, correctly configured physical network adapter(s).");
                    }
                }
                catch (Exception ex)
                {
                    Log($"Error scanning adapters: {ex.Message}");
                }
                Log("=================================================================");
                Log("");
            }, token);
        }

        public class LocalNetworkInfo
        {
            public string Status { get; set; } = "Disconnected";
            public string IpAddress { get; set; } = "-";
            public string SubnetMask { get; set; } = "-";
            public string Gateway { get; set; } = "-";
            public string DnsServers { get; set; } = "-";
            public string Vlan { get; set; } = "Untagged";
            public string WifiInfo { get; set; } = "-";
            public string PublicIpAddress { get; set; } = "-";
            public bool IsOk { get; set; } = false;
        }

        public LocalNetworkInfo GetLocalNetworkInfo()
        {
            var info = new LocalNetworkInfo();
            try
            {
                var interfaces = NetworkInterface.GetAllNetworkInterfaces();
                foreach (var ni in interfaces)
                {
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;

                    var props = ni.GetIPProperties();
                    var gateways = new List<string>();
                    foreach (var gw in props.GatewayAddresses) gateways.Add(gw.Address.ToString());

                    string ipStr = "";
                    string maskStr = "";
                    foreach (var addr in props.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            ipStr = addr.Address.ToString();
                            maskStr = addr.IPv4Mask?.ToString() ?? "";
                            break;
                        }
                    }

                    if (string.IsNullOrEmpty(ipStr)) continue;

                    bool isApipa = ipStr.StartsWith("169.254");
                    bool isZero = ipStr == "0.0.0.0";
                    
                    var dnsServers = new List<string>();
                    foreach (var dns in props.DnsAddresses) dnsServers.Add(dns.ToString());

                    string desc = ni.Description.ToLower();
                    string name = ni.Name.ToLower();
                    bool isVpn = ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel || ni.NetworkInterfaceType == NetworkInterfaceType.Ppp || 
                        name.Contains("vpn") || name.Contains("tap") || name.Contains("tun") || name.Contains("globalprotect") || 
                        name.Contains("cisco") || name.Contains("anyconnect") || name.Contains("fortinet") || name.Contains("forticlient") || 
                        name.Contains("wireguard") || name.Contains("tailscale") || name.Contains("zerotier") || name.Contains("checkpoint") || 
                        name.Contains("sonicwall") || name.Contains("pulse") || desc.Contains("vpn") || desc.Contains("tap") || 
                        desc.Contains("tun") || desc.Contains("virtual adapter") || desc.Contains("fortinet") || desc.Contains("globalprotect");

                    if (!isApipa && !isZero && gateways.Count > 0)
                    {
                        info.Status = isVpn ? "Connected (VPN Active)" : "Connected";
                        info.IpAddress = ipStr;
                        info.SubnetMask = maskStr;
                        info.Gateway = string.Join(", ", gateways);
                        info.DnsServers = dnsServers.Count > 0 ? string.Join(", ", dnsServers) : "None";
                        info.Vlan = GetInterfaceVlanId(ni.Id);
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                        {
                            info.WifiInfo = GetWifiDetails();
                        }
                        info.IsOk = true;
                        return info; 
                    }
                    
                    if (!info.IsOk)
                    {
                        if (isApipa) info.Status = "No Router Connection (APIPA)";
                        else if (isZero) info.Status = "No IP Address (0.0.0.0)";
                        else info.Status = "Connected (No Gateway)";
                        
                        info.IpAddress = ipStr;
                        info.SubnetMask = maskStr;
                        info.Gateway = gateways.Count > 0 ? string.Join(", ", gateways) : "None";
                        info.DnsServers = dnsServers.Count > 0 ? string.Join(", ", dnsServers) : "None";
                        info.Vlan = GetInterfaceVlanId(ni.Id);
                        if (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                        {
                            info.WifiInfo = GetWifiDetails();
                        }
                    }
                }
            }
            catch { }
            info.PublicIpAddress = PublicIpAddress;
            return info;
        }

        public async Task<string> ResolvePublicIpAsync(CancellationToken token)
        {
            if (IsSimulationMode)
            {
                PublicIpAddress = "198.51.100.42";
                return PublicIpAddress;
            }

            try
            {
                // Try Agilico STUN or Google STUN
                string[] stunServers = { "stun.l.google.com", "stun-gb-a.hp2k.co.uk" };
                foreach (var server in stunServers)
                {
                    if (token.IsCancellationRequested) break;
                    var (ok, publicIp, _) = await QueryStunServerAsync(server, 3478, token);
                    if (ok && !string.IsNullOrEmpty(publicIp))
                    {
                        PublicIpAddress = publicIp;
                        return publicIp;
                    }
                }
            }
            catch { }

            return PublicIpAddress;
        }

        private string GetWifiDetails()
        {
            try
            {
                using var proc = new System.Diagnostics.Process();
                proc.StartInfo.FileName = System.IO.Path.Combine(Environment.SystemDirectory, "netsh.exe");
                proc.StartInfo.Arguments = "wlan show interfaces";
                proc.StartInfo.UseShellExecute = false;
                proc.StartInfo.RedirectStandardOutput = true;
                proc.StartInfo.CreateNoWindow = true;
                proc.Start();

                var readTask = proc.StandardOutput.ReadToEndAsync();
                bool exited = proc.WaitForExit(3000);
                if (!exited)
                {
                    try { proc.Kill(); } catch { }
                    proc.WaitForExit(500);
                }
                string output = exited ? readTask.Result : "";

                string ssid = "Unknown";
                string signal = "";
                string radio = "";

                foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = line.Trim();
                    int colonIdx = trimmed.IndexOf(':');
                    if (colonIdx < 0) continue;

                    string key = trimmed.Substring(0, colonIdx).Trim();
                    string val = trimmed.Substring(colonIdx + 1).Trim();

                    if (key == "SSID")
                        ssid = val;
                    else if (key == "Signal")
                        signal = val;
                    else if (key == "Radio type")
                        radio = val;
                }

                if (ssid != "Unknown")
                    return $"{ssid} ({signal} / {radio})";
            }
            catch { }
            return "Active (Details Unavailable)";
        }

        private static string GetInterfaceVlanId(string interfaceGuid)
        {
            try
            {
                using (var classKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}"))
                {
                    if (classKey != null)
                    {
                        string cleanGuid = interfaceGuid.Trim('{', '}');
                        foreach (var subKeyName in classKey.GetSubKeyNames())
                        {
                            if (subKeyName.Length != 4) continue;
                            using (var subKey = classKey.OpenSubKey(subKeyName))
                            {
                                if (subKey == null) continue;
                                var instanceId = subKey.GetValue("NetCfgInstanceId") as string;
                                if (instanceId != null && string.Equals(instanceId.Trim('{', '}'), cleanGuid, StringComparison.OrdinalIgnoreCase))
                                {
                                    string[] vlanValueNames = { "VlanID", "*VlanID", "VLAN_ID", "VlanId", "VLANID" };
                                    foreach (var valName in vlanValueNames)
                                    {
                                        var val = subKey.GetValue(valName);
                                        if (val != null)
                                        {
                                            string vlanStr = val.ToString()?.Trim() ?? "";
                                            if (!string.IsNullOrEmpty(vlanStr) && vlanStr != "0" && vlanStr != "1")
                                            {
                                                return vlanStr;
                                            }
                                        }
                                    }
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                // Silently ignore registry access permissions issues or other exceptions
            }
            return "Untagged";
        }

        public bool CheckLocalConnectivityBeforeTest(string testName)
        {
            if (HasLocalConnectivityIssue)
            {
                Log($"Skipping '{testName}' due to local network connectivity failure.");
                UpdateProgress(testName, "Failed", "Skipped - Local network failure");
                return true;
            }
            return false;
        }

        public string GetLocalIpAddress()
        {
            try
            {
                using (Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
                {
                    socket.Connect("8.8.8.8", 65530);
                    IPEndPoint? endPoint = socket.LocalEndPoint as IPEndPoint;
                    return endPoint?.Address.ToString() ?? "127.0.0.1";
                }
            }
            catch
            {
                return "127.0.0.1";
            }
        }

        public void Cancel()
        {
            var cts = _cts;
            if (cts != null)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        private void Log(string message, bool isError = false)
        {
            OnLog?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}", isError);
        }

        private void UpdateProgress(string testName, string status, string details)
        {
            OnProgress?.Invoke(testName, status, details);
        }

        public async Task<bool> RunDiagnosticsAsync(Func<CancellationToken, Task<(double download, double upload)>>? speedTestCallback = null)
        {
            var localCts = new CancellationTokenSource();
            var oldCts = Interlocked.Exchange(ref _cts, localCts);
            oldCts?.Dispose();
            var token = localCts.Token;

            Log("Starting Agilico Network Diagnostic Tool...");
            Log("=================================================================");
            Log($"Timestamp:         {DateTime.Now}");
            Log($"OS Version:        {Environment.OSVersion}");
            Log($"Local IP Address:  {GetLocalIpAddress()}");
            Log($"Diagnostic Scope:  Strictly checking Agilico KB Network Guidance");
            Log("=================================================================");
            Log("All tests are running directly against the servers and ports specified in the network guide.");

            // --- Local Network Status (logged before any tests) ---
            try
            {
                Log("");
                Log("=================================================================");
                Log("LOCAL NETWORK STATUS");
                Log("=================================================================");
                Log($"Last Speed Test:  Download: {LastDownloadMbps:F1} Mbps | Upload: {LastUploadMbps:F1} Mbps");
                Log("-----------------------------------------------------------------");
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    string speedStr = ni.Speed > 0
                        ? $"{ni.Speed / 1_000_000.0:0} Mbps"
                        : "Unknown";
                    Log($"Adapter:  {ni.Name} ({ni.Description})");
                    Log($"  Status: {ni.OperationalStatus}, Type: {ni.NetworkInterfaceType}, Speed: {speedStr}");

                    if (ni.OperationalStatus != OperationalStatus.Up)
                    {
                        Log("  (Adapter is offline/disconnected - skipping detail)");
                        continue;
                    }

                    var props = ni.GetIPProperties();

                    // IP addresses
                    var ipv4List = new List<string>();
                    foreach (var addr in props.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                            ipv4List.Add($"{addr.Address}/{addr.IPv4Mask}");
                    }
                    Log($"  IPv4:   {(ipv4List.Count > 0 ? string.Join(", ", ipv4List) : "None")}");

                    // Gateway
                    var gwList = new List<string>();
                    foreach (var gw in props.GatewayAddresses) gwList.Add(gw.Address.ToString());
                    Log($"  Gateway:{(gwList.Count > 0 ? " " + string.Join(", ", gwList) : " None")}");

                    // DNS
                    var dnsList = new List<string>();
                    foreach (var dns in props.DnsAddresses) dnsList.Add(dns.ToString());
                    Log($"  DNS:    {(dnsList.Count > 0 ? string.Join(", ", dnsList) : "None")}");

                    // Traffic counters
                    try
                    {
                        var stats = ni.GetIPStatistics();
                        Log($"  Bytes Sent:     {stats.BytesSent:N0}");
                        Log($"  Bytes Received: {stats.BytesReceived:N0}");
                    }
                    catch { Log("  Traffic stats: N/A"); }
                }
                Log("=================================================================");
                Log("");
            }
            catch (Exception ex)
            {
                Log($"[WARN] Could not log local network status: {ex.Message}");
            }
            // --- End Local Network Status ---

            try
            {
                await RunEnvironmentScanAsync(token);

                var checkDurationsMs = new long[10];
                async Task<bool> TimedCheckAsync(int index, Func<Task<bool>> action)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    bool ok = await action().ConfigureAwait(false);
                    sw.Stop();
                    checkDurationsMs[index] = sw.ElapsedMilliseconds;
                    return ok;
                }

                // Test 1: DNS Domain Resolution & Google DNS
                bool dnsPass = true;
                if (SelectedTests[0])
                {
                    dnsPass = await TimedCheckAsync(0, () => RunDnsTestsAsync(token));
                }
                else
                {
                    Log("Test 1: Skipped by user selection.");
                    UpdateProgress("DNS Domain & Resolution Check", "Skipped", "Skipped by user");
                }
                if (token.IsCancellationRequested) return false;

                // Test: Bandwidth Speed Test
                if (speedTestCallback != null)
                {
                    UpdateProgress("Bandwidth Speed Test", "Running", "Measuring download and upload speeds...");
                    Log("Running Bandwidth Speed Test...");
                    try
                    {
                        var speeds = await speedTestCallback(token);
                        LastDownloadMbps = speeds.download;
                        LastUploadMbps = speeds.upload;
                        UpdateProgress("Bandwidth Speed Test", "Passed", $"Pass - Down: {speeds.download:F1} Mbps | Up: {speeds.upload:F1} Mbps");
                        Log($"Bandwidth Speed Test Completed: Down: {speeds.download:F1} Mbps | Up: {speeds.upload:F1} Mbps");
                    }
                    catch (Exception ex)
                    {
                        Log($"Bandwidth Speed Test Error: {ex.Message}", true);
                        UpdateProgress("Bandwidth Speed Test", "Failed", "Fail - Speed test encountered an error");
                    }
                }
                else
                {
                    UpdateProgress("Bandwidth Speed Test", "Skipped", "Skipped by configuration");
                }
                if (token.IsCancellationRequested) return false;

                // Test 2: HTTP/HTTPS (Ports 80/443) Web Requests
                bool httpPass = true;
                if (SelectedTests[1])
                {
                    httpPass = await TimedCheckAsync(1, () => RunHttpHttpsTestsAsync(token));
                }
                else
                {
                    Log("Test 2: Skipped by user selection.");
                    UpdateProgress("HTTP/HTTPS Outbound Probes", "Skipped", "Skipped by user");
                }
                if (token.IsCancellationRequested) return false;

                // Test 3: NTP Subsystem (UDP Port 123)
                bool ntpPass = true;
                if (SelectedTests[2])
                {
                    ntpPass = await TimedCheckAsync(2, () => RunNtpTestAsync(token));
                }
                else
                {
                    Log("Test 3: Skipped by user selection.");
                    UpdateProgress("NTP Subsystem (UDP 123)", "Skipped", "Skipped by user");
                }
                if (token.IsCancellationRequested) return false;

                // Test 4: Agilico STUN Servers (UDP Port 3478)
                bool agilicoStunPass = true;
                if (SelectedTests[3])
                {
                    agilicoStunPass = await TimedCheckAsync(3, () => RunAgilicoStunTestsAsync(token));
                }
                else
                {
                    Log("Test 4: Skipped by user selection.");
                    UpdateProgress("Agilico STUN Servers", "Skipped", "Skipped by user");
                }
                if (token.IsCancellationRequested) return false;

                // Test 5: Google STUN Servers (UDP Port 3478)
                bool googleStunPass = true;
                if (SelectedTests[4])
                {
                    googleStunPass = await TimedCheckAsync(4, () => RunGoogleStunTestsAsync(token));
                }
                else
                {
                    Log("Test 5: Skipped by user selection.");
                    UpdateProgress("Google STUN Servers", "Skipped", "Skipped by user");
                }
                if (token.IsCancellationRequested) return false;

                // Test 6: NAT Routing & Hops Check
                bool natHopsPass = true;
                if (SelectedTests[5])
                {
                    natHopsPass = await TimedCheckAsync(5, () => RunNatHopsTestAsync(token));
                }
                else
                {
                    Log("Test 6: Skipped by user selection.");
                    UpdateProgress("NAT Routing & Hops Check", "Skipped", "Skipped by user");
                }
                if (token.IsCancellationRequested) return false;

                // Test 7: NAT Port Randomness Check
                bool natPortPass = true;
                if (SelectedTests[6])
                {
                    natPortPass = await TimedCheckAsync(6, () => RunNatPortRandomnessTestAsync(token));
                }
                else
                {
                    Log("Test 7: Skipped by user selection.");
                    UpdateProgress("NAT Port Randomization (RFC 6056)", "Skipped", "Skipped by user");
                }
                if (token.IsCancellationRequested) return false;

                // Test 8: SIP ALG Detection (UDP Port 5060)
                bool sipAlgPass = true;
                if (SelectedTests[7])
                {
                    sipAlgPass = await TimedCheckAsync(7, () => RunSipAlgTestAsync(token));
                }
                else
                {
                    Log("Test 8: Skipped by user selection.");
                    UpdateProgress("SIP ALG Detection", "Skipped", "Skipped by user");
                }
                if (token.IsCancellationRequested) return false;

                // Test 9: Advanced SIP Media (RTP) Quality Simulation
                bool rtpQualityPass = true;
                if (SelectedTests[8])
                {
                    rtpQualityPass = await TimedCheckAsync(8, () => RunRtpQualityTestAsync(token));
                }
                else
                {
                    Log("Test 9: Skipped by user selection.");
                    UpdateProgress("RTP Jitter/Loss Check", "Skipped", "Skipped by user");
                }
                if (token.IsCancellationRequested) return false;

                // Test 10: Inbound Signalling & Presence (WebSockets / SignalR)
                bool signalRPass = true;
                if (SelectedTests[9])
                {
                    signalRPass = await TimedCheckAsync(9, () => RunSignalRConnectivityTestAsync(token));
                }
                else
                {
                    Log("Test 10: Skipped by user selection.");
                    UpdateProgress("Inbound Signalling & Presence", "Skipped", "Skipped by user");
                }

                bool allPassed = dnsPass && httpPass && ntpPass && agilicoStunPass && googleStunPass && natHopsPass && natPortPass && sipAlgPass && rtpQualityPass && signalRPass;
                bool[] results = new bool[] { dnsPass, httpPass, ntpPass, agilicoStunPass, googleStunPass, natHopsPass, natPortPass, sipAlgPass, rtpQualityPass, signalRPass };

                var summary = BuildDiagnosticSummary(SelectedTests, results, checkDurationsMs, PublicIpAddress, LastDownloadMbps, LastUploadMbps);
                LastDiagnosticSummary = summary;
                int score = summary.Score;

                Log(allPassed ? "All network checks PASSED! Your firewall configuration is fully compliant with the Agilico Network Guidance." 
                             : "Some network checks FAILED or generated Warnings. Please review the recommendations.");
                Log($"Weighted Diagnostics Score: {score}/100 ({summary.Grade})");
                if (summary.Remediations.Count > 0)
                {
                    Log("Actionable Remediation Steps:");
                    foreach (var rem in summary.Remediations)
                    {
                        Log($"  * {rem}");
                    }
                }

                OnComplete?.Invoke(allPassed, score);
                return allPassed;
            }
            catch (OperationCanceledException)
            {
                Log("Diagnostics cancelled by user.");
                OnComplete?.Invoke(false, 0);
                return false;
            }
            catch (Exception ex)
            {
                Log($"Critical error during diagnostics: {ex.Message}", true);
                OnComplete?.Invoke(false, 0);
                return false;
            }
            finally
            {
                Interlocked.CompareExchange(ref _cts, null, localCts);
                localCts.Dispose();
            }
        }

        #region Diagnostic Test Handlers

        private async Task<bool> RunDnsTestsAsync(CancellationToken token)
        {
            if (CheckLocalConnectivityBeforeTest("DNS Domain & Resolution Check")) return false;
            UpdateProgress("DNS Domain & Resolution Check", "Running", "Resolving Agilico service domains...");
            Log("Test 1: Verifying DNS Resolution and Google DNS availability...");

            if (IsSimulationMode)
            {
                await Task.Delay(800, token);
                UpdateProgress("DNS Domain & Resolution Check", "Passed", "Pass - DNS resolving correctly");
                return true;
            }

            string[] domains = {
                DomainToCheck,
                "stun-gb-a.hp2k.co.uk",
                "stun-gb-b.hp2k.co.uk",
                "stun-eu-a.hp2k.co.uk",
                "stun-eu-b.hp2k.co.uk",
                "v3.presence.eu-beta.hp2k.co.uk",
                "v1.softsignalling.eu-j.hp2k.co.uk",
                "v1.rooms.eu-beta.hp2k.co.uk",
                "stun.l.google.com"
            };

            // Resolve all domains and Google DNS probes concurrently to cut DNS phase latency
            var domainTasks = domains.Select(async domain =>
            {
                try
                {
                    var ips = await Dns.GetHostAddressesAsync(domain, token).ConfigureAwait(false);
                    return (domain, ok: ips.Length > 0, ips: ips.Select(ip => ip.ToString()).ToArray(), err: ips.Length > 0 ? "" : "0 IP addresses returned");
                }
                catch (Exception ex)
                {
                    return (domain, ok: false, ips: Array.Empty<string>(), err: ex.Message);
                }
            }).ToArray();

            var dns1Task = QueryDnsServerAsync("8.8.8.8", DomainToCheck, token);
            var dns2Task = QueryDnsServerAsync("8.8.4.4", DomainToCheck, token);

            var domainResults = await Task.WhenAll(domainTasks).ConfigureAwait(false);
            bool dns1Ok = await dns1Task.ConfigureAwait(false);
            bool dns2Ok = await dns2Task.ConfigureAwait(false);

            int resolvedCount = 0;
            int criticalFailedCount = 0;
            var failedDomains = new List<string>();

            foreach (var r in domainResults)
            {
                if (r.ok)
                {
                    Log($"Success: Resolved '{r.domain}' to: {string.Join(", ", r.ips)}");
                    resolvedCount++;
                }
                else
                {
                    Log($"Error: Failed to resolve '{r.domain}' via default DNS: {r.err}", true);
                    failedDomains.Add(r.domain);
                    if (r.domain == DomainToCheck || r.domain.Contains("presence") || r.domain.Contains("signalling") || r.domain.Contains("rooms"))
                    {
                        criticalFailedCount++;
                    }
                }
            }

            if (criticalFailedCount == 0)
            {
                if (failedDomains.Count > 0)
                {
                    Log($"Test 1: PASSED WITH WARNINGS. Critical domains resolved, but backup/STUN domains failed: {string.Join(", ", failedDomains)}");
                    UpdateProgress("DNS Domain & Resolution Check", "Passed", $"Pass - Resolved {resolvedCount}/{domains.Length} domains");
                }
                else if (dns1Ok && dns2Ok)
                {
                    Log("Test 1: PASSED. All domains resolve correctly, and Google DNS servers are reachable.");
                    UpdateProgress("DNS Domain & Resolution Check", "Passed", "Pass - DNS & Google DNS Active");
                }
                else
                {
                    Log("Test 1: PASSED WITH WARNINGS. Domains resolve correctly via default local DNS, but direct outbound queries to Google DNS (8.8.8.8/8.8.4.4) failed (possible port 53 UDP egress block).");
                    UpdateProgress("DNS Domain & Resolution Check", "Passed", "Pass - DNS Active (Google DNS blocked)");
                }
                return true;
            }
            else
            {
                Log($"Test 1: FAILED. Critical service domains failed to resolve: {string.Join(", ", failedDomains)}. Google DNS 8.8.8.8: {(dns1Ok ? "OK" : "Failed")}, Google DNS 8.8.4.4: {(dns2Ok ? "OK" : "Failed")}", true);
                UpdateProgress("DNS Domain & Resolution Check", "Failed", $"Fail - {criticalFailedCount} critical domains failed");
                return false;
            }
        }

        private static bool PollWithCancellation(Socket socket, int timeoutMs, CancellationToken token)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (token.IsCancellationRequested) return false;
                int remainingMs = (int)Math.Min(100, timeoutMs - sw.ElapsedMilliseconds);
                if (remainingMs <= 0) break;
                if (socket.Poll(remainingMs * 1000, SelectMode.SelectRead))
                    return true;
            }
            return false;
        }

        private async Task<bool> QueryDnsServerAsync(string dnsServer, string hostname, CancellationToken token)
        {
            try
            {
                Log($"Querying Google DNS server {dnsServer} for domain '{hostname}'...");
                var serverIp = IPAddress.Parse(dnsServer);
                using var client = new UdpClient(0);
                client.Client.SendTimeout = 2000;
                client.Client.ReceiveTimeout = 2000;

                // Build a minimal standard DNS Query Packet (RFC 1035)
                var query = new List<byte>();
                // Header (12 bytes)
                byte[] txId = new byte[2];
                Random.Shared.NextBytes(txId);
                query.AddRange(txId); // Transaction ID
                query.AddRange(new byte[] { 0x01, 0x00 }); // Flags: Standard query, Recursion desired
                query.AddRange(new byte[] { 0x00, 0x01 }); // Questions: 1
                query.AddRange(new byte[] { 0x00, 0x00 }); // Answer RRs: 0
                query.AddRange(new byte[] { 0x00, 0x00 }); // Authority RRs: 0
                query.AddRange(new byte[] { 0x00, 0x00 }); // Additional RRs: 0

                // Question section: Domain name encoded as labels
                var parts = hostname.Split('.', StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in parts)
                {
                    query.Add((byte)part.Length);
                    query.AddRange(Encoding.ASCII.GetBytes(part));
                }
                query.Add(0x00); // End of name

                query.AddRange(new byte[] { 0x00, 0x01 }); // Type: A (IPv4 host address)
                query.AddRange(new byte[] { 0x00, 0x01 }); // Class: IN (Internet)

                var data = query.ToArray();
                var endpoint = new IPEndPoint(serverIp, 53);
                string localIp = GetLocalIpAddress();
                int localPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;

                // Record sent packet
                Pcap.RecordPacket(data, localIp, localPort, dnsServer, 53, true);

                bool responded = await Task.Run(() =>
                {
                    try
                    {
                        const int SIO_UDP_CONNRESET = -1744830452;
                        client.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                    }
                    catch { }

                    try
                    {
                        client.Client.SendTo(data, endpoint);
                        if (PollWithCancellation(client.Client, 2000, token))
                        {
                            byte[] recvBuffer = new byte[2048];
                            EndPoint senderEp = new IPEndPoint(IPAddress.Any, 0);
                            int bytesRead = client.Client.ReceiveFrom(recvBuffer, ref senderEp);

                            byte[] packetData = new byte[bytesRead];
                            Buffer.BlockCopy(recvBuffer, 0, packetData, 0, bytesRead);

                            Pcap.RecordPacket(packetData, dnsServer, 53, localIp, localPort, true);
                            if (packetData.Length > 12 && packetData[0] == txId[0] && packetData[1] == txId[1])
                            {
                                Log($"Google DNS {dnsServer} responded successfully to domain check.");
                                return true;
                            }
                        }
                    }
                    catch { }
                    return false;
                }, token);

                if (responded) return true;

                Log($"Google DNS {dnsServer} did not return a valid response.", true);
                return false;
            }
            catch (Exception ex) when (ex is OperationCanceledException || token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log($"Google DNS {dnsServer} query failed: {ex.Message}", true);
                return false;
            }
        }

        private async Task<bool> RunHttpHttpsTestsAsync(CancellationToken token)
        {
            if (CheckLocalConnectivityBeforeTest("HTTP/HTTPS Outbound Probes")) return false;
            UpdateProgress("HTTP/HTTPS Outbound Probes", "Running", "Testing web connection and TLS handshake...");
            Log("Test 2: Probing HTTP/HTTPS outbound connectivity & SSL/TLS handshake...");

            if (IsSimulationMode)
            {
                await Task.Delay(800, token);
                UpdateProgress("HTTP/HTTPS Outbound Probes", "Passed", "Pass - HTTP/HTTPS Verified (TLS Succeeded)");
                return true;
            }

            string httpUrl = $"http://{DomainToCheck}";
            string httpsUrl = $"https://{DomainToCheck}";

            Log($"Testing HTTP and HTTPS (TLS handshake) web requests to {DomainToCheck} in parallel...");
            var httpTask = TestHttpEndpointAsync(httpUrl, token);
            var httpsTask = TestHttpEndpointAsync(httpsUrl, token);
            await Task.WhenAll(httpTask, httpsTask).ConfigureAwait(false);
            var httpResult = httpTask.Result;
            var httpsResult = httpsTask.Result;

            Log($"HTTP to {DomainToCheck}: {(httpResult.ok ? "SUCCESS" : "FAILED")} ({httpResult.msg})");
            Log($"HTTPS to {DomainToCheck}: {(httpsResult.ok ? "SUCCESS" : "FAILED")} ({httpsResult.msg})");

            if (httpResult.ok && httpsResult.ok)
            {
                Log("Test 2: PASSED. Outbound HTTP/HTTPS web requests and SSL/TLS handshakes are verified.");
                UpdateProgress("HTTP/HTTPS Outbound Probes", "Passed", "Pass - HTTP/HTTPS Verified (TLS Succeeded)");
                return true;
            }
            else
            {
                string failed = "";
                if (!httpResult.ok) failed += $"HTTP (Error: {httpResult.msg}) ";
                if (!httpsResult.ok) failed += $"HTTPS (Error: {httpsResult.msg})";
                Log($"Test 2: FAILED. Web connection failures: {failed.Trim()}", true);
                UpdateProgress("HTTP/HTTPS Outbound Probes", "Failed", "Fail - SSL/TLS Handshake or Connection Blocked");
                return false;
            }
        }

        private static readonly HttpClient _sharedHttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

        private async Task<(bool ok, string msg)> TestHttpEndpointAsync(string url, CancellationToken token)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await _sharedHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                return (true, $"Success (Status: {(int)response.StatusCode} {response.ReasonPhrase})");
            }
            catch (Exception ex)
            {
                var inner = ex;
                while (inner.InnerException != null) inner = inner.InnerException;
                return (false, inner.Message);
            }
        }

        private async Task<bool> TestTcpPortAsync(string host, int port, CancellationToken token)
        {
            try
            {
                using var client = new TcpClient();
                var connectTask = client.ConnectAsync(host, port, token).AsTask();
                var delayTask = Task.Delay(3000, token);

                var completed = await Task.WhenAny(connectTask, delayTask);
                if (completed == connectTask)
                {
                    await connectTask;
                    return client.Connected;
                }
                else
                {
                    _ = connectTask.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                }
                return false;
            }
            catch (Exception ex) when (ex is OperationCanceledException || token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        private async Task<bool> RunNtpTestAsync(CancellationToken token)
        {
            if (CheckLocalConnectivityBeforeTest("NTP Subsystem (UDP 123)")) return false;
            UpdateProgress("NTP Subsystem (UDP 123)", "Running", "Querying NTP time server...");
            Log("Test 3: Checking UDP port 123 (NTP) outbound transmission...");

            if (IsSimulationMode)
            {
                await Task.Delay(800, token);
                UpdateProgress("NTP Subsystem (UDP 123)", "Passed", "Pass - UDP 123 Outbound Open");
                return true;
            }

            string[] ntpHosts = { "pool.ntp.org", "time.google.com", "time.windows.com" };
            bool ntpOk = false;
            DateTime? detectedTime = null;
            foreach (var ntpHost in ntpHosts)
            {
                Log($"Sending standard NTP synchronization request to {ntpHost}...");
                var ntpResult = await TestNtpAsync(ntpHost, token);
                if (ntpResult.success)
                {
                    ntpOk = true;
                    detectedTime = ntpResult.time;
                    Log($"Success: Received NTP response from {ntpHost}.");
                    break;
                }
                else
                {
                    Log($"NTP request to {ntpHost} timed out.");
                }
            }

            if (ntpOk)
            {
                Log($"Test 3: PASSED. Outbound UDP port 123 (NTP) is open and receiving replies.");
                if (detectedTime.HasValue)
                {
                    try
                    {
                        var ukZone = TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time");
                        var ukTime = TimeZoneInfo.ConvertTimeFromUtc(detectedTime.Value, ukZone);
                        Log($"NTP Server reported time: {ukTime.ToString("yyyy-MM-dd HH:mm:ss")} (UK Time)");
                        UpdateProgress("NTP Subsystem (UDP 123)", "Passed", $"Pass - Time: {ukTime.ToString("HH:mm:ss")}");
                    }
                    catch
                    {
                        // Fallback if timezone not found
                        Log($"NTP Server reported time: {detectedTime.Value.ToString("yyyy-MM-dd HH:mm:ss UTC")}");
                        UpdateProgress("NTP Subsystem (UDP 123)", "Passed", $"Pass - Time: {detectedTime.Value.ToString("HH:mm:ss UTC")}");
                    }
                }
                else
                {
                    UpdateProgress("NTP Subsystem (UDP 123)", "Passed", "Pass - UDP 123 Outbound Open");
                }
                return true;
            }
            else
            {
                Log("Test 3: FAILED. UDP port 123 queries to all NTP servers timed out. Ensure NTP outbound traffic is permitted.", true);
                UpdateProgress("NTP Subsystem (UDP 123)", "Failed", "Fail - UDP 123 Blocked / Timeout");
                return false;
            }
        }

        private async Task<(bool success, DateTime? time)> TestNtpAsync(string host, CancellationToken token)
        {
            try
            {
                var ntpData = new byte[48];
                ntpData[0] = 0x1B; // LeapIndicator = 0, Version = 3, Mode = 3 (Client)

                var addresses = await Dns.GetHostAddressesAsync(host, token);
                var ipv4Address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ipv4Address == null) return (false, null);
                var endPoint = new IPEndPoint(ipv4Address, 123);

                string localIp = GetLocalIpAddress();

                return await Task.Run<(bool success, DateTime? time)>(() =>
                {
                    using var client = new UdpClient(0);
                    try
                    {
                        const int SIO_UDP_CONNRESET = -1744830452;
                        client.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                    }
                    catch { }

                    int localPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;

                    // Record sent packet
                    Pcap.RecordPacket(ntpData, localIp, localPort, endPoint.Address.ToString(), 123, true);

                    try
                    {
                        client.Client.SendTo(ntpData, endPoint);
                        if (PollWithCancellation(client.Client, 2000, token))
                        {
                            byte[] recvBuffer = new byte[2048];
                            EndPoint senderEp = new IPEndPoint(IPAddress.Any, 0);
                            int bytesRead = client.Client.ReceiveFrom(recvBuffer, ref senderEp);

                            byte[] packetData = new byte[bytesRead];
                            Buffer.BlockCopy(recvBuffer, 0, packetData, 0, bytesRead);

                            Pcap.RecordPacket(packetData, endPoint.Address.ToString(), 123, localIp, localPort, true);
                            if (packetData.Length >= 48 && (packetData[0] & 0x07) == 4)
                            {
                                ulong intPart = (ulong)packetData[40] << 24 | (ulong)packetData[41] << 16 | (ulong)packetData[42] << 8 | (ulong)packetData[43];
                                ulong fractPart = (ulong)packetData[44] << 24 | (ulong)packetData[45] << 16 | (ulong)packetData[46] << 8 | (ulong)packetData[47];

                                var networkDateTime = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                                    .AddSeconds((double)intPart)
                                    .AddSeconds((double)fractPart / 0x100000000L);

                                return (true, networkDateTime);
                            }
                        }
                    }
                    catch { }
                    return (false, null);
                }, token);
            }
            catch (Exception ex) when (ex is OperationCanceledException || token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return (false, null);
            }
        }

        private Task<bool> RunAgilicoStunTestsAsync(CancellationToken token)
        {
            return RunStunSuiteAsync(
                AgilicoStunServers,
                progressName: "Agilico STUN Servers",
                runningDetail: "Querying primary and secondary STUN...",
                logHeader: "Test 4: Querying Agilico Cloud STUN Servers...",
                simPassedDetail: "Pass - All 4 Agilico STUN servers OK",
                informationalOnly: true,
                token: token);
        }

        private Task<bool> RunGoogleStunTestsAsync(CancellationToken token)
        {
            return RunStunSuiteAsync(
                GoogleStunServers,
                progressName: "Google STUN Servers",
                runningDetail: "Querying Google backup STUN...",
                logHeader: "Test 5: Querying Google STUN Servers...",
                simPassedDetail: "Pass - All 5 Google STUN servers OK",
                informationalOnly: false,
                token: token);
        }

        private async Task<bool> RunStunSuiteAsync(
            (string host, string ip)[] servers,
            string progressName,
            string runningDetail,
            string logHeader,
            string simPassedDetail,
            bool informationalOnly,
            CancellationToken token)
        {
            if (CheckLocalConnectivityBeforeTest(progressName)) return false;
            UpdateProgress(progressName, "Running", runningDetail);
            Log(logHeader);

            if (IsSimulationMode)
            {
                await Task.Delay(400, token);
                UpdateProgress(progressName, "Passed", simPassedDetail);
                return true;
            }

            // Query all STUN servers in parallel to avoid cumulative UDP timeout delays
            var tasks = servers.Select(async s =>
            {
                var res = await QueryStunServerAsync(s.host, 3478, token).ConfigureAwait(false);
                return (s.host, s.ip, res.success, res.publicIp, res.mappedPort);
            }).ToArray();

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            int successCount = 0;
            var failedServers = new List<string>();

            foreach (var r in results)
            {
                if (r.success)
                {
                    Log($"Success: {r.host} returned Public IP: {r.publicIp}, Mapped Port: {r.mappedPort}");
                    if (!string.IsNullOrEmpty(r.publicIp)) PublicIpAddress = r.publicIp;
                    successCount++;
                }
                else
                {
                    Log($"STUN server {r.host} ({r.ip}) failed to respond.");
                    failedServers.Add(r.host);
                }
            }

            if (informationalOnly)
            {
                if (successCount == servers.Length)
                {
                    Log($"Test 4: PASSED. All Agilico STUN servers responded successfully.");
                    UpdateProgress(progressName, "Passed", $"Pass - All {servers.Length} servers online");
                }
                else if (successCount > 0)
                {
                    Log($"Test 4: Successful: {successCount}/{servers.Length}. Failed: {string.Join(", ", failedServers)}");
                    UpdateProgress(progressName, "Passed", $"Pass - {successCount}/{servers.Length} online");
                }
                else
                {
                    Log("Test 4: INFO. All Agilico STUN servers failed to respond (expected due to server-side firewall). Egress is verified via Google Backup STUN.");
                    UpdateProgress(progressName, "Passed", "Informational - Agilico STUN unreachable (firewalled)");
                }
                return true;
            }

            if (successCount > 0)
            {
                Log($"Test 5: PASSED. Google STUN check passed. {successCount}/{servers.Length} servers responded.");
                UpdateProgress(progressName, "Passed", $"Pass - {successCount}/{servers.Length} online");
                return true;
            }

            Log("Test 5: FAILED. All Google STUN servers failed to respond. Outbound UDP port 3478 is likely blocked.", true);
            UpdateProgress(progressName, "Failed", "Fail - Google STUN query blocked");
            return false;
        }

        private async Task<bool> RunNatHopsTestAsync(CancellationToken token)
        {
            if (CheckLocalConnectivityBeforeTest("NAT Routing & Hops Check")) return false;
            UpdateProgress("NAT Routing & Hops Check", "Running", "Tracing route to default gateway...");
            Log("Test 6: Checking local addressing and counting NAT router hops...");

            string localIpStr = GetLocalIpAddress();
            Log($"Local IP Address: {localIpStr}");

            IPAddress localIp = IPAddress.Parse(localIpStr);
            bool isPrivate = IsPrivateIp(localIp);

            if (isPrivate)
            {
                Log("Local address is in a private subnet range (Pass).");
            }
            else
            {
                Log("Warning - Public IP detected directly on local interface. The client is bypass-NAT connected.");
            }

            if (IsSimulationMode)
            {
                await Task.Delay(1000, token);
                UpdateProgress("NAT Routing & Hops Check", "Passed", "Pass - Single NAT (1 private hop)");
                return true;
            }

            Log("Performing TTL-limited ICMP probes to detect private gateways/routers (Double NAT)...");
            int privateHops = await CountPrivateHopsAsync("8.8.8.8", 5, token);
            Log($"Intermediate private hops detected: {privateHops}");

            if (privateHops > 1)
            {
                Log($"Error: Double NAT detected ({privateHops} private network devices). This violates the Single NAT recommendation in the Agilico Network Guidance.", true);
                UpdateProgress("NAT Routing & Hops Check", "Failed", $"Fail - Double NAT ({privateHops} hops)");
                return false;
            }
            else if (privateHops == 0)
            {
                Log("Private hop traceroute did not return hops. This is common if ICMP is blocked by intermediate firewalls. Local private address confirmed NAT is active.");
                UpdateProgress("NAT Routing & Hops Check", "Passed", "Pass - NAT Active (ICMP Blocked)");
                return true;
            }
            else
            {
                Log("Pass - Single NAT configuration detected (1 hop).");
                UpdateProgress("NAT Routing & Hops Check", "Passed", "Pass - Single NAT (1 private hop)");
                return true;
            }
        }

        private static bool IsPrivateIp(IPAddress ip)
        {
            var bytes = ip.GetAddressBytes();
            if (bytes.Length != 4) return false;

            // 10.0.0.0/8
            if (bytes[0] == 10) return true;
            // 172.16.0.0/12
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            // 192.168.0.0/16
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            // 100.64.0.0/10 (CGNAT)
            if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) return true;

            return false;
        }

        private async Task<int> CountPrivateHopsAsync(string targetIp, int maxHops, CancellationToken token = default)
        {
            var seenPrivateIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            return await Task.Run(() =>
            {
                for (int ttl = 1; ttl <= maxHops; ttl++)
                {
                    if (token.IsCancellationRequested) break;
                    try
                    {
                        using var ping = new Ping();
                        var options = new PingOptions(ttl, true);
                        var reply = ping.Send(targetIp, 800, new byte[32], options);
                        if (reply != null && (reply.Status == IPStatus.TtlExpired || reply.Status == IPStatus.Success))
                        {
                            var addr = reply.Address;
                            if (addr != null)
                            {
                                if (IsPrivateIp(addr))
                                {
                                    seenPrivateIps.Add(addr.ToString());
                                }
                                else
                                {
                                    // Hit a public router
                                    break;
                                }
                            }
                        }
                    }
                    catch
                    {
                        // Ignore and try next hop
                    }
                }
                return seenPrivateIps.Count;
            });
        }

        private async Task<bool> RunNatPortRandomnessTestAsync(CancellationToken token)
        {
            if (CheckLocalConnectivityBeforeTest("NAT Port Randomization (RFC 6056)")) return false;
            UpdateProgress("NAT Port Randomization (RFC 6056)", "Running", "Checking port randomization...");
            Log("Test 7: Evaluating NAT port translation...");
            Log("Guideline: 'The public interface NAT port should be random and not be the same as the local NAT port (RFC 6056).' (Maintain NAT translation for >= 24h)");

            int localPort = LocalSipPort;
            int mappedPort = 0;
            bool success = false;

            if (IsSimulationMode)
            {
                await Task.Delay(800, token);
                mappedPort = localPort + 12345;
                Log($"[Simulation] Local Port: {localPort}, STUN Mapped Port: {mappedPort}");
                Log("Pass: The public interface NAT port is randomized per RFC 6056.");
                UpdateProgress("NAT Port Randomization (RFC 6056)", "Passed", $"Pass - Port randomized ({mappedPort})");
                return true;
            }

            UdpClient? testClient = null;
            try
            {
                testClient = new UdpClient(localPort);
                Log($"Local UDP port {localPort} is bound for testing.");
            }
            catch (SocketException)
            {
                Log($"Local UDP port {localPort} is in use. Auto-selecting an ephemeral port for testing...");
                try
                {
                    testClient = new UdpClient(0);
                    localPort = ((IPEndPoint)testClient.Client.LocalEndPoint!).Port;
                    Log($"Selected local UDP port {localPort} for testing.");
                }
                catch (Exception ex)
                {
                    Log($"Error: Failed to bind to local UDP port: {ex.Message}", true);
                    UpdateProgress("NAT Port Randomization (RFC 6056)", "Failed", "Fail - Local bind failed");
                    return false;
                }
            }

            try
            {
                try
                {
                    const int SIO_UDP_CONNRESET = -1744830452;
                    testClient.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                }
                catch { }

                // Contact STUN servers to check mapped port using the determined localPort and active testClient
                var servers = new[] { "stun-gb-a.hp2k.co.uk", "stun-gb-b.hp2k.co.uk", "stun.l.google.com" };
                foreach (var server in servers)
                {
                    if (token.IsCancellationRequested) return false;
                    var (ok, ip, mPort) = await QueryStunServerAsync(server, 3478, token, localPort, testClient);
                    if (ok)
                    {
                        mappedPort = mPort;
                        success = true;
                        break;
                    }
                }
            }
            finally
            {
                testClient?.Close();
            }

            if (!success)
            {
                Log("Error: Could not query STUN server to check port mapping.", true);
                UpdateProgress("NAT Port Randomization (RFC 6056)", "Failed", "Fail - STUN query failed");
                return false;
            }

            Log($"Local Source Port: {localPort}");
            Log($"Public Interface Port: {mappedPort}");

            if (mappedPort != localPort)
            {
                Log("Pass: The public interface NAT port is randomized and differs from the local UDP port (RFC 6056 compliant).");
                UpdateProgress("NAT Port Randomization (RFC 6056)", "Passed", $"Pass - Port randomized ({mappedPort})");
                return true;
            }
            else
            {
                Log("Note: The public interface NAT port is preserved (1:1 mapping). The updated Agilico Network Guidance recommends randomized public NAT ports (RFC 6056) with >= 24h translation lifetime.");
                UpdateProgress("NAT Port Randomization (RFC 6056)", "Passed", $"Pass - Direct mapped ({mappedPort})");
                return true;
            }
        }

        private async Task<bool> RunSipAlgTestAsync(CancellationToken token)
        {
            if (CheckLocalConnectivityBeforeTest("SIP ALG Detection")) return false;
            UpdateProgress("SIP ALG Detection", "Running", "Checking for SIP inspection engines...");
            Log("Test 8: Probing for SIP ALG / packet modification on UDP 5060...");

            if (IsSimulationMode)
            {
                await Task.Delay(1000, token);
                Log("[Simulation] Verification response matched. SIP ALG: Disabled.");
                UpdateProgress("SIP ALG Detection", "Passed", "Pass - SIP ALG Disabled");
                return true;
            }

            string[] servers = { "sip.linphone.org", "sip2sip.info" };
            bool responseReceived = false;
            bool sipAlgDetected = false;

            foreach (var server in servers)
            {
                if (token.IsCancellationRequested) return false;
                
                Log($"Testing SIP ALG against public server: {server}...");
                try
                {
                    var addresses = await Dns.GetHostAddressesAsync(server, token);
                    var ipv4Address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    if (ipv4Address == null) continue;
                    
                    var endpoint = new IPEndPoint(ipv4Address, 5060);
                    bool stepSuccess = await Task.Run(() =>
                    {
                        using var udpClient = new UdpClient(0);
                        try
                        {
                            const int SIO_UDP_CONNRESET = -1744830452;
                            udpClient.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                        }
                        catch { }

                        int localPort = ((IPEndPoint)udpClient.Client.LocalEndPoint!).Port;
                        string branch = "z9hG4bK" + Guid.NewGuid().ToString("N").Substring(0, 10);
                        string tag = Guid.NewGuid().ToString("N").Substring(0, 10);
                        string callId = Guid.NewGuid().ToString("N").Substring(0, 16) + "@hp2k.co.uk";
                        
                        // We use a generic internal IP to force the ALG to translate it if active
                        string fakeLocalIp = "192.168.1.100";
                        
                        string sipOptions = $"OPTIONS sip:{server} SIP/2.0\r\n" +
                            $"Via: SIP/2.0/UDP {fakeLocalIp}:{localPort};rport;branch={branch}\r\n" +
                            $"Max-Forwards: 70\r\n" +
                            $"To: <sip:ping@{server}>\r\n" +
                            $"From: <sip:ping@{fakeLocalIp}:{localPort}>;tag={tag}\r\n" +
                            $"Call-ID: {callId}\r\n" +
                            $"CSeq: 1 OPTIONS\r\n" +
                            $"Contact: <sip:ping@{fakeLocalIp}:{localPort}>\r\n" +
                            $"User-Agent: Agilico Network Diagnostic Tool\r\n" +
                            $"Content-Length: 0\r\n\r\n";
                            
                        byte[] bytes = Encoding.UTF8.GetBytes(sipOptions);
                        
                        // Record sent packet
                        string actualLocalIp = GetLocalIpAddress();
                        Pcap.RecordPacket(bytes, actualLocalIp, localPort, endpoint.Address.ToString(), endpoint.Port, true);
                        
                        Log($"Sending OPTIONS payload with dummy Via IP {fakeLocalIp}...");
                        udpClient.Client.SendTo(bytes, endpoint);
                        
                        if (PollWithCancellation(udpClient.Client, 2500, token))
                        {
                            byte[] recvBuf = new byte[2048];
                            EndPoint senderEp = new IPEndPoint(IPAddress.Any, 0);
                            int read = udpClient.Client.ReceiveFrom(recvBuf, ref senderEp);
                            
                            byte[] packetData = new byte[read];
                            Buffer.BlockCopy(recvBuf, 0, packetData, 0, read);

                            Pcap.RecordPacket(packetData, endpoint.Address.ToString(), endpoint.Port, actualLocalIp, localPort, true);
                            string respStr = Encoding.UTF8.GetString(packetData);
                            Log($"Received response from {server}. Analysing Via headers...");
                            
                            bool viaFound = false;
                            string[] lines = respStr.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                            
                            foreach (var line in lines)
                            {
                                if (line.StartsWith("Via:", StringComparison.OrdinalIgnoreCase))
                                {
                                    viaFound = true;
                                    Log($"Returned {line}");
                                    // If the router modified our hardcoded fake IP to its WAN IP, SIP ALG is doing deep inspection!
                                    if (!line.Contains(fakeLocalIp))
                                    {
                                        sipAlgDetected = true;
                                    }
                                }
                            }
                            
                            if (!viaFound)
                            {
                                Log("No Via header returned in response.");
                            }
                            return true;
                        }
                        else
                        {
                            Log($"Request to {server} timed out.");
                            return false;
                        }
                    }, token);

                    if (stepSuccess)
                    {
                        responseReceived = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    Log($"Failed for {server}: {ex.Message}");
                }
            }

            if (!responseReceived)
            {
                Log("Test 8: FAILED. No response received from any public SIP server. Outbound UDP 5060 may be blocked.", true);
                UpdateProgress("SIP ALG Detection", "Failed", "Fail - No SIP Response (UDP 5060 Blocked)");
                return false;
            }
            else if (sipAlgDetected)
            {
                Log("Violation: The returned Via header does NOT match the dummy internal IP sent.", true);
                Log("This strictly confirms that the router's SIP ALG has mangled the SIP packet payload.", true);
                UpdateProgress("SIP ALG Detection", "Failed", "Fail - SIP ALG Enabled (Header Mangled)");
                return false;
            }
            else
            {
                Log("Pass: Response matched dummy internal IP. SIP ALG is Disabled.");
                UpdateProgress("SIP ALG Detection", "Passed", "Pass - SIP ALG Disabled");
                return true;
            }
        }

        private async Task<(int sent, int received, double loss, double jitter, double avgRtt, bool pass)> RunSingleRtpPathCheckAsync(string pathName, string targetHost, int targetPort, string payloadType, CancellationToken token, int numPackets = 10, int packetDelayMs = 20)
        {
            var rtts = new List<double>();
            int packetsReceived = 0;

            try
            {
                var ipAddresses = await Dns.GetHostAddressesAsync(targetHost, token);
                var ipv4Address = ipAddresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ipv4Address == null)
                {
                    Log($"  [{pathName}] DNS resolution failed (no IPv4 address).", true);
                    return (numPackets, 0, 100.0, 0, 0, false);
                }

                var endpoint = new IPEndPoint(ipv4Address, targetPort);
                string localIp = GetLocalIpAddress();

                return await Task.Run(() =>
                {
                    using var client = new UdpClient(0);
                    try
                    {
                        // On Windows, ignore ICMP Port Unreachable (0x9800000C / SIO_UDP_CONNRESET) so Winsock does not throw 10054
                        const int SIO_UDP_CONNRESET = -1744830452;
                        client.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                    }
                    catch { }

                    int localPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;

                    for (int i = 0; i < numPackets; i++)
                    {
                        if (token.IsCancellationRequested) return (numPackets, 0, 100.0, 0, 0, false);

                        byte[] payload;
                        byte[] transactionId = new byte[12];
                        string callId = string.Empty;

                        if (payloadType == "SIP")
                        {
                            string branch = "z9hG4bK" + Guid.NewGuid().ToString("N").Substring(0, 10);
                            string tag = Guid.NewGuid().ToString("N").Substring(0, 10);
                            callId = Guid.NewGuid().ToString("N").Substring(0, 16) + "@hp2k.co.uk";
                            
                            string sipOptions =
                                $"OPTIONS sip:{targetHost} SIP/2.0\r\n" +
                                $"Via: SIP/2.0/UDP {localIp}:{localPort};rport;branch={branch}\r\n" +
                                $"Max-Forwards: 70\r\n" +
                                $"To: <sip:checker@{targetHost}>\r\n" +
                                $"From: <sip:checker@{localIp}:{localPort}>;tag={tag}\r\n" +
                                $"Call-ID: {callId}\r\n" +
                                $"CSeq: {i + 1} OPTIONS\r\n" +
                                $"Contact: <sip:checker@{localIp}:{localPort}>\r\n" +
                                $"User-Agent: Agilico Network Diagnostic Tool\r\n" +
                                $"Content-Length: 0\r\n\r\n";
                            payload = Encoding.UTF8.GetBytes(sipOptions);
                        }
                        else // STUN
                        {
                            Random.Shared.NextBytes(transactionId);
                            payload = BuildStunRequest(transactionId, false, false);
                        }

                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        Pcap.RecordPacket(payload, localIp, localPort, endpoint.Address.ToString(), endpoint.Port, true);
                        try
                        {
                            client.Client.SendTo(payload, endpoint);
                        }
                        catch
                        {
                            // Send failed, continue to next packet
                            continue;
                        }

                        try
                        {
                            // Use cancellable Socket.Poll (300ms timeout) to avoid Task cancellation exceptions while remaining responsive to Stop
                            if (PollWithCancellation(client.Client, 300, token))
                            {
                                byte[] recvBuffer = new byte[2048];
                                EndPoint senderEp = new IPEndPoint(IPAddress.Any, 0);
                                int bytesRead = client.Client.ReceiveFrom(recvBuffer, ref senderEp);
                                watch.Stop();

                                byte[] packetData = new byte[bytesRead];
                                Buffer.BlockCopy(recvBuffer, 0, packetData, 0, bytesRead);

                                Pcap.RecordPacket(packetData, endpoint.Address.ToString(), endpoint.Port, localIp, localPort, true);
                                
                                bool valid = false;
                                if (payloadType == "SIP")
                                {
                                    string sipResp = Encoding.UTF8.GetString(packetData);
                                    valid = sipResp.Contains(callId, StringComparison.OrdinalIgnoreCase);
                                }
                                else
                                {
                                    valid = ValidateStunResponse(packetData, transactionId);
                                }

                                if (valid)
                                {
                                    packetsReceived++;
                                    rtts.Add(watch.Elapsed.TotalMilliseconds);
                                }
                            }
                        }
                        catch { /* Timeout or packet drop */ }

                        // Fast-fail if destination is completely unresponsive after 3 attempts
                        if (i >= 2 && packetsReceived == 0)
                        {
                            break;
                        }

                        if (packetDelayMs > 0 && !token.IsCancellationRequested)
                        {
                            token.WaitHandle.WaitOne(packetDelayMs);
                        }
                    }

                    int totalSent = (packetsReceived == 0 && numPackets > 3) ? 3 : numPackets;
                    int packetsLost = totalSent - packetsReceived;
                    double lossPercent = totalSent > 0 ? ((double)packetsLost / totalSent * 100.0) : 100.0;
                    double avgRtt = 0;
                    double jitter = 0;

                    if (packetsReceived > 0)
                    {
                        double sumRtt = 0;
                        foreach (var r in rtts) sumRtt += r;
                        avgRtt = sumRtt / rtts.Count;

                        if (rtts.Count > 1)
                        {
                            double sumJitter = 0;
                            for (int i = 1; i < rtts.Count; i++)
                            {
                                sumJitter += Math.Abs(rtts[i] - rtts[i - 1]);
                            }
                            jitter = sumJitter / (rtts.Count - 1);
                        }
                    }

                    Log($"  [{pathName}] Sent: {totalSent}, Recv: {packetsReceived}, Loss: {lossPercent:0.0}%, Jitter: {jitter:0.0}ms, RTT: {avgRtt:0.0}ms");
                    
                    bool pass = (lossPercent <= 10.0) && (jitter <= 35.0) && (packetsReceived > 0);
                    return (totalSent, packetsReceived, lossPercent, jitter, avgRtt, pass);
                }, token);
            }
            catch (Exception ex)
            {
                Log($"  [{pathName}] Failed with error: {ex.Message}", true);
                return (numPackets, 0, 100.0, 0, 0, false);
            }
        }

        private async Task<bool> RunRtpQualityTestAsync(CancellationToken token)
        {
            if (CheckLocalConnectivityBeforeTest("RTP Jitter/Loss Check")) return false;
            UpdateProgress("RTP Jitter/Loss Check", "Running", "Simulating G.711 media paths...");
            Log("Test 9: Advanced SIP Media (RTP) Quality Simulation...");
            Log("Running test streams to verify standard SIP ports, Agilico STUN, and Google WebRTC STUN (high port 19302)...");

            if (IsSimulationMode)
            {
                await Task.Delay(1500, token);
                double mos = VoipTools.CalculateMosScore(20, 5, 0); // 4.4
                Log($"[Simulation] Packet Loss: 0%, Jitter: 5ms, Est. MOS: {mos}");
                UpdateProgress("RTP Jitter/Loss Check", "Passed", $"Pass - Excellent Quality (0% loss, 5ms jitter, Est. MOS: {mos} - Excellent)");
                return true;
            }

            // Path A: SIP ALG (UDP 5060)
            var pathA = await RunSingleRtpPathCheckAsync("Path A (SIP Port 5060)", SipAlgServer, SipAlgPort, "SIP", token);
            if (token.IsCancellationRequested) return false;

            // Path B: Agilico STUN (UDP 3478)
            var pathB = await RunSingleRtpPathCheckAsync("Path B (Agilico STUN 3478)", "stun-gb-a.hp2k.co.uk", 3478, "STUN", token);
            if (token.IsCancellationRequested) return false;

            // Path C: Google STUN High Port (UDP 19302)
            var pathC = await RunSingleRtpPathCheckAsync("Path C (Google STUN 19302)", "stun.l.google.com", 19302, "STUN", token);
            
            bool anyPrimaryPassed = pathC.pass || pathA.pass;
            
            // Calculate quality metrics from active responsive paths
            double activeLoss = 0;
            double activeJitter = 0;
            double activeRtt = 0;

            if (pathC.received > 0 && pathA.received > 0)
            {
                activeLoss = (pathA.loss + pathC.loss) / 2.0;
                activeJitter = Math.Max(pathA.jitter, pathC.jitter);
                activeRtt = (pathA.avgRtt + pathC.avgRtt) / 2.0;
            }
            else if (pathC.received > 0)
            {
                activeLoss = pathC.loss;
                activeJitter = pathC.jitter;
                activeRtt = pathC.avgRtt;
            }
            else if (pathA.received > 0)
            {
                activeLoss = pathA.loss;
                activeJitter = pathA.jitter;
                activeRtt = pathA.avgRtt;
            }
            else
            {
                activeLoss = 100.0;
                activeJitter = 0;
                activeRtt = 0;
            }

            double mosScore = anyPrimaryPassed ? VoipTools.CalculateMosScore(activeRtt, activeJitter, activeLoss) : 1.0;
            string mosRating = "Excellent";
            if (mosScore < 2.0) mosRating = "Very Poor";
            else if (mosScore < 3.0) mosRating = "Poor";
            else if (mosScore < 3.6) mosRating = "Fair";
            else if (mosScore < 4.0) mosRating = "Good";

            Log("RTP Quality Summary:");
            Log($"  Path A (SIP 5060): Loss={pathA.loss:0.0}%, Jitter={pathA.jitter:0.0}ms, RTT={pathA.avgRtt:0.0}ms - {(pathA.pass ? "PASS" : "FAIL")}");
            Log($"  Path B (Agilico STUN): Loss={pathB.loss:0.0}%, Jitter={pathB.jitter:0.0}ms, RTT={pathB.avgRtt:0.0}ms - {(pathB.pass ? "PASS" : "FAIL")} (Informational only)");
            Log($"  Path C (Google STUN 19302): Loss={pathC.loss:0.0}%, Jitter={pathC.jitter:0.0}ms, RTT={pathC.avgRtt:0.0}ms - {(pathC.pass ? "PASS" : "FAIL")}");
            Log($"  Estimated Call Quality: MOS {mosScore:F2} ({mosRating})");

            if (anyPrimaryPassed)
            {
                Log($"Pass: Media stream UDP checks verified. Estimated Call Quality: MOS {mosScore:F2} ({mosRating})");
                UpdateProgress("RTP Jitter/Loss Check", "Passed", $"Pass - Media paths OK (Est. MOS: {mosScore:F2} - {mosRating})");
                return true;
            }
            else
            {
                Log($"Violation: Media stream checks failed: UDP packets were dropped or timed out on both media paths.", true);
                string detailMsg = $"Fail - Media path issues (Est. MOS: {mosScore:F2} - {mosRating})";
                UpdateProgress("RTP Jitter/Loss Check", "Failed", detailMsg);
                return false;
            }
        }


        #endregion

        #region STUN Protocol Helpers

        private async Task<(bool success, string? publicIp, int mappedPort)> QueryStunServerAsync(string server, int port, CancellationToken token, int queryPort = 0, UdpClient? existingClient = null)
        {
            UdpClient? client = existingClient;
            bool disposeClient = (existingClient == null);
            try
            {
                if (client == null)
                {
                    client = new UdpClient(queryPort);
                    try
                    {
                        const int SIO_UDP_CONNRESET = -1744830452;
                        client.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                    }
                    catch { }
                }

                var ipAddresses = await Dns.GetHostAddressesAsync(server, token);
                var ipv4Address = ipAddresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (ipv4Address == null) return (false, null, 0);

                var endPoint = new IPEndPoint(ipv4Address, port);
                byte[] transactionId = new byte[12];
                Random.Shared.NextBytes(transactionId);
                byte[] stunRequest = BuildStunRequest(transactionId, changeIp: false, changePort: false);

                string localIp = GetLocalIpAddress();
                int localPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;

                // Record sent packet
                Pcap.RecordPacket(stunRequest, localIp, localPort, endPoint.Address.ToString(), port, true);

                return await Task.Run<(bool success, string? publicIp, int mappedPort)>(() =>
                {
                    try
                    {
                        client.Client.SendTo(stunRequest, endPoint);

                        // Use cancellable Socket.Poll (1500ms timeout)
                        if (PollWithCancellation(client.Client, 1500, token))
                        {
                            byte[] recvBuffer = new byte[2048];
                            EndPoint senderEp = new IPEndPoint(IPAddress.Any, 0);
                            int bytesRead = client.Client.ReceiveFrom(recvBuffer, ref senderEp);

                            byte[] packetData = new byte[bytesRead];
                            Buffer.BlockCopy(recvBuffer, 0, packetData, 0, bytesRead);

                            Pcap.RecordPacket(packetData, endPoint.Address.ToString(), port, localIp, localPort, true);
                            if (ValidateStunResponse(packetData, transactionId))
                            {
                                var (ip, mPort) = ParseStunResponse(packetData);
                                if (ip != null)
                                {
                                    return (true, ip.ToString(), mPort);
                                }
                            }
                        }
                    }
                    catch { }
                    return (false, null, 0);
                }, token);
            }
            catch (Exception ex) when (ex is OperationCanceledException || token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return (false, null, 0);
            }
            finally
            {
                if (disposeClient)
                {
                    client?.Close();
                }
            }
        }

        private byte[] BuildStunRequest(byte[] transactionId, bool changeIp, bool changePort)
        {
            int attrLength = (changeIp || changePort) ? 8 : 0;
            byte[] packet = new byte[20 + attrLength];

            packet[0] = 0x00;
            packet[1] = 0x01; // Binding Request
            packet[2] = (byte)((attrLength >> 8) & 0xFF);
            packet[3] = (byte)(attrLength & 0xFF);

            // Magic Cookie (RFC 5389)
            packet[4] = 0x21;
            packet[5] = 0x12;
            packet[6] = 0xA4;
            packet[7] = 0x42;
            Buffer.BlockCopy(transactionId, 0, packet, 8, 12);

            if (attrLength > 0)
            {
                // CHANGE-REQUEST attribute
                packet[20] = 0x00;
                packet[21] = 0x03;
                packet[22] = 0x00;
                packet[23] = 0x04;

                uint value = 0;
                if (changeIp) value |= 4;
                if (changePort) value |= 2;

                packet[24] = 0x00;
                packet[25] = 0x00;
                packet[26] = 0x00;
                packet[27] = (byte)value;
            }

            return packet;
        }

        private bool ValidateStunResponse(byte[] response, byte[] originalTransactionId)
        {
            if (response.Length < 20) return false;

            int msgType = (response[0] << 8) | response[1];
            if (msgType != 0x0101 && msgType != 0x0111) return false; // Binding Success or Error

            for (int i = 0; i < 12; i++)
            {
                if (response[8 + i] != originalTransactionId[i])
                    return false;
            }

            return true;
        }

        private async Task<(bool ok, string msg)> TestSingleSignalRHubAsync(string hubName, string baseUrl, CancellationToken token)
        {
            string url = baseUrl;

            if (!string.IsNullOrEmpty(ClientToken))
            {
                string sep = baseUrl.Contains('?') ? "&" : "?";
                url += $"{sep}clientToken={Uri.EscapeDataString(ClientToken)}&clientUserId={ClientUserId}";
                Log($"[{hubName}] Attempting connection with registry credentials (token masked)...");
            }
            else
            {
                Log($"[{hubName}] Attempting connection without credentials...");
            }

            HubConnection? connection = null;
            try
            {
                connection = new HubConnectionBuilder()
                    .WithUrl(url, options =>
                    {
                        options.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets;
                    })
                    .Build();

                var connectTask = connection.StartAsync(token);
                var timeoutTask = Task.Delay(5000, token);

                if (await Task.WhenAny(connectTask, timeoutTask) == connectTask)
                {
                    await connectTask; // Throws if failed
                    if (connection.State == HubConnectionState.Connected)
                    {
                        Log($"[{hubName}] Handshake succeeded. Verifying connection stability...");
                        Log($"[DPI Checker] [{hubName}] Starting 2.5-second WebSocket stability monitor to detect DPI/firewall connection termination.");
                        
                        bool connectionDropped = false;
                        for (int i = 1; i <= 25; i++)
                        {
                            if (token.IsCancellationRequested) break;
                            await Task.Delay(100, token);
                            
                            if (i % 5 == 0)
                            {
                                Log($"[DPI Checker] [{hubName}] Connection remains active. ({(i * 100)}ms monitored)");
                            }

                            if (connection.State != HubConnectionState.Connected)
                            {
                                connectionDropped = true;
                                break;
                            }
                        }

                        if (connectionDropped)
                        {
                            Log($"[DPI Checker] [{hubName}] Connection DROPPED after handshake. This is typical of Deep Packet Inspection (DPI) firewalls blocking WebSocket traffic.", true);
                            return (false, "Connection dropped after handshake (possible DPI blocking)");
                        }
                        else
                        {
                            Log($"[DPI Checker] [{hubName}] Persistent WebSocket connection is STABLE after 2.5s monitor.");
                            return (true, "Stable connection established");
                        }
                    }
                    else
                    {
                        return (false, $"Handshake completed but state is {connection.State}");
                    }
                }
                else
                {
                    _ = connectTask.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    return (false, "Connection timed out after 5 seconds");
                }
            }
            catch (Exception ex)
            {
                if (ex.Message.Contains("404"))
                {
                    Log($"[{hubName}] Server returned 404 Not Found. This proves the client's network successfully routed the WebSocket request to the server.");
                    return (true, "Network OK (Server returned 404)");
                }
                if (ex.Message.Contains("401") || ex.Message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
                {
                    Log($"[{hubName}] Server returned 401 Unauthorized. This proves the client's network successfully routed the WebSocket request to the server.");
                    return (true, "Network OK (Server returned 401)");
                }
                string sanitizedMsg = ex.Message;
                if (!string.IsNullOrEmpty(ClientToken))
                {
                    sanitizedMsg = sanitizedMsg.Replace(ClientToken, "[REDACTED]", StringComparison.Ordinal)
                        .Replace(Uri.EscapeDataString(ClientToken), "[REDACTED]", StringComparison.OrdinalIgnoreCase);
                }
                return (false, Logger.Redact(sanitizedMsg));
            }
            finally
            {
                if (connection != null)
                {
                    try { await connection.StopAsync(CancellationToken.None); } catch { }
                    try { await connection.DisposeAsync(); } catch { }
                }
            }
        }

        private async Task<bool> RunSignalRConnectivityTestAsync(CancellationToken token)
        {
            if (CheckLocalConnectivityBeforeTest("Inbound Signalling & Presence")) return false;
            UpdateProgress("Inbound Signalling & Presence", "Running", "Verifying hub WebSocket connections...");
            Log("Test 10: Verifying persistent inbound connections (WebSockets / SignalR)...");
            Log("Checking Signalling, Presence, and Rooms hubs with 2.5-second stability monitoring...");
 
            if (IsSimulationMode)
            {
                await Task.Delay(1000, token);
                UpdateProgress("Inbound Signalling & Presence", "Passed", "WebSocket connection succeeded");
                Log("[Simulation] persistent WebSocket connection is stable.");
                return true;
            }

            var signallingTask = TestSingleSignalRHubAsync("Signalling Hub", SignallingUrl, token);
            var presenceTask = TestSingleSignalRHubAsync("Presence Hub", PresenceUrl, token);
            var roomsTask = TestSingleSignalRHubAsync("Rooms Hub", RoomsUrl, token);
            await Task.WhenAll(signallingTask, presenceTask, roomsTask).ConfigureAwait(false);

            var signallingResult = signallingTask.Result;
            var presenceResult = presenceTask.Result;
            var roomsResult = roomsTask.Result;

            bool allPassed = signallingResult.ok && presenceResult.ok && roomsResult.ok;

            Log("SignalR/WebSocket Connection Summary:");
            Log($"  Signalling Hub ({SignallingUrl}): {(signallingResult.ok ? "PASSED" : "FAILED - " + signallingResult.msg)}");
            Log($"  Presence Hub ({PresenceUrl}): {(presenceResult.ok ? "PASSED" : "FAILED - " + presenceResult.msg)}");
            Log($"  Rooms Hub ({RoomsUrl}): {(roomsResult.ok ? "PASSED" : "FAILED - " + roomsResult.msg)}");

            if (allPassed)
            {
                UpdateProgress("Inbound Signalling & Presence", "Passed", "WebSocket connection succeeded");
                Log("Test 10: PASSED. All persistent inbound WebSocket connections are permitted and stable.");
                return true;
            }
            else
            {
                string failedHubs = "";
                if (!signallingResult.ok) failedHubs += "Signalling; ";
                if (!presenceResult.ok) failedHubs += "Presence; ";
                if (!roomsResult.ok) failedHubs += "Rooms; ";

                UpdateProgress("Inbound Signalling & Presence", "Failed", $"Fail - {failedHubs.TrimEnd(';', ' ')} blocked/dropped");
                Log($"Test 10: FAILED. Persistent inbound WebSocket connections are failing: {failedHubs.TrimEnd(';', ' ')}", true);
                return false;
            }
        }

        internal static DiagnosticSummary BuildDiagnosticSummary(
            bool[] selectedTests,
            bool[] results,
            long[] durationsMs,
            string publicIpAddress = "-",
            double downloadMbps = 0,
            double uploadMbps = 0)
        {
            var definitions = new (string name, int weight, string remediation)[]
            {
                ("DNS Domain & Resolution Check", 15, "Verify local DNS servers and permit outbound UDP/TCP port 53 to 8.8.8.8 / 8.8.4.4."),
                ("HTTP/HTTPS Outbound Probes", 15, "Permit outbound TCP 80/443 to *.hp2k.co.uk and bypass TLS/SSL inspection for Agilico endpoints."),
                ("NTP Subsystem (UDP 123)", 5, "Permit outbound UDP port 123 for NTP time synchronization."),
                ("Agilico STUN Servers", 0, "Informational: Agilico STUN servers may be firewalled; verify Google STUN fallback."),
                ("Google STUN Servers", 10, "Permit outbound UDP port 3478 for STUN/ICE media traversal."),
                ("NAT Routing & Hops Check", 10, "Double NAT detected or excessive private hops; place router in bridge/modem mode or enable 1:1 NAT."),
                ("NAT Port Randomization (RFC 6056)", 10, "Configure firewall for full-cone/port-preserving NAT without aggressive symmetric port randomization."),
                ("SIP ALG Detection", 15, "Disable SIP ALG / SIP Transformations on the edge router or firewall."),
                ("RTP Jitter/Loss Check", 15, "Enable QoS DSCP EF (46) for RTP voice traffic and inspect WAN/Wi-Fi packet loss."),
                ("Inbound Signalling & Presence", 5, "Allow persistent WebSocket (WSS/HTTPS 443) connections to Signalling, Presence, and Rooms hubs.")
            };

            int totalPossible = 0;
            int totalEarned = 0;
            bool allPassed = true;
            var checks = new List<DiagnosticCheckResult>(10);
            var remediations = new List<string>();

            for (int i = 0; i < 10; i++)
            {
                bool executed = selectedTests != null && i < selectedTests.Length && selectedTests[i];
                bool passed = results != null && i < results.Length && results[i];
                long dur = durationsMs != null && i < durationsMs.Length ? durationsMs[i] : 0;
                var def = definitions[i];

                if (executed)
                {
                    totalPossible += def.weight;
                    if (passed)
                    {
                        totalEarned += def.weight;
                    }
                    else
                    {
                        allPassed = false;
                        if (def.weight > 0)
                        {
                            remediations.Add($"[{def.name}] {def.remediation}");
                        }
                    }
                }

                checks.Add(new DiagnosticCheckResult
                {
                    Name = def.name,
                    Executed = executed,
                    Passed = passed,
                    Weight = def.weight,
                    DurationMs = dur,
                    Remediation = !passed && executed ? def.remediation : string.Empty
                });
            }

            int score = totalPossible > 0 ? (int)Math.Round((double)totalEarned / totalPossible * 100) : 100;
            string grade = score switch
            {
                >= 90 => "Excellent",
                >= 75 => "Good",
                >= 50 => "Fair",
                _ => "Poor"
            };

            return new DiagnosticSummary
            {
                Score = score,
                AllPassed = allPassed,
                Grade = grade,
                PublicIpAddress = string.IsNullOrWhiteSpace(publicIpAddress) ? "-" : publicIpAddress,
                DownloadMbps = downloadMbps,
                UploadMbps = uploadMbps,
                Checks = checks,
                Remediations = remediations
            };
        }

        internal (IPAddress? ip, int port) ParseStunResponse(byte[] response)
        {
            if (response == null || response.Length < 20) return (null, 0);
            int messageLength = (response[2] << 8) | response[3];
            int index = 20;

            IPAddress? mappedIp = null;
            int mappedPort = 0;
            bool hasXorMapped = false;

            while (index < 20 + messageLength && index + 4 <= response.Length)
            {
                int attrType = (response[index] << 8) | response[index + 1];
                int attrLen = (response[index + 2] << 8) | response[index + 3];
                int valIndex = index + 4;

                if (valIndex + attrLen > response.Length)
                    break;

                if (attrType == 0x0001 && !hasXorMapped) // MAPPED-ADDRESS (only use if XOR-MAPPED-ADDRESS was not already parsed)
                {
                    if (attrLen >= 8 && response[valIndex + 1] == 0x01) // IPv4
                    {
                        mappedPort = (response[valIndex + 2] << 8) | response[valIndex + 3];
                        byte[] ipBytes = new byte[4];
                        Buffer.BlockCopy(response, valIndex + 4, ipBytes, 0, 4);
                        mappedIp = new IPAddress(ipBytes);
                    }
                }
                else if (attrType == 0x0020 || attrType == 0x8020) // XOR-MAPPED-ADDRESS (takes precedence per RFC 5389)
                {
                    if (attrLen >= 8 && response[valIndex + 1] == 0x01)
                    {
                        int xorPort = (response[valIndex + 2] << 8) | response[valIndex + 3];
                        mappedPort = xorPort ^ 0x2112; // XOR with magic cookie bytes

                        byte[] ipBytes = new byte[4];
                        ipBytes[0] = (byte)(response[valIndex + 4] ^ 0x21);
                        ipBytes[1] = (byte)(response[valIndex + 5] ^ 0x12);
                        ipBytes[2] = (byte)(response[valIndex + 6] ^ 0xA4);
                        ipBytes[3] = (byte)(response[valIndex + 7] ^ 0x42);
                        mappedIp = new IPAddress(ipBytes);
                        hasXorMapped = true;
                    }
                }

                int padding = (4 - (attrLen % 4)) % 4;
                index += 4 + attrLen + padding;
            }

            return (mappedIp, mappedPort);
        }

        public void TriggerFirewallPrompt()
        {
            try
            {
                // Brief bind to local SIP port to trigger Windows Defender Firewall prompt
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Bind(new IPEndPoint(IPAddress.Any, LocalSipPort));
            }
            catch
            {
                try
                {
                    using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    socket.Bind(new IPEndPoint(IPAddress.Any, 0));
                }
                catch
                {
                    // Ignore
                }
            }
        }

        #endregion
    }
}
