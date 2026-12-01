// Starts `next dev` against a chosen backend. The browser stays same-origin either way: the dev
// server forwards /api/* to the target (next.config.ts rewrites, dev only).
//
//   npm run dev:prod-api    the deployed backend, DEV_API_PROXY_TARGET from .env.local
//   npm run dev:local-api   the local Functions host (default http://localhost:7071, Azurite)
//
// The sign-in is the same in both modes; .env.local's NEXT_PUBLIC_* values are not touched.
import { spawn } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { createRequire } from "node:module";
import net from "node:net";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { parseEnv } from "node:util";

const webDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const envFile = path.join(webDir, ".env.local");
const [mode, ...nextArgs] = process.argv.slice(2);

function fail(message) {
  console.error(`\n${message}\n`);
  process.exit(1);
}

if (!existsSync(envFile)) {
  fail("Missing .env.local - copy .env.example to .env.local and fill in the values.");
}
const fileEnv = parseEnv(readFileSync(envFile, "utf8"));
const isLocal = (url) => /^https?:\/\/(localhost|127\.0\.0\.1)(:|\/|$)/i.test(url);

let target;
if (mode === "prod-api") {
  target = fileEnv.DEV_API_PROXY_TARGET;
  if (!target || isLocal(target)) {
    fail("DEV_API_PROXY_TARGET in .env.local must be the deployed API URL for dev:prod-api.");
  }
  console.log(`\n  API: PRODUCTION backend ${target}\n  Every write changes live data.\n`);
} else if (mode === "local-api") {
  target = fileEnv.DEV_API_PROXY_TARGET_LOCAL || "http://localhost:7071";
  const { hostname, port } = new URL(target);
  const reachable = await new Promise((resolve) => {
    const socket = net.connect({ host: hostname, port: Number(port) || 80 });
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
  console.log(`\n  API: LOCAL backend ${target} (Azurite)`);
  if (!reachable) {
    console.log("  Not reachable yet - start it with: npm --prefix tools/local-dev run backend");
  }
  console.log("");
} else {
  fail("Usage: node scripts/dev-server.mjs <prod-api|local-api> [next dev options]");
}

const nextBin = createRequire(import.meta.url).resolve("next/dist/bin/next");
const child = spawn(process.execPath, [nextBin, "dev", ...nextArgs], {
  cwd: webDir,
  stdio: "inherit",
  // An already-set variable wins over .env.local inside next, so this overrides the file's target.
  // NEXT_PUBLIC_DEV_BACKEND drives the badge in the top navigation (components/DevBackendBadge.tsx).
  env: { ...process.env, DEV_API_PROXY_TARGET: target, NEXT_PUBLIC_DEV_BACKEND: mode === "prod-api" ? "production" : "local" },
});
child.on("exit", (code) => process.exit(code ?? 0));
