// Starts the Functions backend locally on port 7071 against Azurite. Refuses to start unless every
// storage setting in local.settings.json points at the emulator and SignalR at localhost: a local run
// against production storage would write live data with whatever identity the developer's machine
// holds, and one on the production SignalR service would push into production users' hubs.
import { spawn, spawnSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import { existsSync, readFileSync } from "node:fs";
import net from "node:net";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const functionsDir = path.resolve(here, "../../src/Backend/AutopilotMonitor.Functions");
const settingsPath = path.join(functionsDir, "local.settings.json");
const isWindows = process.platform === "win32";

function fail(message) {
  console.error(`\n${message}\n`);
  process.exit(1);
}

if (!existsSync(settingsPath)) {
  fail(
    `Missing ${settingsPath}.\n` +
      "Copy local.settings.json.template next to it, fill in EntraId:ClientId (see tools/local-dev/README.md) and start again.",
  );
}

const values = JSON.parse(readFileSync(settingsPath, "utf8")).Values ?? {};
const storageKeys = ["AzureWebJobsStorage", "AzureTableStorageConnectionString", "AzureBlobStorageConnectionString", "DataStorage"];
const isEmulator = (value) =>
  typeof value === "string" &&
  (value.trim() === "UseDevelopmentStorage=true" || /(127\.0\.0\.1|localhost)/i.test(value));

const problems = [];
if (values.AzureStorageAccountName) {
  problems.push("AzureStorageAccountName is set: the backend would use a cloud storage account with your Azure login.");
}
for (const key of storageKeys) {
  if (!isEmulator(values[key])) problems.push(`${key} does not point at Azurite (expected UseDevelopmentStorage=true).`);
}
for (const key of Object.keys(values)) {
  if (/__(queueServiceUri|tableServiceUri|blobServiceUri|serviceUri|accountName)$/i.test(key)) {
    problems.push(`${key} is an identity-based cloud connection.`);
  }
}
const signalR = values.AzureSignalRConnectionString ?? "";
if (!/Endpoint=https?:\/\/(localhost|127\.0\.0\.1)(;|:|\/|$)/i.test(signalR)) {
  problems.push(
    "AzureSignalRConnectionString must point at localhost (the SignalR emulator default from the template): " +
      "a local host on the production SignalR service would push into the hubs production users listen on.",
  );
}
if (!values["EntraId:ClientId"]) {
  problems.push("EntraId:ClientId is empty: no sign-in token would be accepted (see tools/local-dev/README.md).");
}
if (problems.length > 0) {
  fail(`Refusing to start the local backend:\n- ${problems.join("\n- ")}`);
}

const funcBinary = path.join(here, "node_modules", "azure-functions-core-tools", "bin", isWindows ? "func.exe" : "func");
if (!existsSync(funcBinary)) {
  fail(
    "Azure Functions Core Tools are not unpacked yet.\n" +
      "Run `npm --prefix tools/local-dev ci`, then follow \"Core Tools did not unpack\" in tools/local-dev/README.md.",
  );
}

const azuriteUp = await new Promise((resolve) => {
  const socket = net.connect({ host: "127.0.0.1", port: 10002 });
  socket.setTimeout(1000);
  socket.once("connect", () => {
    socket.destroy();
    resolve(true);
  });
  socket.once("timeout", () => {
    socket.destroy();
    resolve(false);
  });
  socket.once("error", () => resolve(false));
});
if (!azuriteUp) {
  fail("Azurite is not running on 127.0.0.1:10002. Start it first: npm --prefix tools/local-dev run azurite");
}

// Build the way the solution gates do and start the host from that output without a second build:
// `func start` builds into one shared --output folder, where MSBuild resolves package versions
// differently from the regular build and can fail on a version split the regular build accepts.
const build = spawnSync("dotnet", ["build", path.join(functionsDir, "AutopilotMonitor.Functions.csproj"), "--nologo", "-v", "quiet"], {
  stdio: "inherit",
  shell: isWindows,
});
if (build.status !== 0) {
  fail("The backend build failed (see above).");
}
const outputDir = path.join(functionsDir, "bin", "Debug", "net10.0");
if (!existsSync(path.join(outputDir, "functions.metadata"))) {
  fail(`No build output in ${outputDir}.`);
}

// A local host is the whole backend. Without a role it is the production app that leaves the queue
// polling workers to the app for devices: no deletion, offboarding or manual backup would ever run.
// The environment wins over local.settings.json in the Core Tools, so the default is set only where
// neither names a role.
const role = process.env.BackendRole ?? values.BackendRole ?? "standalone";
// Paged routes and the download and invitation tickets sign with this key and answer 500 without
// it, and the settings template carries none. A run without one gets a fresh random key: tokens
// from an earlier run then no longer open, which locally only means paging from the start again.
const signingKey =
  process.env.PaginationTokenSigningKey ?? values.PaginationTokenSigningKey ?? randomBytes(32).toString("base64");
const env = { ...process.env, BackendRole: role, PaginationTokenSigningKey: signingKey };

console.log(`Local backend on http://localhost:7071 against Azurite (BackendRole "${role}"). Ctrl+C stops it.`);
const funcCmd = path.join(here, "node_modules", ".bin", isWindows ? "func.cmd" : "func");
const child = spawn(funcCmd, ["host", "start", "--port", "7071"], { cwd: outputDir, env, stdio: "inherit", shell: isWindows });
child.on("exit", (code) => process.exit(code ?? 0));
