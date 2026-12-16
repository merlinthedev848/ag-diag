using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace agilicomsptoolkit
{
    public class SrvRecord
    {
        public ushort Priority { get; set; }
        public ushort Weight { get; set; }
        public ushort Port { get; set; }
        public string Target { get; set; } = string.Empty;
    }

    public class PortProbeResult
    {
        public int Port { get; set; }
        public string Protocol { get; set; } = string.Empty;
        public string ServiceName { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Status { get; set; } = "Closed"; // Open, Blocked, Unresponsive
        public double? RttMs { get; set; }
        public string? PortRangeDisplay { get; set; }

        public string PortDisplay => !string.IsNullOrWhiteSpace(PortRangeDisplay) ? $"{Protocol} {PortRangeDisplay}" : $"{Protocol} {Port}";
        public string RttDisplay => RttMs.HasValue ? $"{RttMs.Value:F1} ms" : "-";
    }

    public class VoipReadinessAssessment
    {
        public double MosScore { get; set; }
        public double RFactor { get; set; }
        public string QualityGrade { get; set; } = string.Empty;
        public string PrimaryBottleneck { get; set; } = "None";
        public string Recommendation { get; set; } = string.Empty;
        public bool IsVoiceReady { get; set; }
    }

    public static class VoipTools
    {
        #region MOS Estimator Helper

        public static double CalculateMosScore(double latencyMs, double jitterMs, double lossPercentage)
        {
            return AssessVoipReadiness(latencyMs, jitterMs, lossPercentage).MosScore;
        }

        public static VoipReadinessAssessment AssessVoipReadiness(double latencyMs, double jitterMs, double lossPercentage)
        {
            double safeLatency = Math.Max(0.0, latencyMs);
            double safeJitter = Math.Max(0.0, jitterMs);
            double safeLoss = Math.Clamp(lossPercentage, 0.0, 100.0);

            // Effective Latency (d)
            double d = safeLatency + (2.0 * safeJitter) + 10.0;

            // Delay Impairment (Id)
            double id = d < 160.0
                ? d / 40.0
                : (d / 40.0) + ((d - 160.0) / 10.0);

            // Packet Loss Impairment (Ie)
            double ie = 95.0 * (safeLoss / (safeLoss + 10.0));

            // R-value calculation (starts at 93.2 for standard G.711 codec)
            double r = Math.Max(0.0, 93.2 - id - ie);

            // Convert R-value to MOS (1.0 to 4.4 range)
            double mos;
            if (r <= 0.0)
            {
                mos = 1.0;
            }
            else if (r >= 100.0)
            {
                mos = 4.4;
            }
            else
            {
                mos = 1.0 + (0.035 * r) + (r * (r - 60.0) * (100.0 - r) * 0.000007);
                mos = Math.Clamp(mos, 1.0, 4.4);
            }

            mos = Math.Round(mos, 2);

            string grade = mos switch
            {
                >= 4.1 => "Excellent (Toll Quality)",
                >= 3.6 => "Good",
                >= 3.1 => "Fair (Noticeable Degradation)",
                >= 2.5 => "Poor (Call Quality Issues)",
                _ => "Critical (Unusable for Voice)"
            };

            string bottleneck = "None";
            string recommendation = "Network metrics are well within VoIP quality thresholds.";
            if (safeLoss >= 1.0 && ie >= id)
            {
                bottleneck = "Packet Loss";
                recommendation = "Investigate WAN/Wi-Fi packet drops, check duplex mismatches, and enable QoS DSCP EF (46) for RTP media.";
            }
            else if (safeJitter >= 20.0)
            {
                bottleneck = "Jitter";
                recommendation = "High jitter detected. Prioritize voice traffic with QoS/WMM and avoid congested links or VPN tunnels.";
            }
            else if (safeLatency >= 150.0)
            {
                bottleneck = "Latency";
                recommendation = "High round-trip latency detected. Route voice traffic directly to regional SIP/media PoPs without hairpinning.";
            }

            return new VoipReadinessAssessment
            {
                MosScore = mos,
                RFactor = Math.Round(r, 1),
                QualityGrade = grade,
                PrimaryBottleneck = bottleneck,
                Recommendation = recommendation,
                IsVoiceReady = mos >= 3.6
            };
        }

        #endregion

        #region DNS SRV Resolver

        public static async Task<List<SrvRecord>> ResolveSrvAsync(string service, string domain, string dnsServer = "8.8.8.8", CancellationToken token = default)
        {
            var records = new List<SrvRecord>();
            try
            {
                ushort txId = (ushort)Random.Shared.Next(1, 65535);
                byte[] query = BuildSrvQuery(service, domain, txId);
                
                var ipAddress = IPAddress.Parse(dnsServer);
                var endpoint = new IPEndPoint(ipAddress, 53);

                return await Task.Run(() =>
                {
                    using var client = new UdpClient(0);
                    try
                    {
                        const int SIO_UDP_CONNRESET = -1744830452;
                        client.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                    }
                    catch { }

                    try
                    {
                        client.Client.SendTo(query, endpoint);
                        if (PollWithCancellation(client.Client, 2500, token))
                        {
                            byte[] recvBuf = new byte[2048];
                            EndPoint senderEp = new IPEndPoint(IPAddress.Any, 0);
                            int read = client.Client.ReceiveFrom(recvBuf, ref senderEp);
                            if (read > 12)
                            {
                                ushort respTxId = (ushort)((recvBuf[0] << 8) | recvBuf[1]);
                                if (respTxId == txId)
                                {
                                    byte[] respData = new byte[read];
                                    Buffer.BlockCopy(recvBuf, 0, respData, 0, read);
                                    return ParseSrvResponse(respData);
                                }
                            }
                        }
                    }
                    catch { }
                    return records;
                }, token);
            }
            catch { }

            return records;
        }

        public static byte[] BuildSrvQuery(string service, string domain, ushort transactionId)
        {
            var packet = new List<byte>();

            // DNS Header (12 bytes)
            packet.Add((byte)(transactionId >> 8));
            packet.Add((byte)(transactionId & 0xFF));
            packet.Add(0x01); packet.Add(0x00); // Standard Query, Recursion Desired
            packet.Add(0x00); packet.Add(0x01); // Questions: 1
            packet.Add(0x00); packet.Add(0x00); // Answer RRs: 0
            packet.Add(0x00); packet.Add(0x00); // Authority RRs: 0
            packet.Add(0x00); packet.Add(0x00); // Additional RRs: 0

            // Question domain name labels
            string fullName = $"{service.Trim().TrimEnd('.')}.{domain.Trim().TrimStart('.').TrimEnd('.')}";
            string[] labels = fullName.Split('.', StringSplitOptions.RemoveEmptyEntries);
            foreach (var label in labels)
            {
                byte[] labelBytes = Encoding.UTF8.GetBytes(label);
                packet.Add((byte)labelBytes.Length);
                packet.AddRange(labelBytes);
            }
            packet.Add(0x00); // End of name

            // Type: SRV (33 = 0x0021)
            packet.Add(0x00); packet.Add(0x21);
            // Class: IN (1 = 0x0001)
            packet.Add(0x00); packet.Add(0x01);

            return packet.ToArray();
        }

        public static List<SrvRecord> ParseSrvResponse(byte[] response)
        {
            var records = new List<SrvRecord>();
            if (response.Length < 12) return records;

            ushort questions = (ushort)((response[4] << 8) | response[5]);
            ushort answers = (ushort)((response[6] << 8) | response[7]);

            int offset = 12;

            // Skip questions block
            for (int i = 0; i < questions; i++)
            {
                if (offset >= response.Length) return records;
                SkipName(response, ref offset);
                if (offset + 4 > response.Length) return records;
                offset += 4; // Skip QTYPE and QCLASS
            }

            // Parse answer resource records
            for (int i = 0; i < answers; i++)
            {
                SkipName(response, ref offset); // Owner Name
                if (offset + 10 > response.Length) break;

                ushort type = (ushort)((response[offset] << 8) | response[offset + 1]);
                offset += 8; // Skip Type (2B), Class (2B), TTL (4B)

                ushort rdLen = (ushort)((response[offset] << 8) | response[offset + 1]);
                offset += 2;

                int rdOffset = offset;
                if (rdOffset + rdLen > response.Length) break;

                if (type == 0x0021 && rdLen >= 6) // SRV Type (min 6 bytes: priority, weight, port)
                {
                    ushort priority = (ushort)((response[rdOffset] << 8) | response[rdOffset + 1]);
                    ushort weight = (ushort)((response[rdOffset + 2] << 8) | response[rdOffset + 3]);
                    ushort port = (ushort)((response[rdOffset + 4] << 8) | response[rdOffset + 5]);

                    int targetOffset = rdOffset + 6;
                    string target = ParseName(response, ref targetOffset);

                    records.Add(new SrvRecord
                    {
                        Priority = priority,
                        Weight = weight,
                        Port = port,
                        Target = target
                    });
                }

                offset += rdLen;
            }

            return records;
        }

        private static void SkipName(byte[] response, ref int offset)
        {
            while (offset < response.Length)
            {
                byte len = response[offset];
                if (len == 0)
                {
                    offset++;
                    break;
                }
                if ((len & 0xC0) == 0xC0)
                {
                    offset += 2;
                    break;
                }
                offset += 1 + len;
            }
        }

        private static string ParseName(byte[] response, ref int offset)
        {
            var parts = new List<string>();
            int current = offset;
            bool jumped = false;
            int savedOffset = -1;
            int jumpCount = 0;

            while (current < response.Length)
            {
                byte len = response[current];
                if (len == 0)
                {
                    current++;
                    break;
                }

                if ((len & 0xC0) == 0xC0)
                {
                    if (current + 1 >= response.Length) break;
                    int pointer = ((len & 0x3F) << 8) | response[current + 1];
                    if (!jumped)
                    {
                        savedOffset = current + 2;
                        jumped = true;
                    }
                    current = pointer;
                    
                    jumpCount++;
                    if (jumpCount > 20) break; // Prevent compression loops
                }
                else
                {
                    current++;
                    if (current + len > response.Length) break;
                    parts.Add(Encoding.UTF8.GetString(response, current, len));
                    current += len;
                }
            }

            offset = jumped ? savedOffset : current;
            return string.Join(".", parts);
        }

        #endregion

        #region Outbound Firewall Port Prober

        public static async Task<PortProbeResult> ProbeDnsResolutionAsync(string target, string serviceName, CancellationToken token)
        {
            var result = new PortProbeResult
            {
                Port = 0,
                Protocol = "DNS",
                PortRangeDisplay = "Resolve",
                ServiceName = serviceName,
                Target = target,
                Status = "Blocked"
            };

            var sw = Stopwatch.StartNew();
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(target, token);
                sw.Stop();
                result.Status = addresses.Length > 0 ? "Open" : "Blocked";
                result.RttMs = sw.Elapsed.TotalMilliseconds;
            }
            catch
            {
                result.Status = "Blocked";
            }

            return result;
        }

        public static async Task<PortProbeResult> ProbeTcpPortAsync(string target, int port, string serviceName, CancellationToken token)
        {
            var result = new PortProbeResult
            {
                Port = port,
                Protocol = "TCP",
                ServiceName = serviceName,
                Target = target,
                Status = "Closed",
                RttMs = null
            };

            var sw = Stopwatch.StartNew();
            try
            {
                using var client = new TcpClient();
                var connectTask = client.ConnectAsync(target, port, token).AsTask();
                var delayTask = Task.Delay(1500, token); // 1.5 second timeout

                var completed = await Task.WhenAny(connectTask, delayTask);
                if (completed == connectTask)
                {
                    await connectTask; // throws if failed
                    sw.Stop();
                    result.Status = "Open";
                    result.RttMs = sw.Elapsed.TotalMilliseconds;
                }
                else
                {
                    _ = connectTask.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    result.Status = "Blocked"; // Timeout
                }
            }
            catch (SocketException ex)
            {
                if (ex.SocketErrorCode == SocketError.ConnectionRefused)
                {
                    result.Status = "Closed"; // Connection refused, but outbound path is open
                }
                else
                {
                    result.Status = "Blocked";
                }
            }
            catch
            {
                result.Status = "Blocked";
            }

            return result;
        }

        private static bool PollWithCancellation(Socket socket, int timeoutMs, CancellationToken token)
        {
            var sw = Stopwatch.StartNew();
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

        public static async Task<PortProbeResult> ProbeUdpPortAsync(string target, int port, string serviceName, CancellationToken token, bool treatTimeoutAsOpen = false)
        {
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(target, token);
                var targetIp = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
                if (targetIp == null)
                {
                    return new PortProbeResult
                    {
                        Port = port,
                        Protocol = "UDP",
                        ServiceName = serviceName,
                        Target = target,
                        Status = "Blocked",
                        RttMs = null
                    };
                }

                return await ProbeUdpPortResolvedAsync(target, targetIp, port, serviceName, token, treatTimeoutAsOpen);
            }
            catch
            {
                return new PortProbeResult
                {
                    Port = port,
                    Protocol = "UDP",
                    ServiceName = serviceName,
                    Target = target,
                    Status = "Blocked",
                    RttMs = null
                };
            }
        }

        private static async Task<PortProbeResult> ProbeUdpPortResolvedAsync(string target, IPAddress targetIp, int port, string serviceName, CancellationToken token, bool treatTimeoutAsOpen = false)
        {
            var result = new PortProbeResult
            {
                Port = port,
                Protocol = "UDP",
                ServiceName = serviceName,
                Target = target,
                Status = "Unresponsive", // Default for UDP
                RttMs = null
            };

            var sw = Stopwatch.StartNew();
            try
            {
                var endpoint = new IPEndPoint(targetIp, port);

                byte[] payload;
                if (port == 3478) // STUN
                {
                    byte[] txId = new byte[12];
                    Random.Shared.NextBytes(txId);
                    payload = BuildStunRequest(txId);
                }
                else if (port == 5060 || port == 5061) // SIP
                {
                    payload = BuildSipOptionsRequest(target, port);
                }
                else
                {
                    // Generic payload
                    payload = new byte[] { 0x0D, 0x0A, 0x0D, 0x0A };
                }

                await Task.Run(() =>
                {
                    using var client = new UdpClient(targetIp.AddressFamily);
                    client.Client.Bind(new IPEndPoint(targetIp.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
                    try
                    {
                        const int SIO_UDP_CONNRESET = -1744830452;
                        client.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
                    }
                    catch { }

                    try
                    {
                        client.Client.SendTo(payload, endpoint);
                        if (PollWithCancellation(client.Client, 1500, token))
                        {
                            byte[] recvBuf = new byte[2048];
                            EndPoint senderEp = new IPEndPoint(targetIp.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                            int read = client.Client.ReceiveFrom(recvBuf, ref senderEp);
                            sw.Stop();

                            if (port == 3478)
                            {
                                if (read >= 20 && (recvBuf[0] << 8 | recvBuf[1]) == 0x0101)
                                {
                                    result.Status = "Open";
                                }
                            }
                            else if (port == 5060 || port == 5061)
                            {
                                string respStr = Encoding.UTF8.GetString(recvBuf, 0, read);
                                if (respStr.Contains("SIP/2.0"))
                                {
                                    result.Status = "Open";
                                }
                            }
                            else
                            {
                                result.Status = "Open";
                            }

                            result.RttMs = sw.Elapsed.TotalMilliseconds;
                        }
                        else
                        {
                            result.Status = treatTimeoutAsOpen ? "Open" : "Unresponsive";
                        }
                    }
                    catch (SocketException ex)
                    {
                        if (ex.SocketErrorCode == SocketError.ConnectionReset || ex.SocketErrorCode == SocketError.ConnectionRefused)
                        {
                            result.Status = "Open"; 
                        }
                        else
                        {
                            result.Status = "Blocked";
                        }
                    }
                    catch
                    {
                        result.Status = "Blocked";
                    }
                }, token);
            }
            catch
            {
                result.Status = "Blocked";
            }

            return result;
        }

        public static async Task<PortProbeResult> ProbeUdpPortRangeAsync(
            string target,
            int startPort,
            int endPort,
            int step,
            string serviceName,
            CancellationToken token,
            int maxConcurrency = 32)
        {
            var result = new PortProbeResult
            {
                Port = startPort,
                Protocol = "UDP",
                PortRangeDisplay = $"{startPort}-{endPort}",
                ServiceName = serviceName,
                Target = target,
                Status = "Blocked"
            };

            if (startPort <= 0 || endPort > 65535 || startPort > endPort || step <= 0)
            {
                return result;
            }

            try
            {
                var addresses = await Dns.GetHostAddressesAsync(target, token);
                var targetIp = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
                if (targetIp == null)
                {
                    return result;
                }

                var ports = new List<int>();
                for (int port = startPort; port <= endPort; port += step)
                {
                    ports.Add(port);
                }

                int openOrSent = 0;
                int blocked = 0;
                double totalMs = 0;
                object totalsLock = new();
                using var throttler = new SemaphoreSlim(maxConcurrency);

                var tasks = ports.Select(async port =>
                {
                    await throttler.WaitAsync(token);
                    try
                    {
                        var probe = await ProbeUdpPortResolvedAsync(target, targetIp, port, $"{serviceName} {port}", token, treatTimeoutAsOpen: true);
                        if (probe.Status == "Blocked")
                        {
                            Interlocked.Increment(ref blocked);
                        }
                        else
                        {
                            Interlocked.Increment(ref openOrSent);
                        }

                        if (probe.RttMs.HasValue)
                        {
                            lock (totalsLock)
                            {
                                totalMs += probe.RttMs.Value;
                            }
                        }
                    }
                    finally
                    {
                        throttler.Release();
                    }
                });

                await Task.WhenAll(tasks);

                result.Status = blocked == 0 ? "Open" : openOrSent > 0 ? "Unresponsive" : "Blocked";
                result.ServiceName = blocked == 0
                    ? $"{serviceName} ({ports.Count} even ports sent)"
                    : $"{serviceName} ({openOrSent}/{ports.Count} sent, {blocked} blocked)";
                result.RttMs = openOrSent > 0 && totalMs > 0 ? totalMs / openOrSent : null;
            }
            catch
            {
                result.Status = "Blocked";
            }

            return result;
        }

        public static byte[] BuildStunRequest(byte[] transactionId)
        {
            byte[] packet = new byte[20];
            packet[0] = 0x00;
            packet[1] = 0x01; // Binding Request
            packet[2] = 0x00;
            packet[3] = 0x00; // Length
            // Magic Cookie
            packet[4] = 0x21; packet[5] = 0x12; packet[6] = 0xA4; packet[7] = 0x42;
            Buffer.BlockCopy(transactionId, 0, packet, 8, 12);
            return packet;
        }

        public static byte[] BuildSipOptionsRequest(string host, int port)
        {
            string branch = "z9hG4bK" + Guid.NewGuid().ToString("N").Substring(0, 10);
            string tag = Guid.NewGuid().ToString("N").Substring(0, 10);
            string callId = Guid.NewGuid().ToString("N").Substring(0, 16) + "@agilico.co.uk";
            
            // Dummy local address info
            string localIp = "127.0.0.1";
            int localPort = 5060;

            string sipRegister =
                $"OPTIONS sip:{host} SIP/2.0\r\n" +
                $"Via: SIP/2.0/UDP {localIp}:{localPort};rport;branch={branch}\r\n" +
                $"Max-Forwards: 70\r\n" +
                $"To: <sip:checker@{host}>\r\n" +
                $"From: <sip:checker@{localIp}:{localPort}>;tag={tag}\r\n" +
                $"Call-ID: {callId}\r\n" +
                $"CSeq: 1 OPTIONS\r\n" +
                $"Contact: <sip:checker@{localIp}:{localPort}>\r\n" +
                $"User-Agent: Agilico MSP Toolkit\r\n" +
                $"Content-Length: 0\r\n\r\n";

            return Encoding.UTF8.GetBytes(sipRegister);
        }

        #endregion
    }
}
