// El esquema del backend es el único catálogo editable. Usar --check en CI multi-repo.
import { readFileSync, writeFileSync } from "node:fs";
import { resolve } from "node:path";
import { parseArgs } from "node:util";
import { createHash } from "node:crypto";

const { values } = parseArgs({ options: {
  ai: { type: "string" }, app: { type: "string" }, check: { type: "boolean" },
  fingerprint: { type: "boolean" }
} });
const schema = JSON.parse(readFileSync(new URL("../docs/contracts/vita-pilot-v1.schema.json", import.meta.url), "utf8"));
const catalog = Object.fromEntries(schema.items.oneOf.map(({properties: p}) => [p.type.const, p.target.enum]));
if (Object.keys(catalog).length !== schema.items.oneOf.length || schema.maxContains !== 1)
  throw new Error("Contrato ambiguo o incompatible con la confirmación individual.");
const snapshot = JSON.stringify({schema: schema.$id, maxSteps: schema.maxItems, catalog}, null, 2) + "\n";
if (values.fingerprint) {
  console.log(createHash("sha256").update(snapshot).digest("hex"));
  process.exit(0);
}
if (!values.ai || !values.app) throw new Error("Indica --ai y --app con las raíces de ambos repos.");
for (const file of [resolve(values.ai, "app/vita/pilot-catalog.json"),
  resolve(values.app, "src/features/wellness/vita/pilot-catalog.json")]) {
  if (!values.check) writeFileSync(file, snapshot);
  if (readFileSync(file, "utf8").replaceAll("\r\n", "\n") !== snapshot)
    throw new Error("Catálogo desactualizado en " + file);
}
console.log("Paridad del catálogo v1 verificada en AI y Antares.");
