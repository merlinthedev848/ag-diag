using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace agilicomsptoolkit
{
    public class NetworkAdapterInfo
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
    }

    public partial class NicOptimizerDialog : Window
    {
        public ObservableCollection<NetworkAdapterInfo> Adapters { get; set; } = new ObservableCollection<NetworkAdapterInfo>();

        public NicOptimizerDialog()
        {
            InitializeComponent();
            DataContext = this;
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            await LoadAdaptersAsync();
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
                DragMove();
        }

        private async Task LoadAdaptersAsync()
        {
            Adapters.Clear();
            try
            {
                // Only get physical adapters (Virtual=False) that are up or disconnected
                string jsonCommand = "Get-NetAdapter -Physical | Select-Object Name, InterfaceDescription, Status | ConvertTo-Json -Compress";
                
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                        Arguments = $"-NoProfile -Command \"{jsonCommand}\"",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }
                };
                
                process.Start();
                var stdoutTask = process.StandardOutput.ReadToEndAsync();
                var errorTask = process.StandardError.ReadToEndAsync();
                using var timeoutCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await process.WaitForExitAsync(timeoutCts.Token); }
                catch (OperationCanceledException)
                {
                    try { if (!process.HasExited) process.Kill(true); } catch { }
                    throw new TimeoutException("Adapter query timed out after 30 seconds.");
                }
                string output = await stdoutTask;
                _ = await errorTask;

                if (!string.IsNullOrWhiteSpace(output) && (output.TrimStart().StartsWith("[") || output.TrimStart().StartsWith("{")))
                {
                    using var doc = JsonDocument.Parse(output);
                    
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var element in doc.RootElement.EnumerateArray())
                        {
                            Adapters.Add(new NetworkAdapterInfo 
                            { 
                                Name = element.TryGetProperty("Name", out var nProp) ? (nProp.GetString() ?? "Unknown") : "Unknown", 
                                Description = element.TryGetProperty("InterfaceDescription", out var dProp) ? (dProp.GetString() ?? "") : "", 
                                Status = element.TryGetProperty("Status", out var sProp) ? (sProp.GetString() ?? "") : "" 
                            });
                        }
                    }
                    else if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        // Single item returned
                        Adapters.Add(new NetworkAdapterInfo 
                        { 
                            Name = doc.RootElement.TryGetProperty("Name", out var nProp) ? (nProp.GetString() ?? "Unknown") : "Unknown", 
                            Description = doc.RootElement.TryGetProperty("InterfaceDescription", out var dProp) ? (dProp.GetString() ?? "") : "", 
                            Status = doc.RootElement.TryGetProperty("Status", out var sProp) ? (sProp.GetString() ?? "") : "" 
                        });
                    }

                    GridAdapters.ItemsSource = Adapters;
                    TxtStatus.Text = $"{Adapters.Count} physical adapters found.";
                }
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Failed to load adapters: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void BtnOptimize_Click(object sender, RoutedEventArgs e)
        {
            var result = ModernMessageBox.Show(
                "WARNING: Optimizing network adapters will briefly reset your network connection.\n\nDo you want to proceed and optimize all physical adapters?", 
                "Confirm NIC Optimization", 
                MessageBoxButton.YesNo, 
                MessageBoxImage.Warning);
                
            if (result == MessageBoxResult.Yes)
            {
                BtnOptimize.IsEnabled = false;
                TxtStatus.Text = "Applying optimizations...";
                
                try
                {
                    string[] commands = new[]
                    {
                        // Hardware Offloads & Scaling (targeting physical adapters only)
                        "Get-NetAdapter -Physical | Enable-NetAdapterRss -ErrorAction SilentlyContinue",
                        "Get-NetAdapter -Physical | Disable-NetAdapterLso -ErrorAction SilentlyContinue",
                        "Get-NetAdapter -Physical | Disable-NetAdapterRsc -ErrorAction SilentlyContinue", // RSC can cause latency for VoIP
                        
                        // TCP/IP Stack Tuning
                        "& \"$env:SystemRoot\\System32\\netsh.exe\" int tcp set global autotuninglevel=normal",
                        "& \"$env:SystemRoot\\System32\\netsh.exe\" int tcp set heuristics disabled",
                        "& \"$env:SystemRoot\\System32\\netsh.exe\" int tcp set global ecncapability=disabled", // ECN can sometimes cause packet drops on unsupportive routers
                        "& \"$env:SystemRoot\\System32\\netsh.exe\" int tcp set global rss=enabled",
                        "& \"$env:SystemRoot\\System32\\netsh.exe\" int tcp set global timestamps=disabled",
                        "& \"$env:SystemRoot\\System32\\netsh.exe\" int tcp set global nonsackrttresiliency=disabled",
                        
                        // Windows Multimedia Network Throttling (Optimizes for VoIP and gaming/speed)
                        "Set-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Multimedia\\SystemProfile' -Name 'NetworkThrottlingIndex' -Value 0xFFFFFFFF -ErrorAction SilentlyContinue",
                        "Set-ItemProperty -Path 'HKLM:\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Multimedia\\SystemProfile' -Name 'SystemResponsiveness' -Value 0 -ErrorAction SilentlyContinue"
                    };

                    string script = string.Join(" ; ", commands);
                    
                    using var process = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                            Arguments = $"-NoProfile -Command \"{script}\"",
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        }
                    };
                    process.Start();
                    var stdoutTask = process.StandardOutput.ReadToEndAsync();
                    var errorTask = process.StandardError.ReadToEndAsync();
                    using var timeoutCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(120));
                    try { await process.WaitForExitAsync(timeoutCts.Token); }
                    catch (OperationCanceledException)
                    {
                        try { if (!process.HasExited) process.Kill(true); } catch { }
                        throw new TimeoutException("NIC optimization timed out after 120 seconds.");
                    }
                    string errOutput = await errorTask;
                    _ = await stdoutTask;

                    if (!string.IsNullOrWhiteSpace(errOutput) && errOutput.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
                    {
                        ModernMessageBox.Show("Administrator privileges are required to apply network optimizations.", "Access Denied", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    ModernMessageBox.Show("Network adapters have been optimized for maximum Speed, Stability, and VoIP Performance.\n\nChanges applied:\n- RSS Enabled, LSO/RSC Disabled (Physical NICs)\n- TCP Auto-Tuning and Heuristics Optimized\n- Windows Network Throttling Disabled", "Optimization Complete", MessageBoxButton.OK, MessageBoxImage.Information);
                    TxtStatus.Text = "Maximum connectivity optimizations applied.";
                    
                    if (Owner is MainWindow mainWindow) 
                    {
                        mainWindow.LogAuditAction("Executed advanced NIC Optimizer routine on physical network adapters.");
                    }
                }
                catch (Exception ex)
                {
                    ModernMessageBox.Show($"Failed to apply optimizations: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally
                {
                    BtnOptimize.IsEnabled = true;
                }
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
