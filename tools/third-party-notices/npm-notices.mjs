#!/usr/bin/env node

import { createHash } from "node:crypto";
import { existsSync, readFileSync, readdirSync, statSync, writeFileSync } from "node:fs";
import { basename, dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const LICENCE_TEXTS = join(dirname(fileURLToPath(import.meta.url)), "licenses");
const NOTICE_FILE = /^(licen[cs]e|copying|notice|third-?party-?notices?)([.-][a-z0-9.-]*)?$/i;
const LICENCE_FILE = /^(licen[cs]e|copying)/i;
const LICENCES_NEEDING_COPYRIGHT = new Set(["MIT", "BSD-2-Clause", "BSD-3-Clause", "ISC"]);
const SPDX_OPERATORS = new Set(["AND", "OR", "WITH"]);

const ZWAVE_JS_MONOREPO = { licenceFile: "zwave-js.txt" };
const SUPPLEMENTS = new Map([
  ...["zwave-js", "@zwave-js/cc", "@zwave-js/config", "@zwave-js/core", "@zwave-js/host", "@zwave-js/nvmedit",
    "@zwave-js/serial", "@zwave-js/shared", "@zwave-js/testing"].map((name) => [name, ZWAVE_JS_MONOREPO]),
  ["esrecurse", { licenceFile: "esrecurse.txt" }],
  ["imurmurhash", { licenceFile: "imurmurhash.txt" }],
  ["natural-compare", { copyright: "Copyright (c) 2012-2015 Lauri Rooden <lauri@rooden.ee>" }],
  ["mdns-server", { copyright: "Bryan Nielsen, the package author; the package states no copyright notice" }],
]);

function byCodePoint(a, b) {
  return a < b ? -1 : a > b ? 1 : 0;
}

function installedPackages(root) {
  const found = [];
  const visit = (nodeModules) => {
    if (!existsSync(nodeModules)) return;
    for (const entry of readdirSync(nodeModules).sort(byCodePoint)) {
      if (entry.startsWith(".")) continue;
      const path = join(nodeModules, entry);
      if (entry.startsWith("@")) {
        for (const scoped of readdirSync(path).sort(byCodePoint)) inspect(join(path, scoped));
      } else {
        inspect(path);
      }
    }
  };
  const inspect = (directory) => {
    if (!statSync(directory).isDirectory()) return;
    if (!existsSync(join(directory, "package.json"))) {
      throw new Error(`${directory} is installed but has no package.json to name its licence.`);
    }
    found.push(directory);
    visit(join(directory, "node_modules"));
  };
  visit(join(root, "node_modules"));
  return found;
}

function licenceOf(pkg) {
  if (typeof pkg.license === "string") return pkg.license;
  if (pkg.license?.type) return pkg.license.type;
  return (pkg.licenses ?? []).map((l) => l.type).filter(Boolean).join(" OR ");
}

function sourceOf(pkg) {
  const repository = typeof pkg.repository === "string" ? pkg.repository : pkg.repository?.url;
  return (pkg.homepage ?? repository ?? "").replace(/^git\+/, "").replace(/\.git$/, "");
}

function normalise(content) {
  return content.replace(/^﻿/, "").replace(/\r\n?/g, "\n").replace(/^[\n \t]+|[\n \t]+$/g, "");
}

function cell(value) {
  return value.length === 0 ? "—" : value.replace(/\s+/g, " ").replaceAll("|", "\\|");
}

function spdxIds(expression) {
  const tokens = expression.split(/[\s()]+/).filter(Boolean);
  return tokens.filter((token, i) => !SPDX_OPERATORS.has(token.toUpperCase()) && (i === 0 || tokens[i - 1].toUpperCase() !== "WITH"));
}

function collect(root) {
  const packages = new Map();
  for (const directory of installedPackages(root)) {
    const pkg = JSON.parse(readFileSync(join(directory, "package.json"), "utf8"));
    const name = pkg.name ?? basename(directory);
    const key = `${name}@${pkg.version ?? ""}`;
    if (!packages.has(key)) {
      packages.set(key, { name, version: pkg.version ?? "", licence: licenceOf(pkg), source: sourceOf(pkg), directory });
    }
  }
  return [...packages.values()].sort((a, b) => byCodePoint(a.name, b.name) || byCodePoint(a.version, b.version));
}

function render(artefact, root) {
  const texts = new Map();
  const problems = [];
  const addText = (title, content, user, template) => {
    const normalised = normalise(content);
    const key = createHash("sha256").update(normalised).digest("hex");
    const text = texts.get(key) ?? { title, content: normalised, users: new Set(), template };
    text.users.add(user);
    texts.set(key, text);
  };

  const rows = [];
  for (const pkg of collect(root)) {
    const label = `${pkg.name} ${pkg.version}`;
    const supplement = SUPPLEMENTS.get(pkg.name) ?? {};
    const files = readdirSync(pkg.directory).filter((f) => NOTICE_FILE.test(f)).sort(byCodePoint);
    for (const file of files) addText(`${label}: ${file}`, readFileSync(join(pkg.directory, file), "utf8"), label, false);
    if (supplement.licenceFile) {
      addText(`${label}: ${supplement.licenceFile}`, readFileSync(join(LICENCE_TEXTS, supplement.licenceFile), "utf8"), label, false);
    }
    const copyright = supplement.copyright ?? "";
    const ids = spdxIds(pkg.licence);
    const licenceFiles = files.filter((f) => LICENCE_FILE.test(f));
    const checkId = (id) => {
      const template = join(LICENCE_TEXTS, `${id}.txt`);
      if (copyright.length === 0 && LICENCES_NEEDING_COPYRIGHT.has(id)) {
        problems.push(`${label} is licensed '${pkg.licence}', carries no licence file for '${id}' and states no copyright notice, which '${id}' requires`);
      } else if (!existsSync(template)) {
        problems.push(`${label} is licensed '${pkg.licence}', carries no licence file for '${id}', and ${LICENCE_TEXTS} has no text for '${id}'`);
      } else {
        addText(id, readFileSync(template, "utf8"), label, true);
      }
    };
    if (!supplement.licenceFile && licenceFiles.length === 0) {
      if (ids.length === 0) problems.push(`${label} carries no licence file and states no SPDX licence`);
      for (const id of ids) checkId(id);
    } else if (!supplement.licenceFile && /\bAND\b/i.test(pkg.licence)) {
      const fileNames = licenceFiles.map((f) => f.toLowerCase());
      const fileContents = licenceFiles.map((f) => readFileSync(join(pkg.directory, f), "utf8").toLowerCase());
      for (const id of ids) {
        const needle = id.toLowerCase();
        if (!fileNames.some((n) => n.includes(needle)) && !fileContents.some((c) => c.includes(needle))) checkId(id);
      }
    }
    rows.push(`| ${cell(pkg.name)} | ${cell(pkg.version)} | ${cell(pkg.licence)} | ${cell(copyright)} | ${cell(pkg.source)} |`);
  }

  if (problems.length > 0) {
    throw new Error(`Third-party notices: ${problems.join("; ")}. Give each one an entry in SUPPLEMENTS in tools/third-party-notices/npm-notices.mjs.`);
  }

  const lines = [
    `# Third-party notices: ${artefact}`,
    "",
    `The build generates this file from the npm packages installed in ${artefact}. Each package is listed with its`,
    "licence, and every distinct licence or notice text those packages carry is reproduced once below, with the",
    "packages it applies to. Reeve itself is under the MIT licence.",
    "",
    "## Packages",
    "",
    "| Package | Version | Licence | Copyright | Source |",
    "| --- | --- | --- | --- | --- |",
    ...rows,
    "",
    "## Licence and notice texts",
  ];
  for (const text of [...texts.values()].sort((a, b) => byCodePoint(a.title.toLowerCase(), b.title.toLowerCase()))) {
    const fence = "~".repeat(Math.max(3, Math.max(0, ...(text.content.match(/~+/g) ?? []).map((run) => run.length)) + 1));
    lines.push("", `### ${text.title}`, "", `Applies to: ${[...text.users].sort(byCodePoint).join(", ")}`, "");
    if (text.template) {
      lines.push("These packages state this licence by its SPDX identifier and carry no copy of it. The copyright notice of each one is in its row of the table above.", "");
    }
    lines.push(`${fence}text`, text.content, fence);
  }
  return `${lines.join("\n")}\n`;
}

const [root, artefact, output] = process.argv.slice(2);
if (!root || !artefact || !output) {
  console.error("usage: npm-notices.mjs <install directory> <artefact name> <output file>");
  process.exit(2);
}
try {
  writeFileSync(output, render(artefact, root));
  console.log(`Wrote ${output}`);
} catch (error) {
  console.error(error.message);
  process.exit(1);
}
