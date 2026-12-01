// Starts the Azurite storage emulator (blob 10000, queue 10001, table 10002) with its data under
// <repo>/.local/azurite, so a local backend run never touches cloud storage. Stop with Ctrl+C;
// delete .local/azurite for an empty start.
import { spawn } from "node:child_process";
import { mkdirSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const dataDir = path.resolve(here, "../../.local/azurite");
mkdirSync(dataDir, { recursive: true });

const bin = path.join(here, "node_modules", ".bin", process.platform === "win32" ? "azurite.cmd" : "azurite");
// --skipApiVersionCheck: the backend's Azure SDK can be newer than the emulator's declared API version.
// --disableTelemetry: Azurite otherwise sends usage telemetry to Microsoft by default; a CLI flag is its only switch.
const args = ["--location", dataDir, "--skipApiVersionCheck", "--silent", "--disableTelemetry"];

console.log(`Azurite: data in ${dataDir} (blob 10000, queue 10001, table 10002). Ctrl+C stops it.`);
const child = spawn(bin, args, { stdio: "inherit", shell: process.platform === "win32" });
child.on("exit", (code) => process.exit(code ?? 0));
