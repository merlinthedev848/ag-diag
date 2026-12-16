# ag-diag

## What it is
Agilico MSP Toolkit (ag-diag) is a Windows desktop diagnostics and support toolkit for MSP technicians.

## What it does
- Collects system, network, and environment diagnostics into a technician-friendly interface.
- Packages common troubleshooting actions and checks into one desktop application.
- Builds as a .NET Windows desktop app (agilicomsptoolkit.csproj).

## How it's used
- Open `agilicomsptoolkit.csproj` or the solution in Visual Studio on Windows with the required .NET desktop workload.
- Restore/build with `dotnet build agilico-msptoolkit.sln` (or build the project from Visual Studio).
- Run the generated app from Visual Studio or the build output, then use the on-screen diagnostic actions.

## Notes
# Agilico MSP Toolkit (v4.1.2)

A Windows desktop diagnostic and IT engineering application built with WPF and .NET 10.0, designed to verify local and outbound network readiness for the **Agilico Connect** Windows client and provide engineers with integrated system, VoIP, and packet-level troubleshooting tools.

---

## Architecture & Target Environment

- **Target Environment**: Windows 10 / Windows 11 (`net10.0-windows`, `win-x64`)
- **Framework & Language**: WPF (Windows Presentation Foundation), C# / .NET 10.0
- **Core Modules**:
  - `NetworkEngine.cs` & `VoipTools.cs`: 10-test outbound probing engine, CDN-failover speed test, DNS/SRV/STUN/SIP/RTP/SignalR diagnostics, and readiness scoring.
  - `PcapCapturer.cs`: Raw IP socket packet capture (`LINKTYPE_RAW`) with IPv4/IPv6 filtering and Wireshark-compatible `.pcap` export.
  - `LanScanner.cs`: Active subnet discovery using actual interface CIDR masks, ARP, hostname resolution, and OUI vendor lookup.
  - `PingTracker.cs`: Continuous ICMP latency/jitter/loss monitor with P95/P99 percentiles and formula-safe CSV export.
  - `HardwareChecker.cs` & `Services/`: WMI hardware diagnostics (`SystemAuditService`), PowerShell execution (`PowerShellRunner`), and FFmpeg audio conversion (`AudioConverter` / `SoundConverterService`).
  - `Logger.cs`: Diagnostic logging with automatic redaction of bearer tokens, passwords, and query secrets.
  - **IT & Diagnostics Dialogs**: `ResourceMonitorDialog`, `UserDomainInfoDialog`, `SoftwareAuditDialog`, `DriverUpdaterDialog`, `ServiceManagerDialog`, `DiskManagementDialog`, `EventLogDialog`, `FirewallStatusDialog`, `StartupManagerDialog`, `LocalUsersDialog`, `M365ManagerDialog`, `NicOptimizerDialog`, `HardwareReportDialog`, `TicketDialog`, and `EngineerPasswordDialog`.
- **Tests**: `tests/AgilicoToolkit.Tests/` (MSTest suite covering protocol parsers, PCAP framing, logger redaction, CSV sanitization, PowerShell escaping, and diagnostic scoring).

---

## Key Features

### 1. Core Outbound Probing Engine (10 Parallel Tests)
- **DNS Domain & Resolution**: Resolves critical service domains (`*.hp2k.co.uk`) and validates DNS health.
- **HTTP/HTTPS Outbound Probes**: Verifies outbound web connectivity and TLS handshakes on ports 80/443.
- **NTP Subsystem Check (UDP 123)**: Probes NTP servers to verify system clock synchronization.
- **Agilico & Google STUN Servers**: Queries primary and fallback STUN endpoints to check NAT traversal.
- **NAT Routing & Hops Check**: Traces routes to detect Double NAT configurations.
- **NAT Port Randomization (RFC 6056)**: Validates randomized public NAT port mapping.
- **SIP ALG Detection**: Sends raw SIP `OPTIONS` requests on UDP 5060 to detect SIP inspection/tampering.
- **RTP Jitter/Loss Check**: Simulates G.711 media traffic to measure packet loss, jitter, and estimated MOS.
- **Inbound Signalling & Presence (SignalR)**: Verifies WebSocket connectivity to SignalR hubs.

### 2. Network & Packet Diagnostics
- **High-Performance Speed Test**: 3-second download test with automatic CDN failover (Cloudflare → Cachefly → ThinkBroadband) and 4×25 MB parallel upload test.
- **AS Number & GeoIP Traceroute**: Hop-by-hop latency with reverse DNS, ASN, and GeoIP mapping.
- **Active Socket Monitor**: Real-time TCP/UDP socket viewer mapped to Windows process names and PIDs.
- **Real-Time Packet Capturer**: Captures raw IP packets on the active interface and exports `.pcap` files (requires Administrator privileges for raw sockets).
- **Subnet Scanner & Ping Tracker**: CIDR-accurate LAN scanning with OUI vendor lookup, plus continuous ping monitoring with CSV export.

### 3. IT Engineering & Remediation Tools
- **System & Security Dialogs**: Services Manager, Startup Manager, Windows Event Log viewer, Firewall Status, Software Audit, Driver Updater, Disk Management, Resource Monitor, Local Users, AD/Domain Info, NIC Optimizer, and M365 Manager.
- **Automated Repair ("One-Click Fix")**: Clears the Agilico Connect cache (`%LOCALAPPDATA%\AgilicoConnectV5forWindows`) and cleanly restarts the client.
- **Audio Converter (Full Build Only)**: Converts media files to 8 kHz mono `pcm_s16le` WAV (`-AG.wav`) via bundled `ffmpeg.exe`.
- **Support Ticket & Engineer Mode**: Generates Outlook support ticket drafts (`TicketDialog`) and supports password-gated Engineer Mode (`EngineerPasswordDialog`).

---

## Deployment Packages

| Distribution | Package Type | File Name | Target Environment |
| :--- | :--- | :--- | :--- |
| **Standard (Full)** | **MSI Installer** | `Agilico_MSP_Toolkit.msi` | Enterprise deployments (Intune / SCCM / GPO). Includes .NET 10 & FFmpeg. |
| **Standard (Full)** | **Single-File EXE** | `Agilico MSP Toolkit.exe` | Portable engineer use (self-contained, no prerequisites). |
| **Lite** | **MSI Installer** | `Agilico_MSP_Toolkit_Lite.msi` | Lightweight install for systems with .NET 10 Desktop Runtime (no FFmpeg/Audio Converter). |
| **Lite** | **Single-File EXE** | `Agilico MSP Toolkit Lite.exe` | Framework-dependent single-file executable (no FFmpeg/Audio Converter). |

---

## Prerequisites, Configuration & Usage

### Prerequisites
- **Building from source**: [.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows x64.
- **MSI packaging (optional)**: WiX Toolset CLI (`dotnet tool install --global wix --version 5.0.2`).
- **Full build asset**: `ffmpeg.exe` in the repository root (pulled via Git LFS or downloaded by CI).

### Environment Variables
See `.env.example` for optional runtime configuration:
- `AGILICO_ENGINEER_PASSWORD_HASH`: Optional 64-character lowercase hex SHA-256 hash to override the default Engineer Mode unlock password.

### Build, Test & Publish Commands

```powershell
# Restore and build Release
dotnet restore agilicomsptoolkit.csproj
dotnet build agilicomsptoolkit.csproj --configuration Release --no-restore

# Run unit & regression tests
dotnet restore tests/AgilicoToolkit.Tests/AgilicoToolkit.Tests.csproj
dotnet test tests/AgilicoToolkit.Tests/AgilicoToolkit.Tests.csproj --configuration Release --no-restore --verbosity normal

# Publish Full & Lite executables (and MSI installers if WiX is installed)
.\publish.ps1
```
