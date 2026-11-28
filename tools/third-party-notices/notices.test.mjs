import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join } from "node:path";
import { after, test } from "node:test";
import { fileURLToPath } from "node:url";

import { uncoveredComponents } from "./node-licences.mjs";

const HERE = dirname(fileURLToPath(import.meta.url));
const roots = [];
after(() => roots.forEach((root) => rmSync(root, { recursive: true, force: true })));

function install(packages) {
  const root = mkdtempSync(join(tmpdir(), "notices-"));
  roots.push(root);
  for (const [name, { manifest, files = {} }] of Object.entries(packages)) {
    const directory = join(root, "node_modules", name);
    mkdirSync(directory, { recursive: true });
    writeFileSync(join(directory, "package.json"), JSON.stringify({ name, version: "1.0.0", ...manifest }));
    for (const [file, content] of Object.entries(files)) writeFileSync(join(directory, file), content);
  }
  return root;
}

function generate(root) {
  const output = join(root, "notices.md");
  const run = spawnSync(process.execPath, [join(HERE, "npm-notices.mjs"), root, "the fixture", output], { encoding: "utf8" });
  return { status: run.status, stderr: run.stderr, output: run.status === 0 ? readFileSync(output, "utf8") : "" };
}

const MIT_TEXT = "MIT License\n\nCopyright (c) 2020 Someone\n\nPermission is hereby granted, free of charge, to any person.\n";

test("a package with a licence file and a copyright is listed with its text", () => {
  const result = generate(install({ good: { manifest: { license: "MIT" }, files: { LICENSE: MIT_TEXT } } }));
  assert.equal(result.status, 0);
  assert.match(result.output, /\| good \| 1\.0\.0 \| MIT \|/);
  assert.match(result.output, /Copyright \(c\) 2020 Someone/);
});

test("a package with no licence file and no SPDX licence fails the build", () => {
  const result = generate(install({ bare: { manifest: {} } }));
  assert.equal(result.status, 1);
  assert.match(result.stderr, /bare 1\.0\.0 carries no licence file and states no SPDX licence/);
});

test("an MIT package with no licence file and no copyright fails the build", () => {
  const result = generate(install({ unattributed: { manifest: { license: "MIT" } } }));
  assert.equal(result.status, 1);
  assert.match(result.stderr, /unattributed 1\.0\.0 .*states no copyright notice/);
});

test("an AND expression with a licence file for only one of its licences fails the build", () => {
  const result = generate(install({ compound: { manifest: { license: "MIT AND CC-BY-4.0" }, files: { LICENSE: MIT_TEXT } } }));
  assert.equal(result.status, 1);
  assert.match(result.stderr, /compound 1\.0\.0 .*'CC-BY-4\.0'/);
});

test("an AND expression with a licence file for each licence passes", () => {
  const result = generate(install({
    compound: { manifest: { license: "MIT AND CC-BY-4.0" }, files: { LICENSE: MIT_TEXT, "LICENSE-CC-BY-4.0": "Creative Commons text\n" } },
  }));
  assert.equal(result.status, 0);
});

test("an OR expression is satisfied by one licence file", () => {
  const result = generate(install({ either: { manifest: { license: "MIT OR Apache-2.0" }, files: { LICENSE: MIT_TEXT } } }));
  assert.equal(result.status, 0);
});

test("a Node.js component without a licence text in LICENSE or the bundled directory is reported", () => {
  const licence = "- ada, located at deps/ada, is licensed as follows:\n- c-ares, located at deps/cares, is licensed as follows:\n";
  const bundled = install({});
  writeFileSync(join(bundled, "libffi.txt"), MIT_TEXT);
  const uncovered = uncoveredComponents(["node", "modules", "ada", "ares", "libffi", "nbytes"], licence, bundled);
  assert.deepEqual(uncovered, ["nbytes"]);
});
