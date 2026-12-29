# Monitoring.Agent and registration platform

The solution contains two applications:

- `Monitoring.Agent`: a .NET 10 Windows/Linux worker that collects machine
  health metrics.
- `Monitoring.Platform.Api`: a .NET 11 minimal API that authenticates agents
  and persists registrations and telemetry. SQL Server is the production
  provider; SQLite remains available for local development and tests.

The agent requires the .NET 10 runtime. The API requires the .NET 11 ASP.NET
Core runtime. Both can be published for their server OS and architecture.

## Agent metrics

- **CPU:** system-wide utilization, calculated from Windows system-time counters
  or Linux aggregate `/proc/stat` counters between samples.
- **Memory:** physical memory utilization. Windows uses `GlobalMemoryStatusEx`;
  Linux uses `MemTotal` and `MemAvailable` from `/proc/meminfo`. Used memory is
  total minus available memory.
- **Disk:** used capacity percentage for ready fixed volumes as reported by
  `DriveInfo`; this is volume capacity, not disk I/O throughput.
- **Network:** received and sent bytes per second for active connections
  (Windows) or active non-loopback interfaces (Linux). Rates use cumulative
  counter deltas divided by elapsed sample time. A first sample, new interface,
  or reset counter has no rate until valid consecutive samples are available.
- **Machine:** machine name, hostname, OS description, architecture, and uptime.

At each collection interval, the worker combines machine information and all
collector readings into one `AgentTelemetryEnvelope`, including a UTC sample
timestamp and overall health. It serializes this envelope once as a JSON UDP
datagram and sends it to the registered `telemetryHost` and `udpPort`.
`collectionIntervalSeconds` controls the sample interval.

The version 2 datagram contains the server ID, a process-specific session ID,
an increasing sequence number, UTC timestamp, the combined metric payload, and
a Base64 HMAC-SHA256 authentication tag. It uses compact JSON property names
and carries the server ID and timestamp only once. The tag covers the UTF-8
JSON encoding of all preceding fields. Datagrams are limited to 1200 bytes; an
oversized envelope fails explicitly rather than being split or silently
truncated. UDP has no delivery acknowledgement or retry, so a successful local
send does not prove that a collector received the datagram.
The platform API receives datagrams on `Platform__TelemetryListenAddress` and
`Platform__UdpPort`. The default bind address is loopback-only
(`127.0.0.1`); for remote agents, explicitly set a reachable bind address such
as `0.0.0.0`, set `Platform__TelemetryHost` to the backend's reachable DNS name
or IP, and allow the UDP port through the host firewall.

The collector rejects oversized or malformed packets, unsupported protocol
versions, unknown servers, invalid HMACs, timestamps more than five minutes
from server time, invalid metric values, and duplicate/out-of-order sequence
numbers within the running collector process. Accepted messages enter a bounded
in-memory channel (`Platform__TelemetryQueueCapacity`, default 1000). When the
queue is full, the receive loop never blocks: it drops the newest packet and
records an enqueue failure and drop.

Processing workers consume messages in batches
(`Platform__TelemetryBatchSize`, default 100; flush interval
`Platform__TelemetryBatchFlushIntervalMilliseconds`, default 500 ms). Up to
`Platform__TelemetryWorkerCount` workers (default 2) consume and process batches
concurrently. Worker validation trims labels, recomputes memory usage from byte
counts, and recomputes overall health as the worst reported CPU, memory, or
disk status. SQL Server uses `(server, session, sequence)` for idempotency and
persists the highest accepted sequence and receive time per session, so replayed
or out-of-order packets are rejected after a collector restart. SQL writes are
transactional and batched; `ServerStatus` is updated once per server per
processing batch rather than once per packet.

Health changes are stored by the selected persistence provider and published as
`HealthChanged` events; each newly persisted envelope is also published as
`TelemetryPersisted`. The
bounded in-process event channel
(`Platform__TelemetryEventQueueCapacity`, default 1000) never blocks telemetry
processing; if downstream consumers fall behind, the newest event is dropped
and measured. A downstream component can consume events through
`TelemetryEventPublisher.ReadAllAsync`. The event channel is not durable, and
downstream consumers must tolerate dropped live updates when its bounded queue
fills. The HTTP API provides persisted telemetry history.

## Heartbeat connectivity

The API evaluates persisted last-seen timestamps every
`Platform__HeartbeatEvaluationIntervalSeconds` seconds (default 5). A server is
`Online` while its last valid packet is less than
`Platform__HeartbeatSuspectedAfterSeconds` seconds old (default 10), `Suspected`
from that threshold until `Platform__HeartbeatOfflineAfterSeconds` (default
20), and `Offline` at or beyond the offline threshold. The offline threshold
must be greater than the suspected threshold. These settings provide room for
normal network jitter; tune them for the configured agent interval and
deployment.

Connectivity is separate from metric health (`Good`, `Warning`, `Critical`,
`Unknown`). `Offline` means the platform has not recently processed a valid
agent packet; it does not prove that the machine is powered off. Agent and
collector/network outages are indistinguishable from missing packets, so an
API/collector outage can make agents appear stale. A restarted agent begins a
new session and returns to `Online` at the next evaluation after its next valid
packet. Scheduled maintenance-window suppression is not implemented yet; use
these states as reachability information, not as a machine-power assertion.

## Alert evaluation and management

The latest sample for each server in a persisted batch is evaluated against
enabled rules. Fresh databases seed CPU thresholds at warning 80% / critical
95%, memory at 85% / 95%, disk at 80% / 90%, and an Offline heartbeat rule.
Existing SQL Server threshold values are preserved on upgrade so local rule
changes are not silently overwritten. Rules include an evaluation-window
duration and a minimum consecutive-sample count. For a duration window, the
samples must span the whole window and every value in the window must meet the
threshold; a missing disk reading is not treated as a zero reading.

An active alert is deduplicated by server and rule. New qualifying samples
update the same alert, including severity escalation or reduction. Dropping
below the warning threshold resolves it; disabling a rule resolves its active
alerts. Acknowledgment records the operator and UTC time but does not stop
evaluation or resolution. Resolved alerts remain in history subject to
retention. Offline heartbeat alerts are critical and resolve when valid
telemetry resumes. Alert evaluation is persisted with the telemetry transaction
for metric rules; heartbeat alerts are updated when connectivity state changes.
SignalR dashboard notifications are connection-scoped and not a durable delivery
mechanism; clients reload alert state from the HTTP API after reconnecting.

## HTTP API

The versioned API uses the `/api/v1` prefix. Existing `/api` registration and
alert-management routes remain available for compatibility. Server, telemetry,
and alert-history reads and alert acknowledgment require HTTPS and either a
valid scoped dashboard token or the configured `Platform__ManagementApiKey`
sent in an `X-Management-Key` header. Alert-rule updates remain management-key
only. If neither authentication option is available, a key-only endpoint
returns `503`; an invalid or missing key returns `401`. Registration uses its
agent bearer credential instead. Health checks are public and return `503` if
the configured persistence database cannot be reached. Supply the management
key through a secret manager or environment configuration, not
source-controlled settings:

```powershell
$keyBytes = New-Object byte[] 32
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
$rng.GetBytes($keyBytes)
$env:Platform__ManagementApiKey = [Convert]::ToBase64String($keyBytes)
$rng.Dispose()
```

Configure the key in the API process environment before starting the API.
List endpoints accept `page` (default 1) and `pageSize` (default 50, maximum
200) and return `items`, `page`, `pageSize`, `totalCount`, and `hasNextPage`.
Server listing supports `search`, `connectivityStatus`, and `currentHealth`.
Telemetry and alert history support UTC `fromUtc` and `toUtc` filters. Invalid
filters and pagination return Problem Details with `400`.

The main v1 routes are:

| Method | Route | Purpose |
|---|---|---|
| POST | `/api/v1/agents/register` | Register or authenticate an agent |
| GET | `/api/v1/servers` | Search and page through registered servers |
| GET | `/api/v1/servers/{serverId}` | Server status and latest sample |
| GET | `/api/v1/metrics/{serverId}/latest` | Latest persisted telemetry |
| GET | `/api/v1/metrics/{serverId}/history` | Filtered, paginated telemetry |
| GET | `/api/v1/alerts` | Filtered, paginated alert history |
| GET | `/api/v1/alerts/rules` | List alert rules |
| POST | `/api/v1/alerts/rules` | Create or replace a rule |
| PUT | `/api/v1/alerts/rules/{ruleName}` | Update an existing rule |
| POST | `/api/v1/alerts/{alertId}/acknowledge` | Acknowledge an open alert |
| GET | `/api/v1/health` | Check API and database readiness |

`POST /api/v1/alerts/rules` returns `201 Created` with a `Location` header for
a new rule and `200 OK` when replacing a rule with the same name. Supported
metric names are `cpu`, `memory`, and `disk`; heartbeat rules are managed by
the platform. `/api/health` and `/api/v1/health` are unauthenticated.

The [Monitoring.Platform.Api.http](../Monitoring.Platform.Api/Monitoring.Platform.Api.http)
file contains example requests for manual API checks. Replace its local
management-key and enrollment-token placeholders when running requests, and
never commit real secrets.

The key can be used to list/update rules and inspect, acknowledge, or filter
alert history:

```powershell
$headers = @{ "X-Management-Key" = $env:Platform__ManagementApiKey }
Invoke-RestMethod 'https://localhost:7443/api/alert-rules' -Headers $headers
Invoke-RestMethod 'https://localhost:7443/api/alerts?status=Open' -Headers $headers

$body = @{
    WarningThreshold = 80
    CriticalThreshold = 95
    EvaluationWindowSeconds = 15
    RequiredConsecutiveSamples = 4
    Enabled = $true
} | ConvertTo-Json
Invoke-RestMethod -Method Put `
    'https://localhost:7443/api/alert-rules/cpu-usage' `
    -Headers $headers -ContentType 'application/json' -Body $body

$acknowledgment = @{ AcknowledgedBy = 'operator' } | ConvertTo-Json
Invoke-RestMethod -Method Post `
    'https://localhost:7443/api/alerts/1/acknowledge' `
    -Headers $headers -ContentType 'application/json' -Body $acknowledgment
```

Alert rules, acknowledgments, and history are also stored in `AlertRules` and
`Alerts` for SQL Server and SQLite, so administrators can inspect them directly
in the selected database.

The SQL Server schema includes `Servers`, `AgentConfigurations`,
`TelemetryMetrics`, `ServerStatus`, `TelemetrySessionSequences`,
`HealthTransitions`, `AlertRules`, `Alerts`, and `TelemetryMetricsHourly`.
`ServerStatus.ConnectivityStatus` stores the heartbeat state separately from
`CurrentHealth`. SQLite stores the equivalent fields in `LatestServerHealth`.
Inspect the current SQL Server state with
`SELECT ServerId, CurrentHealth, ConnectivityStatus, LastSeenAtUtc FROM dbo.ServerStatus;`.
Telemetry rows are indexed by `(ServerId, TimestampUtc)` and by timestamp for
retention cleanup; they have a unique
`(ServerId, SessionId, SequenceNumber)` constraint. Hourly CPU, memory, and
disk and network-rate aggregates store min/max/average/count. Disk aggregates
use the maximum reported volume-usage percentage per sample; network rates sum
the reported interfaces per sample. Rule thresholds, evaluation windows,
required consecutive samples, and enablement are configurable through the
alert-management API or `AlertRules`. The initial raw-history retention is 30 days and hourly
aggregate retention is 365 days; set
`Platform__TelemetryRetentionDays` and
`Platform__TelemetryHourlyRetentionDays` to change them. Expired data is pruned
hourly. No database partitioning is enabled, so the schema works without
edition-specific SQL Server features.
At 1,000 agents and a 5-second interval, the raw table receives about 200
sample rows per second (720,000 per hour, or 17.28 million per day); size and
retention should be planned against actual serialized envelope size and SQL
Server capacity.

The service updates each server's latest in-memory telemetry snapshot after a
successful commit. History, server status, health transitions, alerts, and
hourly aggregates survive API restarts; the queue, latest snapshot, and
unconsumed events do not. The UDP receive loop performs no telemetry database
writes.

The API publishes `telemetry.queue.depth`, `telemetry.queue.enqueued`,
`telemetry.queue.enqueue_failures`, `telemetry.dropped`, `telemetry.processed`,
and `telemetry.processing_latency` instruments through the
`Monitoring.Platform.Api.Telemetry` .NET Meter. Processing latency measures
elapsed time from enqueue through batch persistence. Event channel depth,
published count, and drops are exposed through the
`Monitoring.Platform.Api.Events` .NET Meter.

## SQL Server persistence

The production provider is selected by default (`Platform:DatabaseProvider` is
`SqlServer`). Provision an empty SQL Server database before starting the API;
the application creates its tables and indexes on startup but does not create
the database itself. Supply a protected connection string using a deployment
secret store or environment configuration:

```powershell
$env:Platform__SqlServerConnectionString = "<secret-managed SQL Server connection string>"
```

For a local SQL Server run under the Development environment, also override its
SQLite default:

```powershell
$env:Platform__DatabaseProvider = "SqlServer"
```

The connection string may use Windows integrated authentication or a SQL login.
Use encryption and validate the SQL Server certificate in production. Never put
passwords in `appsettings.json`, source control, or command-line arguments.
The API identity needs permission to create/alter the initial schema and
read/write the platform tables. The enrollment-token command uses the same
provider and connection configuration as the API.

For local development, `appsettings.Development.json` selects SQLite
automatically and uses `Platform__DatabasePath` (default
`data/agent-registry.db`). Set `Platform__DatabaseProvider=Sqlite` explicitly
when running outside the Development environment. SQL Server starts with a
fresh schema; existing SQLite files are left untouched and are not imported.

## Registration security and lifecycle

The agent sends `POST /api/agents/register` over HTTPS. It sends its machine
details as JSON and its credential in the `Authorization: Bearer` header, never
in the URL or request body. The API rejects non-HTTPS requests.

1. An operator issues a time-limited enrollment token using the backend CLI.
   The API stores only its SHA-256 hash; the plaintext token is displayed once.
2. The agent sends the token over HTTPS. The backend consumes it, upserts the
   server record, and returns a unique agent credential in that authenticated
   TLS response.
3. The agent saves its credential using Windows DPAPI or a Linux file readable
   only by its owner, then deletes the enrollment-token file. The API also
   returns a per-server telemetry signing key over HTTPS; the agent stores it in
   the same protected state. On later starts it re-registers with its saved
   credential and receives the same signing key.
4. The backend stores only a hash of each agent credential. A consumed token can
   recover the same credential for up to 10 minutes if the initial response was
   lost; retries must identify the same machine and hostname.

The backend derives agent credentials and per-server telemetry signing keys
with a stable, secret 256-bit key supplied through
`Platform__CredentialDerivationKey`. The telemetry key uses a separate
purpose-specific derivation and is returned only over authenticated HTTPS. Keep
the root key in a deployment secret manager, preserve it across restarts, and
never commit or log it. Do not put enrollment tokens or agent credentials in
application settings, command history, or logs. Restrict access to the
enrollment-token file; on Linux it must have owner-only permissions.

## Run the API locally

From the solution directory (the directory containing `Websitestatus.sln`),
trust a local HTTPS development certificate and create a secret key in the
current PowerShell session:

```powershell
dotnet dev-certs https --trust
$keyBytes = New-Object byte[] 32
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
$rng.GetBytes($keyBytes)
$env:Platform__CredentialDerivationKey = [Convert]::ToBase64String($keyBytes)
$rng.Dispose()
```

In that same session, issue a token and then run the API:

```powershell
dotnet run --project .\Monitoring.Platform.Api\Monitoring.Platform.Api.csproj -- issue-enrollment-token 24
dotnet run --project .\Monitoring.Platform.Api\Monitoring.Platform.Api.csproj
```

The first command prints the enrollment token once. Provision it to the agent
through a secure deployment channel and store it in a file accessible only to
the agent service identity. Do not redirect token output to logs or source
control. The collector listens on UDP `127.0.0.1:5000` by default. To see
per-packet acceptance/rejection messages during a local manual test, start the
API with:

```powershell
dotnet run --project .\Monitoring.Platform.Api\Monitoring.Platform.Api.csproj -- --Logging:LogLevel:Monitoring.Platform.Api.Services.TelemetryUdpCollector=Debug
```

Add `--Logging:LogLevel:Monitoring.Platform.Api.Services.TelemetryProcessingService=Debug`
to that command to see processing-worker messages as well.

The API's development OpenAPI document is available at
`https://localhost:7443/openapi/v1.json`.

Configure `Platform__TelemetryHost`, `Platform__UdpPort`, and
`Platform__TelemetryListenAddress`, `Platform__TelemetryQueueCapacity`,
`Platform__TelemetryWorkerCount`, `Platform__TelemetryBatchSize`,
`Platform__TelemetryBatchFlushIntervalMilliseconds`,
`Platform__TelemetryRetentionDays`, `Platform__TelemetryHourlyRetentionDays`,
`Platform__TelemetryEventQueueCapacity`,
`Platform__CollectionIntervalSeconds`,
`Platform__HeartbeatSuspectedAfterSeconds`,
`Platform__HeartbeatOfflineAfterSeconds`, and
`Platform__HeartbeatEvaluationIntervalSeconds` through environment variables
as needed. Set `Platform__ManagementApiKey` through a secret store for key-based access to
management endpoints. In SQLite local mode, `Platform__DatabasePath` selects
the local file.
Production API hosting must use a trusted HTTPS certificate.

## Run the agent locally

Configure `Registration__BaseUrl` to the HTTPS API URL and set
`Registration__EnrollmentTokenFilePath` to the protected token file. The
credential store defaults to the current user's local application data when
running interactively.

```powershell
$env:Registration__BaseUrl = "https://localhost:7443"
$env:Registration__EnrollmentTokenFilePath = "$env:LOCALAPPDATA\Monitoring.Agent\enrollment-token"
dotnet run --project .\Websitestatus\Monitoring.Agent.csproj
```

The API must be running and the enrollment token file must already exist. The
agent registers before starting metric collection. Reports then follow the
interval returned by the API.

## Install the agent on Windows

Publish for the server architecture, provision `Registration__BaseUrl` and a
restricted enrollment-token file for the service identity, then run an elevated
PowerShell prompt:

```powershell
dotnet publish .\Websitestatus\Monitoring.Agent.csproj -c Release -r win-x64 --self-contained false
.\Websitestatus\scripts\install-windows-service.ps1 -ExecutablePath .\Websitestatus\bin\Release\net10.0\win-x64\publish\Monitoring.Agent.exe
```

The service defaults to LocalSystem. Its saved credential is protected using
DPAPI for that Windows identity. Install the .NET 10 runtime on the server for a
framework-dependent deployment.

## Install the agent on Linux with systemd

Publish for the server architecture, copy the output to `/opt/monitoring-agent`,
and edit the example unit's API host:

```sh
dotnet publish ./Websitestatus/Monitoring.Agent.csproj -c Release -r linux-x64 --self-contained false
sudo useradd --system --no-create-home --shell /usr/sbin/nologin monitoring-agent
sudo install -d -o root -g root /opt/monitoring-agent
sudo cp -a Websitestatus/bin/Release/net10.0/linux-x64/publish/. /opt/monitoring-agent/
sudo install -m 0644 Websitestatus/deploy/systemd/monitoring-agent.service /etc/systemd/system/monitoring-agent.service
```

Create `/etc/monitoring-agent/enrollment-token` through your secret-provisioning
tool, owned by `monitoring-agent` with mode `0600`. The unit creates a private
state directory for the saved credential. Then start the service:

```sh
sudo systemctl daemon-reload
sudo systemctl enable --now monitoring-agent
```

Use `linux-arm64` for ARM64 servers. Install the .NET 10 runtime on the server
for a framework-dependent deployment.

## Tests

Run the agent collector and credential-storage tests:

```powershell
dotnet test .\Websitestatus\Tests\Websitestatus.Tests.csproj
```

Run the API enrollment and credential lifecycle tests:

```powershell
dotnet test .\Monitoring.Platform.Api.Tests\Monitoring.Platform.Api.Tests.csproj
```

The API tests target .NET 11 because the available environment does not have
the .NET 10 ASP.NET Core runtime installed.

## SignalR dashboard and Angular client

The Angular dashboard lives in `Monitoring.Dashboard`. It uses the versioned
HTTP API for server lists, latest samples, the latest 100 history samples, and
alert acknowledgment. It connects to `/hubs/monitoring` for live updates and
subscribes only to the selected server. SignalR's default transport negotiation
uses WebSockets when possible and falls back to supported transports.

The hub sends:

| SignalR event | Payload | Delivery behavior |
|---|---|---|
| `ReceiveServerMetrics` | Latest `TelemetrySampleResponse` | Coalesced to at most one sample per server per second |
| `ReceiveServerStatus` | Health or connectivity change | Sent only to subscribers of that server |
| `ReceiveAlert` | Persisted alert trigger | Sent only to subscribers of that server |
| `ResolveAlert` | Persisted alert resolution | Sent only to subscribers of that server |

Hub connections and dashboard HTTP requests use Entra ID access tokens. The
API validates the token issuer and audience and requires the delegated scope
`access_as_user` by default. Existing `X-Management-Key` clients remain
supported; never put that server-side key in Angular. Scoped dashboard tokens
can read server, telemetry, and alert data and acknowledge alerts. Creating or
changing alert rules remains management-key only. Dashboard OIDC and
SignalR are disabled until both authority and audience are configured, so the
API can still run locally without Entra settings.

Register an API app in Entra ID, expose a delegated API scope named
`access_as_user`, and register an SPA client with the redirect URI
`http://localhost:4200`. In the API app configuration, set the API audience to
the app's Application ID URI (commonly `api://<API_CLIENT_ID>`). Configure
these non-secret values in the API process environment:

```powershell
$env:Authentication__Authority = "https://login.microsoftonline.com/<TENANT_ID>/v2.0"
$env:Authentication__Audience = "api://<API_CLIENT_ID>"
$env:Authentication__RequiredScope = "access_as_user"
$env:Dashboard__AllowedOrigins__0 = "http://localhost:4200"
```

In `Monitoring.Dashboard/src/environments/environment.ts`, replace the
placeholder authority, SPA client ID, and API scope with the same Entra tenant,
SPA application ID, and `api://<API_CLIENT_ID>/access_as_user` scope. These
client IDs and URLs are public identifiers, not secrets. Do not add a client
secret to the SPA.

Run the API from the solution directory with its normal SQLite Development
configuration, then start the dashboard in another terminal:

```powershell
Set-Location .\Monitoring.Dashboard
npm ci
npm start
```

Open `http://localhost:4200`, sign in, and select a server. An authenticated
dashboard user can see all registered servers; this is a single-tenant
visibility model because the current database has no tenant/server ownership
mapping. Add a tenant authorization model before using this setup for
cross-tenant isolation. Serve both API and dashboard over HTTPS in production
and configure exact dashboard origins under `Dashboard:AllowedOrigins`.

Live metric updates are intentionally coalesced rather than broadcasting every
raw sample to every connected dashboard. Alert lifecycle events are read from
persisted storage and routed to per-server groups. SignalR notifications are
not a durable client queue; the dashboard reloads state through HTTP after
sign-in, and again after reconnect when the user selects a server. This setup
targets a single API instance and does not configure a SignalR backplane.
