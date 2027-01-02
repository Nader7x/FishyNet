# FishyNet Privacy Policy

**Last Updated:** January 1, 2027  
**Applies to:** FishyNet (`FishyNet.FishyNet`) for Windows (`net10.0-windows`, `x64`)  
**Repository:** https://github.com/Nader7x/FishyNet

FishyNet is a local-first, open-source LAN bandwidth shaper, traffic analyzer, and historical usage monitor for Windows. We do not operate cloud servers, user accounts, advertising networks, or telemetry collection services.

---

## 1. Network & Device Data Accessed

When running with administrator privileges and Npcap on your machine, FishyNet inspects network metadata strictly on your local computer to power its real-time monitoring, shaping, and security features:

- **LAN Device Identity:** Local IPv4/IPv6 addresses, MAC addresses, vendor names (resolved offline via an embedded IEEE OUI table), and hostnames (resolved via local/configured DNS).
- **Per-Process Network Activity:** Process names, executable paths, publisher metadata, byte counters (download/upload), protocol tags, and contacted hosts associated with local sockets.
- **Per-Domain / Website Metadata:** DNS query names, HTTP `Host` headers, TLS SNI server names, resolved IP addresses, protocol/port pairs, and hit counts.
- **Active LAN Tools (User-Initiated):** ICMP ping round-trip times, Wake-on-LAN (WoL) magic packets, and passive ARP spoofing / MITM checks.

Packet payload contents (such as passwords, message bodies, or encrypted HTTPS application data) are **not** stored or transmitted.

---

## 2. Local History, Settings & Exports

All persistent data stays on your local drive inside `%LocalAppData%\FishyNet\`:

| File / Directory | Purpose |
| --- | --- |
| `usage_history.json` | MAC-indexed daily usage ledger storing download/upload byte totals, peak rates, display names, last known IP, vendor, and last-seen UTC timestamps. |
| `profiles.json` | Device nicknames, categories, bandwidth caps, daily quotas, trusted flags, blocked domains, blocked application paths, smart schedules, enabled blocklist packs, ISP billing cycle/cap settings, and UI/tray/notification preferences. |
| `history\app-YYYY-MM-DD.json` (and `.json.gz`) | Daily-partitioned per-application and per-website traffic history. Partitions older than 7 days are automatically GZip-compressed. |

*Legacy migration:* If `%LocalAppData%\FishyNet\` does not yet contain `usage_history.json` or `profiles.json`, FishyNet checks for legacy `%LocalAppData%\SelfishNetV3\` files and copies them once without modifying the originals. A legacy monolithic `app-monitor-history.json` is automatically migrated into the daily `history\` folder.

**User-Initiated Exports:** FishyNet only exports files when you explicitly trigger an action and choose a destination path:
- **Usage History CSV** (`FishyNet_Usage_*.csv`)
- **Device Inventory CSV** (`FishyNet_Devices_*.csv`)
- **Settings Backup JSON** (`fishynet-backup-*.json`)
- **Diagnostics Bundle ZIP** (contains `diagnostics.txt` with OS, .NET runtime, Npcap version, adapter name, and local performance snapshot—plus optional `recent-logs.txt`. It does **not** include MAC addresses, browsing history, or domain lists.)

---

## 3. Telemetry & External Transmissions

**FishyNet collects zero analytics or telemetry.** Your traffic history, device list, hostnames, domains, and settings are never uploaded to the developer or any third party.

Only two narrow outbound network requests exist in the application:

1. **Release Update Check (Automatic on Startup):**  
   `UpdateCheckerService` sends a single HTTPS `GET` request to `https://api.github.com/repos/Nader7x/FishyNet/releases/latest` with the user-agent header `FishyNet/<version>` to check whether a newer public release tag exists. No device, user, or usage identifiers are sent. Failures (such as being offline or rate-limited) are silently ignored.
2. **Official Npcap Installer Download (User-Initiated Only):**  
   If Npcap (`wpcap.dll`) is not installed and you choose to install it from inside FishyNet, `NpcapInstallerService` downloads the official installer from `https://npcap.com/` into `%TEMP%\FishyNet\` and launches it. The temporary installer file is deleted when the setup process exits. If the direct download fails, FishyNet falls back to `winget install --id Insecure.Npcap` or opens `https://npcap.com/#download` in your default browser.

*Built-in DNS blocklists* (`DnsBlocklistService`) are compiled offline inside the application and are not fetched from remote servers.

*Local Companion Web Server:* Disabled by default. When explicitly enabled by the user, `CompanionWebServer` listens locally (`http://+:{port}/` with fallback to `http://localhost:{port}/`) to display live speeds and toggle Gaming Boost or Redirection. Access is protected by a freshly generated 6-digit PIN from a cryptographically secure random number generator.

---

## 4. Npcap, Drivers & Operating System Interactions

- **Npcap (`wpcap.dll`):** Loaded from `C:\Windows\System32\Npcap\wpcap.dll` (or `C:\Windows\System32\wpcap.dll` fallback). Npcap is third-party software governed by its own license and privacy terms at https://npcap.com/.
- **Administrator Privileges:** Required (via `app.manifest`) for raw packet capture, LAN bandwidth shaping, ARP spoof detection, and Windows Firewall rule management.
- **Windows Firewall Rules:** Per-application blocking uses `netsh advfirewall` with injection-safe argument lists to create and remove rules prefixed with `FishyNet_Block_`. No unrelated firewall rules are modified.
- **Opt-In Local Windows `hosts` File Sinkhole:** Disabled by default. When you enable **Apply DNS Sinkhole to This PC**, FishyNet writes a cleanly tagged block (`# BEGIN FishyNet Sinkhole` ... `# END FishyNet Sinkhole`) in `%SystemRoot%\System32\drivers\etc\hosts` and flushes the Windows DNS cache (`ipconfig /flushdns`). Existing user entries outside the markers are preserved untouched, and disabling the option removes the entire managed block.
- **Optional Windows Startup Task:** If enabled during installation or via **Start with Windows**, FishyNet registers a local Windows Task Scheduler logon task (`FishyNet`) for your interactive user account with `HighestAvailable` privileges to launch `FishyNet.exe --minimized`. It is removed automatically on uninstall or when unchecked in the app.

---

## 5. Logs

FishyNet does **not** write persistent background log files to disk during normal operation. Recent diagnostic events and performance metrics (private memory, working set, GC heap, UI tick timing, packet counters) remain in memory and are only written to disk if you manually export a Diagnostics Bundle ZIP.

---

## 6. Retention & Deletion

- **App & Website History:** Daily partitions in `%LocalAppData%\FishyNet\history\` are retained locally for up to **365 days** (`MaxRetentionDays = 365`). Partitions older than 7 days are GZip-compressed to save disk space.
- **Device Usage Ledger & Profiles:** `usage_history.json` and `profiles.json` remain locally on disk until you clear or delete them.
- **How to Delete All Local Data:**
  1. Close FishyNet.
  2. Delete the folder `%LocalAppData%\FishyNet\` (and `%LocalAppData%\SelfishNetV3\` if present from an older install).
  3. To remove any remaining per-app firewall block rules, either unblock apps in FishyNet before uninstalling or remove rules matching `FishyNet_Block_*` via Windows Defender Firewall.
  4. If you enabled **Apply DNS Sinkhole to This PC**, uncheck it before uninstalling (or remove the `# BEGIN FishyNet Sinkhole` ... `# END FishyNet Sinkhole` block from `%SystemRoot%\System32\drivers\etc\hosts`).
  5. Manually delete any CSV, JSON, or Diagnostics ZIP files you previously exported to other folders.

---

## 7. Security

- **Local-First Architecture:** All packet processing and storage happen exclusively on your machine.
- **No Remote Accounts or Tracking:** Eliminates server-side data breach exposure.
- **Safe OS Integration:** Firewall commands pass arguments through `ProcessStartInfo.ArgumentList` to prevent shell injection.
- **Opt-In Companion Access:** Disabled by default and protected with a rotating CSPRNG 6-digit PIN.

*Important note on local permissions:* Because FishyNet inspects LAN traffic and stores unencrypted JSON/GZip files in your user profile (`%LocalAppData%\FishyNet\`), any other process running under your Windows user account or with Administrator privileges can read those files. Only run FishyNet on networks you own or have explicit authorization to manage.

---

## 8. User Controls

You have direct control over FishyNet's behavior and data:
- Enable or disable packet redirection, Gaming Boost, Smart Schedules, DNS blocklist packs, and Intruder Guard at any time.
- Pause, customize, or remove per-device bandwidth caps, daily quotas, and domain blocks.
- Block or unblock individual applications via Windows Firewall rules (`FishyNet_Block_*`).
- Enable or disable the local Companion Web Server (off by default).
- Control System Tray behavior and toast notifications (new device, ARP alert, quota exceeded).
- Export CSV reports, JSON backups, or Diagnostics ZIPs only when you choose.
- Delete local history and configuration files at any time.

---

## 9. Changes & Contact

Because FishyNet is open source, changes to this policy are tracked in Git history in this repository:  
https://github.com/Nader7x/FishyNet/blob/main/PRIVACY.md

For privacy questions or security reports, open an issue on GitHub:  
https://github.com/Nader7x/FishyNet/issues
