using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace agilicomsptoolkit
{
    public class PingResult
    {
        public DateTime Timestamp { get; set; }
        public string Target { get; set; } = string.Empty;
        public long? LatencyMs { get; set; } // null means timeout/loss
        public IPStatus Status { get; set; }

        public string LatencyDisplay => LatencyMs.HasValue ? $"{LatencyMs.Value} ms" : "Timeout";
    }

    public class PingStats
    {
        public long Current { get; set; }
        public long Min { get; set; }
        public long Max { get; set; }
        public double Average { get; set; }
        public double LossPercentage { get; set; }
        public double Jitter { get; set; }
        public double P95LatencyMs { get; set; }
        public double P99LatencyMs { get; set; }
    }

    public class PingTracker
    {
        private volatile CancellationTokenSource? _cts;
        private readonly Queue<PingResult> _allResults = new Queue<PingResult>();
        private readonly Queue<PingResult> _recentResults = new Queue<PingResult>();
        private const int MaxAllCount = 10000;
        private const int MaxRecentCount = 60;
        private readonly object _lock = new object();

        // Running statistics to avoid O(N) calculations per ping
        private long _minLatency = long.MaxValue;
        private long _maxLatency = long.MinValue;
        private double _sumLatencies = 0;
        private int _successfulPingsCount = 0;
        private int _totalPings = 0;
        private int _failedPings = 0;
        private double _sumJitterDiff = 0;
        private long? _lastSuccessfulLatency = null;

        public event Action<PingResult, PingStats>? OnPingResult;

        public bool IsRunning => _cts != null;
        public string CurrentTarget { get; private set; } = string.Empty;
        public int CurrentIntervalMs { get; private set; } = 1000;

        public void Start(string target, int intervalMs)
        {
            Stop(); // Stop any existing tracker (outside lock to avoid deadlock)

            lock (_lock)
            {
                _cts = new CancellationTokenSource();
                CurrentTarget = target;
                CurrentIntervalMs = intervalMs;
                _allResults.Clear();
                _recentResults.Clear();

                // Reset running stats
                _minLatency = long.MaxValue;
                _maxLatency = long.MinValue;
                _sumLatencies = 0;
                _successfulPingsCount = 0;
                _totalPings = 0;
                _failedPings = 0;
                _sumJitterDiff = 0;
                _lastSuccessfulLatency = null;

                var token = _cts.Token;
                var localCts = _cts;
                Task.Run(async () =>
                {
                    try
                    {
                        await RunPingLoopAsync(target, intervalMs, token);
                    }
                    finally
                    {
                        localCts.Dispose();
                    }
                });
            }
        }

        public void Stop()
        {
            CancellationTokenSource? oldCts;
            lock (_lock)
            {
                oldCts = _cts;
                _cts = null;
            }
            if (oldCts != null)
            {
                try
                {
                    oldCts.Cancel();
                }
                catch (ObjectDisposedException) { }
            }
        }

        public List<PingResult> GetRecentResults()
        {
            lock (_lock)
            {
                return new List<PingResult>(_recentResults);
            }
        }

        public List<PingResult> GetAllResults()
        {
            lock (_lock)
            {
                return new List<PingResult>(_allResults);
            }
        }

        public PingStats GetCurrentStats()
        {
            lock (_lock)
            {
                return CalculateStats();
            }
        }

        private async Task RunPingLoopAsync(string target, int intervalMs, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    PingResult result;

                    try
                    {
                        using var ping = new Ping();
                        // Ping target with timeout capped to the interval or 2000ms max
                        var timeout = Math.Min(intervalMs, 2000);
                        var reply = await ping.SendPingAsync(target, timeout);
                        result = new PingResult
                        {
                            Timestamp = DateTime.Now,
                            Target = target,
                            LatencyMs = reply.Status == IPStatus.Success ? reply.RoundtripTime : null,
                            Status = reply.Status
                        };
                    }
                    catch (Exception)
                    {
                        result = new PingResult
                        {
                            Timestamp = DateTime.Now,
                            Target = target,
                            LatencyMs = null,
                            Status = IPStatus.Unknown
                        };
                    }

                    if (token.IsCancellationRequested) break;

                    PingStats stats;
                    lock (_lock)
                    {
                        _allResults.Enqueue(result);
                        if (_allResults.Count > MaxAllCount)
                        {
                            _allResults.Dequeue();
                        }
                        _recentResults.Enqueue(result);
                        if (_recentResults.Count > MaxRecentCount)
                        {
                            _recentResults.Dequeue();
                        }

                        // Update running statistics
                        _totalPings++;
                        if (result.LatencyMs.HasValue)
                        {
                            long val = result.LatencyMs.Value;
                            _successfulPingsCount++;
                            _sumLatencies += val;

                            if (val < _minLatency) _minLatency = val;
                            if (val > _maxLatency) _maxLatency = val;

                            if (_lastSuccessfulLatency.HasValue)
                            {
                                _sumJitterDiff += Math.Abs(val - _lastSuccessfulLatency.Value);
                            }
                            _lastSuccessfulLatency = val;
                        }
                        else
                        {
                            _failedPings++;
                        }

                        stats = CalculateStats();
                    }

                    if (!token.IsCancellationRequested)
                    {
                        OnPingResult?.Invoke(result, stats);
                    }

                    // Calculate delay using monotonic stopwatch to avoid clock-jump issues
                    var elapsed = sw.Elapsed.TotalMilliseconds;
                    var delay = intervalMs - elapsed;
                    if (delay > 0)
                    {
                        await Task.Delay((int)delay, token);
                    }
                    else
                    {
                        // If ping took longer than interval, pause briefly to prevent CPU hogging
                        await Task.Delay(50, token);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }

        public double GetLatencyPercentile(double percentile)
        {
            if (percentile <= 0 || percentile > 100)
                throw new ArgumentOutOfRangeException(nameof(percentile), "Percentile must be in (0, 100].");

            List<long> latencies;
            lock (_lock)
            {
                latencies = _recentResults
                    .Where(r => r.LatencyMs.HasValue)
                    .Select(r => r.LatencyMs!.Value)
                    .OrderBy(v => v)
                    .ToList();
            }

            return CalculatePercentileFromSorted(latencies, percentile);
        }

        internal static double CalculatePercentileFromSorted(IReadOnlyList<long> sortedLatencies, double percentile)
        {
            if (sortedLatencies.Count == 0) return 0;
            if (sortedLatencies.Count == 1) return sortedLatencies[0];

            double rank = (percentile / 100.0) * (sortedLatencies.Count - 1);
            int lower = (int)Math.Floor(rank);
            int upper = (int)Math.Ceiling(rank);
            if (lower == upper) return sortedLatencies[lower];

            double weight = rank - lower;
            return Math.Round(sortedLatencies[lower] + weight * (sortedLatencies[upper] - sortedLatencies[lower]), 2);
        }

        private PingStats CalculateStats()
        {
            var stats = new PingStats();
            if (_totalPings == 0) return stats;

            stats.LossPercentage = (double)_failedPings / _totalPings * 100.0;

            if (_successfulPingsCount > 0)
            {
                stats.Current = _lastSuccessfulLatency ?? 0;
                stats.Min = _minLatency;
                stats.Max = _maxLatency;
                stats.Average = _sumLatencies / _successfulPingsCount;

                if (_successfulPingsCount > 1)
                {
                    stats.Jitter = _sumJitterDiff / (_successfulPingsCount - 1);
                }
                else
                {
                    stats.Jitter = 0;
                }

                var recentLatencies = _recentResults
                    .Where(r => r.LatencyMs.HasValue)
                    .Select(r => r.LatencyMs!.Value)
                    .OrderBy(v => v)
                    .ToList();
                stats.P95LatencyMs = CalculatePercentileFromSorted(recentLatencies, 95);
                stats.P99LatencyMs = CalculatePercentileFromSorted(recentLatencies, 99);
            }
            else
            {
                stats.Current = 0;
                stats.Min = 0;
                stats.Max = 0;
                stats.Average = 0;
                stats.Jitter = 0;
                stats.P95LatencyMs = 0;
                stats.P99LatencyMs = 0;
            }

            return stats;
        }

        public void ExportLog(string filePath)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Timestamp,Target,LatencyMs,Status");
            lock (_lock)
            {
                foreach (var r in _allResults)
                {
                    var latencyStr = r.LatencyMs.HasValue ? r.LatencyMs.Value.ToString() : "TIMEOUT";
                    sb.AppendLine($"{r.Timestamp:yyyy-MM-dd HH:mm:ss},{CsvEscape(r.Target)},{latencyStr},{r.Status}");
                }
            }
            File.WriteAllText(filePath, sb.ToString());
        }

        internal static string CsvEscape(string field)
        {
            if (string.IsNullOrEmpty(field)) return field;
            // Neutralize spreadsheet formula injection characters (=, +, -, @, tab, CR)
            string safe = (field[0] == '=' || field[0] == '+' || field[0] == '-' || field[0] == '@' || field[0] == '\t' || field[0] == '\r')
                ? "'" + field
                : field;
            if (safe.Contains(',') || safe.Contains('"') || safe.Contains('\n') || safe.Contains('\r'))
            {
                return "\"" + safe.Replace("\"", "\"\"") + "\"";
            }
            return safe;
        }
    }
}
