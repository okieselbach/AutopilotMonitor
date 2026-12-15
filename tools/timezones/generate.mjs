#!/usr/bin/env node
/**
 * Windows time zone map generator.
 *
 * Rebuilds src/Agent/AutopilotMonitor.Agent.V2.Core/Monitoring/Transport/WindowsZoneMap.generated.cs
 * (IANA time zone id → Windows time zone id) from Unicode CLDR. The map is never edited by hand:
 * a wrong or missing entry is fixed here and regenerated.
 *
 *   node tools/timezones/generate.mjs [--cldr <release>] [--cache-dir DIR] [--check]
 *
 *   --cldr <release>  CLDR release to read, as in the tag "release-<release>" (default: CLDR_RELEASE).
 *   --cache-dir DIR   read/write the fetched XML files in DIR (offline reruns).
 *   --check           do not write; exit 1 when the committed file differs from the output.
 *
 * Sources:
 *   common/supplemental/windowsZones.xml  every mapZone row: each IANA id in "type" → "other".
 *   common/bcp47/timezone.xml             alias lists. windowsZones.xml names a zone by its CLDR
 *                                         canonical id, which is often the old IANA name
 *                                         (America/Indianapolis, Asia/Calcutta), while geo providers
 *                                         send the current one (America/Indiana/Indianapolis,
 *                                         Asia/Kolkata). Every id of an alias list gets the Windows
 *                                         zone of the list's mapped ids.
 *
 * The run fails on a conflict (one IANA id, two Windows zones), on two ids that differ only in
 * case (the agent's dictionary ignores case and would throw when the type loads) and when the map
 * shrinks below MIN_ENTRIES (a reshaped source file must not silently empty the map).
 */
import { readFileSync, writeFileSync, existsSync, mkdirSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const CLDR_RELEASE = "49";
const MIN_ENTRIES = 450;

const HERE = path.dirname(fileURLToPath(import.meta.url));
const REPO_ROOT = path.resolve(HERE, "..", "..");
const TARGET = path.join(
  REPO_ROOT, "src", "Agent", "AutopilotMonitor.Agent.V2.Core", "Monitoring", "Transport", "WindowsZoneMap.generated.cs");

const args = process.argv.slice(2);
const argValue = (name) => (args.includes(name) ? args[args.indexOf(name) + 1] : undefined);
const release = argValue("--cldr") ?? CLDR_RELEASE;
const cacheDir = argValue("--cache-dir");
const checkOnly = args.includes("--check");

async function fetchCldrFile(relativePath) {
  const cacheFile = cacheDir ? path.join(cacheDir, `cldr-${release}-${path.basename(relativePath)}`) : undefined;
  if (cacheFile && existsSync(cacheFile)) return readFileSync(cacheFile, "utf8");

  const url = `https://raw.githubusercontent.com/unicode-org/cldr/release-${release}/${relativePath}`;
  const response = await fetch(url);
  if (!response.ok) throw new Error(`GET ${url} failed: HTTP ${response.status}`);
  const text = await response.text();
  if (cacheFile) {
    mkdirSync(cacheDir, { recursive: true });
    writeFileSync(cacheFile, text);
  }
  return text;
}

/** Attributes of every self-closing <tag .../> element, in document order. */
function elements(xml, tag) {
  const result = [];
  for (const match of xml.matchAll(new RegExp(`<${tag}\\s([^>]*?)/>`, "g"))) {
    const attrs = {};
    for (const [, name, value] of match[1].matchAll(/([\w-]+)="([^"]*)"/g)) attrs[name] = value;
    result.push(attrs);
  }
  return result;
}

const ids = (list) => list.trim().split(/\s+/).filter(Boolean);

function buildMap(windowsZonesXml, bcp47Xml) {
  const map = new Map();
  const errors = [];

  const mapZones = elements(windowsZonesXml, "mapZone");
  for (const zone of mapZones) {
    for (const id of ids(zone.type ?? "")) {
      const known = map.get(id);
      if (known && known !== zone.other) errors.push(`${id}: "${known}" and "${zone.other}" in windowsZones.xml`);
      else map.set(id, zone.other);
    }
  }
  const direct = map.size;

  const unmapped = [];
  for (const type of elements(bcp47Xml, "type")) {
    if (!type.alias) continue; // deprecated types carry no alias: their ids moved to the preferred type
    const aliases = ids(type.alias);
    if (type.iana && !aliases.includes(type.iana)) aliases.push(type.iana);
    const zones = [...new Set(aliases.filter((id) => map.has(id)).map((id) => map.get(id)))];
    if (zones.length > 1) {
      errors.push(`${type.name}: aliases map to ${zones.map((z) => `"${z}"`).join(" and ")}`);
      continue;
    }
    if (zones.length === 0) {
      unmapped.push(aliases[0]);
      continue;
    }
    for (const id of aliases) if (!map.has(id)) map.set(id, zones[0]);
  }

  const byLowerCase = new Map();
  for (const id of map.keys()) {
    const other = byLowerCase.get(id.toLowerCase());
    if (other) errors.push(`${id} and ${other} differ only in case`);
    byLowerCase.set(id.toLowerCase(), id);
  }
  for (const [id, zone] of map) {
    if (/["\\]/.test(id + zone)) errors.push(`${id} → ${zone}: quote or backslash`);
  }
  if (map.size < MIN_ENTRIES) errors.push(`only ${map.size} entries (expected at least ${MIN_ENTRIES})`);

  return { map, direct, unmapped, errors };
}

function render(map, windowsZonesXml) {
  const otherVersion = /otherVersion="([^"]+)"/.exec(windowsZonesXml)?.[1] ?? "unknown";
  const rows = [...map.entries()]
    .sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))
    .map(([id, zone]) => `            { "${id}", "${zone}" },`);
  return [
    "// <auto-generated>",
    `//   Generated by tools/timezones/generate.mjs from Unicode CLDR ${release}: windowsZones.xml`,
    `//   (Windows zone data ${otherVersion}) and the alias lists of bcp47/timezone.xml.`,
    "//   Do not edit by hand: change the generator and run it again.",
    "// </auto-generated>",
    "using System;",
    "using System.Collections.Generic;",
    "",
    "namespace AutopilotMonitor.Agent.V2.Core.Monitoring.Transport",
    "{",
    "    internal static class WindowsZoneMap",
    "    {",
    "        /// <summary>IANA time zone id, under every name CLDR lists for it, to Windows time zone id.</summary>",
    "        internal static readonly Dictionary<string, string> IanaToWindows = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)",
    "        {",
    ...rows,
    "        };",
    "    }",
    "}",
    "",
  ].join("\n");
}

const windowsZonesXml = await fetchCldrFile("common/supplemental/windowsZones.xml");
const bcp47Xml = await fetchCldrFile("common/bcp47/timezone.xml");
const { map, direct, unmapped, errors } = buildMap(windowsZonesXml, bcp47Xml);

if (errors.length) {
  console.error(`CLDR ${release}: ${errors.length} problem(s):\n  ${errors.join("\n  ")}`);
  process.exit(1);
}

const output = render(map, windowsZonesXml);
console.error(
  `CLDR ${release}: ${map.size} IANA ids (${direct} from windowsZones.xml, ${map.size - direct} through aliases); ` +
  `${unmapped.length} zones without a Windows zone: ${unmapped.join(", ")}`);

if (checkOnly) {
  const committed = existsSync(TARGET) ? readFileSync(TARGET, "utf8") : "";
  if (committed !== output) {
    console.error(`${path.relative(REPO_ROOT, TARGET)} differs from the generator output: run without --check.`);
    process.exit(1);
  }
  console.error("Committed map matches the generator output.");
} else {
  writeFileSync(TARGET, output);
  console.error(`Wrote ${path.relative(REPO_ROOT, TARGET)}`);
}
