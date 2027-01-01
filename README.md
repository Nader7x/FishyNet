<p align="center">
  <img src="docs/assets/fishynet-banner.png" alt="FishyNet Banner" width="640" />
</p>

# FishyNet v3.5.1 (Modern .NET 10 WPF Edition)

High-performance LAN bandwidth shaper, real-time traffic analyzer, and historical device usage monitor for Windows (`net10.0-windows`, `x64`).

<p align="center">
  <a href="https://nader7x.github.io/FishyNet/">Website &amp; Live Theme Showcase</a> ·
  <a href="https://nader7x.github.io/FishyNet/guide.html">Quickstart Guide</a> ·
  <a href="PRIVACY.md">Privacy Policy</a> ·
  <a href="https://github.com/Nader7x/FishyNet/releases/latest">Latest Release (v3.5.1)</a>
</p>

## Key Capabilities

- **Zero-Allocation Native `wpcap.dll` (Npcap) Packet Engine**: Directly wraps Npcap kernel ring buffers using `.NET 10` `LibraryImport` and `Span<byte>` for zero-copy packet inspection and in-place Ethernet header rewriting.
- **Human-Friendly Speed & Volume Representations**: Auto-scales throughput (`B/s`, `KB/s`, `MB/s`, `GB/s`) with a one-click toggle to ISP bit-rates (`bps`, `Kbps`, `Mbps`, `Gbps`), proportional visual utilization bars, and `% of Cap` indicators.
- **Precision Token-Bucket Rate Limiter & Presets**: Smooth sub-millisecond token-bucket bandwidth shaping (eliminating legacy 1-second burst-stall cutoffs) with **Throttle All**, multi-device batch throttling, and one-click presets (**Unrestricted**, **Gaming Priority**, **SD Streaming**, **Strict Throttle**, **Quarantine**).
- **App & Website Monitor**: Real-time per-process and per-domain traffic breakdown (SNI/HTTP/DNS), timeline charts, alerts, and per-app Windows Firewall blocking.
- **Dynamic Network Adapter Discovery**: Automatically detects newly connected adapters (e.g., plugging in Ethernet while on Wi-Fi) and refreshes IP/gateway changes without restarting.
- **Frosted Acrylic UI & Live Theme Switching**: Switch between **Obsidian Cyan**, **Graphite Mint**, **Carbon Cobalt**, and **Smoked Onyx** palettes live at runtime, plus a compact always-on-top **Mini HUD**.
- **Built-in Npcap Setup**: Automatically detects if Npcap is missing and offers one-click download and installation of the official Npcap driver directly from the app.
- **Historical Device Usage Ledger (Today / Past Week / Past Month / All-Time)**: Persistent MAC-indexed daily usage ledger (`%LocalAppData%\FishyNet\usage_history.json`) with interactive stacked daily bar charts, LAN traffic share percentages, daily data quotas, and CSV export.
- **Background System Tray Operation**: Minimize or close to the Windows System Tray with live throughput tooltips, toast notifications, and a right-click quick-action menu.
- **Advanced Network & Security Tools**:
  - Embedded IEEE OUI MAC vendor lookup & async hostname resolution
  - Live per-device DNS query inspector & domain blocker
  - Continuous ICMP Ping RTT monitor & Wake-on-LAN (WoL) Magic Packet sender
  - Passive ARP Spoof / MITM security guard

## Install

- **MSI Installer (recommended):** Download `FishyNet-3.5.1-win-x64.msi` from [GitHub Releases](https://github.com/Nader7x/FishyNet/releases/latest).
- **Portable ZIP:** Download `FishyNet-3.5.1-win-x64-portable.zip` (accompanied by SHA-256 checksum).
- **WinGet** *(pending catalog submission [`microsoft/winget-pkgs#494341`](https://github.com/microsoft/winget-pkgs/pull/494341))*:
  ```powershell
  winget install FishyNet.FishyNet
  ```

## Requirements

- **Windows 10 / 11 (x64)**
- **[Npcap](https://npcap.com/)** (FishyNet can download and launch the official Npcap installer automatically if it is not yet installed)
- **Administrator Privileges** (configured automatically via `app.manifest`)

## Build & Test

```powershell
# Build solution
dotnet build FishyNet.sln -c Release

# Run automated tests
dotnet test FishyNet.sln -c Release
```

## Build MSI Installer

FishyNet includes a WiX v7-based MSI installer pipeline that produces a 64-bit per-machine installer with Start Menu and Desktop shortcuts, automated single-file harvesting, and standard Windows Installer UI dialogs.

```powershell
# Build self-contained release and compile MSI package to artifacts/
pwsh .\build-installer.ps1 -Configuration Release -OutputDir artifacts
```

## CI/CD & Releases

- **Continuous Integration (`.github/workflows/ci.yml`)**: Automatically triggers on pushes and pull requests to `main` to build the solution, execute tests, and validate the WiX MSI installer package.
- **GitHub Releases (`.github/workflows/release.yml`)**: Automatically publishes full releases on GitHub when a tag matching `v*` (e.g. `v3.5.1`) is pushed, or via manual `workflow_dispatch`. Generates both the standalone MSI installer and a portable zip archive accompanied by SHA-256 checksums.
- **GitHub Pages (`.github/workflows/pages.yml`)**: Automatically deploys `docs/` (landing page, live theme showcase, quickstart guide, and privacy policy) to [nader7x.github.io/FishyNet](https://nader7x.github.io/FishyNet/).

## Privacy Policy

FishyNet is local-first and collects zero telemetry. See [PRIVACY.md](PRIVACY.md) (or the [web version](https://nader7x.github.io/FishyNet/privacy.html)) for details on network metadata accessed, local storage (`%LocalAppData%\FishyNet\`), Npcap/Firewall interactions, retention, and user controls.
