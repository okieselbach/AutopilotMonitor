// Seeds the one thing an empty backend cannot create through the product: the first Global Admin
// and its identity binding. Everything else (tenants, members, groups) is then created through the
// local portal, so the real grant paths run. Writes to Azurite only - the connection is fixed to the
// emulator and cannot be pointed elsewhere.
//
//   npm --prefix tools/local-dev run seed -- --ga <upn> --tenant <home-tenant-id> [--object-id <oid>]
//
// Idempotent: an existing row is left untouched.
import { TableClient } from "@azure/data-tables";

const EMULATOR = "UseDevelopmentStorage=true";
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

function fail(message) {
  console.error(`\n${message}\n`);
  process.exit(1);
}

function arg(name) {
  const index = process.argv.indexOf(`--${name}`);
  return index > 0 ? process.argv[index + 1]?.trim().toLowerCase() : undefined;
}

const upn = arg("ga");
const tenantId = arg("tenant");
const objectId = arg("object-id");
if (!upn || !upn.includes("@")) fail("--ga <upn> is required.");
if (!tenantId || !GUID.test(tenantId)) fail("--tenant <home-tenant-id> must be a GUID.");
if (objectId !== undefined && !GUID.test(objectId)) fail("--object-id must be a GUID.");

function client(table) {
  return TableClient.fromConnectionString(EMULATOR, table, { allowInsecureConnection: true });
}

async function ensureTable(tableClient) {
  try {
    await tableClient.createTable();
  } catch (error) {
    if (error.statusCode !== 409) throw error;
  }
}

async function insertOnce(table, entity) {
  const tableClient = client(table);
  await ensureTable(tableClient);
  try {
    await tableClient.createEntity(entity);
    console.log(`  created ${table}/${entity.partitionKey}/${entity.rowKey}`);
  } catch (error) {
    if (error.statusCode !== 409) throw error;
    console.log(`  exists  ${table}/${entity.partitionKey}/${entity.rowKey} (left untouched)`);
  }
}

const now = new Date();
try {
  console.log("Seeding Azurite:");
  await insertOnce("GlobalAdmins", {
    partitionKey: "GlobalAdmins",
    rowKey: upn,
    Upn: upn,
    IsEnabled: true,
    AddedDate: now,
    AddedBy: "local-seed",
    Role: "GlobalAdmin",
  });
  await insertOnce("AdminIdentityBindings", {
    partitionKey: "Bindings",
    rowKey: upn,
    Upn: upn,
    TenantId: tenantId,
    ObjectId: objectId ?? "",
    BoundBy: "local-seed",
    BoundDate: now,
    ...(objectId ? { ObjectIdPinnedDate: now } : {}),
  });
} catch (error) {
  if (error.code === "ECONNREFUSED" || error.cause?.code === "ECONNREFUSED") {
    fail("Azurite is not running. Start it first: npm --prefix tools/local-dev run azurite");
  }
  throw error;
}

console.log(`\nDone. Sign in to the local portal as ${upn}; that account is Global Admin there.`);
