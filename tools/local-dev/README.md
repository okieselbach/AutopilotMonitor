# Local test environment

Run the web on your machine against either a local backend on the Azurite storage emulator or the deployed backend. You pick the mode each time you start the web.

| Mode | Web command (in `src/Web/autopilot-monitor-web`) | Backend | Data |
|---|---|---|---|
| local | `npm run dev:local-api` | Functions host on `http://localhost:7071` | Azurite, never production |
| production | `npm run dev:prod-api` | the deployed backend (`DEV_API_PROXY_TARGET`) | live: every write changes production data |

The sign-in is the same in both modes. The web requests its token for the API app (`NEXT_PUBLIC_ENTRA_API_CLIENT_ID`), and the local backend accepts that audience (`EntraId:ClientId`).

## One-time setup

1. `npm --prefix tools/local-dev ci`. Only the Core Tools install script is allowed to run (`allowScripts` in `package.json`). If `func` later reports a missing binary, see [Core Tools did not unpack](#core-tools-did-not-unpack).
2. Copy `src/Backend/AutopilotMonitor.Functions/local.settings.json.template` to `local.settings.json` in the same folder. Set `EntraId:ClientId` to the API app id, the same value as `NEXT_PUBLIC_ENTRA_API_CLIENT_ID`.
3. In `src/Web/autopilot-monitor-web`, copy `.env.example` to `.env.local` and fill in the values.

## Start the local mode

Three terminals, from the repository root:

1. `npm --prefix tools/local-dev run azurite`
2. `npm --prefix tools/local-dev run backend`
3. `npm --prefix src/Web/autopilot-monitor-web run dev:local-api`

An empty Azurite has no Global Admin. Create one once:

```
npm --prefix tools/local-dev run seed -- --ga <your-upn> --tenant <your-home-tenant-id> [--object-id <your-object-id>]
```

Then sign in at `http://localhost:3000`. Your tenant is onboarded through the product on the first sign-in, the same way as in production. A Global Admin skips the activation step, so approve the tenant under **Global Admin → Tenant Management** before anyone else signs in; the automatic activation of production did not complete in the local setup.

The top navigation shows which backend the web talks to: **Local backend · Azurite** (green) or **Production API** (amber, every change writes live data).

## The role of the local host

`backend` starts the host as the whole backend (`BackendRole=standalone`): every route, the timers, and the workers behind session deletion, tenant offboarding and manual backups. A `BackendRole` from the shell or from `local.settings.json` wins.

The settings template carries `"BackendRole": "standalone"` for a host you start another way (`func start`, a debugger); add the line to a `local.settings.json` copied before the template had it. Without a role the host behaves like the production app that leaves those workers to the app for devices, and a deletion stays queued.

`backend` also gives each run a random `PaginationTokenSigningKey` unless the shell or `local.settings.json` sets one: without a key, paged lists and download links answer 500. A host you start another way needs the key in its environment, for example `export PaginationTokenSigningKey=$(openssl rand -base64 32)`.

## Safety

- `backend` refuses to start unless every storage setting points at Azurite and SignalR at `localhost`. Never set `AzureStorageAccountName` in `local.settings.json`: with it the host uses a cloud storage account through your Azure login.
- `seed` can only write to the emulator.
- Azurite keeps its data in `.local/azurite` (gitignored). Delete that folder for an empty start.

## What is off locally

- **Live updates (SignalR):** The template points at the default address of the Azure SignalR emulator. Without the emulator running, and with the dev Content Security Policy, live updates are off. Pages still work; reload to see new data.
- **Graph-backed features** (device validation, tenant lookups): They need `EntraId:ClientSecret`, which a local setup does not have.
- **Push notifications:** They need VAPID keys, which are optional in the template.
- **Agents:** Devices cannot report to a local backend.
- **Azurite telemetry:** `azurite` starts the emulator with `--disableTelemetry`, so it sends no usage data to Microsoft.

## Core Tools did not unpack

The `azure-functions-core-tools` install script downloads a zip and unpacks it with `extract-zip`, which fails on some Node versions. If `node_modules/azure-functions-core-tools/bin/func` is missing:

```
cd tools/local-dev/node_modules/azure-functions-core-tools
node lib/install.js
unzip -q -o bin/Azure.Functions.Cli.*.zip -d bin && chmod 755 bin/func && rm bin/Azure.Functions.Cli.*.zip
```

On Windows, use `Expand-Archive` instead of `unzip`.

## Why `backend` builds by itself

`backend` runs a regular `dotnet build`, the same build the solution checks use. It then starts the host from that output without a second build. `func start` would build into one shared output folder, where MSBuild can reject a package version split that the regular build accepts.

## Storage tests against Azurite

Backend tests that need real Table Storage behaviour run against the emulator when it listens, and show as skipped
otherwise. With `azurite` running:

```
dotnet test src/Backend/AutopilotMonitor.Functions.Tests --filter Category=Azurite
```

Each test creates tables of its own and drops them, so the data of the local mode stays untouched. CI runs the same
selection in a job with its own emulator.

## After a rebuild or an Azurite restart

The host runs from that build output and keeps its lease in Azurite. Two things leave it broken until it is restarted: building the backend again while it runs (`dotnet build` or `dotnet test` of the backend; it reloads half-way and reports functions that "already exist"), and stopping Azurite (`/api/health` answers 503, "Function host is not running"). Stop `backend` and start it again.

## npm audit

Azurite and the Core Tools pull dependencies with open advisories. npm offers only downgrades to old major versions as fixes. This folder is local tooling: nothing in it ships or runs in CI.
