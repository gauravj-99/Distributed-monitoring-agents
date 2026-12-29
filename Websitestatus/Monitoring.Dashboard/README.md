# Monitoring Dashboard

Angular dashboard for the Monitoring Platform API. It loads servers, recent
telemetry history, and active alerts through HTTP, and listens for live
per-server metrics, status, and alert lifecycle events through SignalR.

## Entra configuration

Register an API app and an SPA app in Microsoft Entra ID. Expose a delegated
API scope named `access_as_user` and add `http://localhost:4200` as the SPA
redirect URI. Set these public values in `src/environments/environment.ts`:

- `authority`: `https://login.microsoftonline.com/<TENANT_ID>`
- `clientId`: the SPA application (client) ID
- `apiScope`: `api://<API_CLIENT_ID>/access_as_user`
- `apiBaseUrl` and `hubUrl`: the HTTPS API origin and routes

In the API process, configure the matching issuer and audience:

```powershell
$env:Authentication__Authority = "https://login.microsoftonline.com/<TENANT_ID>/v2.0"
$env:Authentication__Audience = "api://<API_CLIENT_ID>"
$env:Authentication__RequiredScope = "access_as_user"
$env:Dashboard__AllowedOrigins__0 = "http://localhost:4200"
```

The API enables OIDC and SignalR only when both `Authentication:Authority` and
`Authentication:Audience` are set. Use an exact origin allowlist. The current
single-tenant dashboard allows every authenticated user with the required
scope to see all registered servers. Do not put `Platform__ManagementApiKey`
or any client secret in this application.

## Run locally

From the solution directory:

```powershell
dotnet run --project .\Monitoring.Platform.Api\Monitoring.Platform.Api.csproj
```

In another terminal:

```powershell
Set-Location .\Monitoring.Dashboard
npm ci
npm start
```

Open `http://localhost:4200`. With placeholder Entra settings the dashboard
shows a configuration notice and does not attempt sign-in.

The SignalR client negotiates transports, uses automatic reconnect, and joins a
group only for the selected server. The server coalesces telemetry pushes to
one latest sample per server per second. Dashboard state is reloaded over HTTP
after sign-in; SignalR events are not a durable notification queue.

## Build

```powershell
npm run build
```
