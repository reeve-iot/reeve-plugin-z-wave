#!/usr/bin/env node

import { existsSync, readFileSync } from "node:fs";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

const NO_NOTICE_REQUIRED = new Set(["node", "modules", "napi", "unicode", "cldr", "tz", "sqlite"]);
const LICENCE_HEADER = new Map([["ares", "c-ares"], ["uv", "libuv"], ["icu", "ICU"], ["lief", "LIEF"]]);

export function uncoveredComponents(componentNames, licenceText, bundledDirectory) {
  const headers = new Set(
    [...licenceText.matchAll(/^- (.+?), located at /gm)].map((match) => match[1].toLowerCase()),
  );
  return componentNames.filter((name) => {
    if (NO_NOTICE_REQUIRED.has(name)) return false;
    if (headers.has((LICENCE_HEADER.get(name) ?? name).toLowerCase())) return false;
    return !existsSync(join(bundledDirectory, `${name}.txt`));
  });
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [licenceFile, bundledDirectory] = process.argv.slice(2);
  if (!licenceFile || !bundledDirectory) {
    console.error("usage: node-licences.mjs <node LICENSE file> <node-bundled directory>");
    process.exit(2);
  }
  const uncovered = uncoveredComponents(Object.keys(process.versions), readFileSync(licenceFile, "utf8"), bundledDirectory);
  if (uncovered.length > 0) {
    console.error(`Node.js ${process.versions.node} is built with ${uncovered.join(", ")}, which neither ${licenceFile} nor ${bundledDirectory} carries a licence text for.`);
    process.exit(1);
  }
  console.log(`Every component built into Node.js ${process.versions.node} has a licence text.`);
}
