# Monitoring.Agent

`Monitoring.Agent` is a cross-platform .NET 10 Worker Service for monitoring
Windows and Linux servers. It has independent CPU, memory, disk, network, and
machine-information collectors. Process-level metrics are not included.

## Metrics and semantics

- **CPU:** system-wide utilization, calculated from Windows system-time counters
  or Linux aggregate `/proc/stat` counters between samples.
- **Memory:** physical memory utilization. Windows uses `GlobalMemoryStatusEx`;
  Linux uses `MemTotal` and `MemAvailable` from `/proc/meminfo`. Used memory is
  total minus available memory.
- **Disk:** used capacity percentage for ready fixed volumes as reported by
  `DriveInfo`; this is volume capacity, not disk I/O throughput.
- **Network:** received and sent bytes per second for active connections
  (Windows) or active non-loopback interfaces (Linux). Rates are calculated
  from cumulative counter deltas divided by elapsed sample time. A new
  interface, first sample, or reset counter has no rate until a valid pair of
  samples is available.
- **Machine:** machine name, OS description, OS architecture, and uptime since
  the operating system started.

CPU, memory, disk, network, and machine information are collected independently.
Resource health is Good below 70%, Warning from 70% through 90%, and Critical
above 90%. Overall health is Critical if any measured resource is Critical;
otherwise it is Unknown if a required resource reading is unavailable, Warning
if any is Warning, and Good if all are Good. Network counters and machine
information are informational and do not determine health.

The agent requires Windows or Linux. Windows CPU and memory readings use native
system APIs; Linux CPU and memory readings use `/proc`. Collection failures are
logged; an unrecoverable CPU or memory failure stops the worker instead of
reporting healthy values.

## Run locally

```powershell
dotnet run --project .\Monitoring.Agent.csproj
```

The first report follows a one-second sampling period; reports follow about
every five seconds. Stop a foreground run with Ctrl+C.

## Install on Windows

Publish for the server architecture, copy the output to a stable location, then
run an elevated PowerShell prompt:

```powershell
dotnet publish .\Monitoring.Agent.csproj -c Release -r win-x64 --self-contained false
.\scripts\install-windows-service.ps1 -ExecutablePath .\bin\Release\net10.0\win-x64\publish\Monitoring.Agent.exe
```

Use `win-arm64` instead of `win-x64` for ARM64 servers. The script registers
`Monitoring.Agent` to start automatically and starts it. Install the .NET 10
runtime on the server for framework-dependent deployments.

## Install on Linux with systemd

Publish for the server architecture and copy the publish output to
`/opt/monitoring-agent`:

```sh
dotnet publish Monitoring.Agent.csproj -c Release -r linux-x64 --self-contained false
sudo useradd --system --no-create-home --shell /usr/sbin/nologin monitoring-agent
sudo install -d -o root -g root /opt/monitoring-agent
sudo cp -a bin/Release/net10.0/linux-x64/publish/. /opt/monitoring-agent/
sudo install -m 0644 deploy/systemd/monitoring-agent.service /etc/systemd/system/monitoring-agent.service
sudo systemctl daemon-reload
sudo systemctl enable --now monitoring-agent
```

Use `linux-arm64` for ARM64 servers. Install the .NET 10 runtime on the server
for framework-dependent deployments. Adjust the systemd unit's user and paths
if the agent is installed elsewhere.

Run the focused tests with `dotnet test .\Tests\Websitestatus.Tests.csproj`.
