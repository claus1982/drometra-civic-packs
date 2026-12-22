#!/usr/bin/env node
// Periodic refresh of the published packs: ask each source whether it changed, rebuild and verify the countries listed in
// publish.json, upload the new objects and then point the INTERNAL catalog at them. A failure leaves the catalog as it was.
//   node refresh.mjs [--dry-run]     (--dry-run builds and verifies, publishes nothing and keeps no state)
import { execFileSync } from "node:child_process";
import { createWriteStream, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, statSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { basename, join } from "node:path";
import { Readable } from "node:stream";
import { pipeline } from "node:stream/promises";
import { probeAll } from "./generator/probe.mjs";

const CATALOG_TAG = "catalog-internal";
const MANIFEST = "manifest-v2.json";
const PREVIOUS = "manifest-v2.previous.json";
const dry = process.argv.includes("--dry-run");
const read = (path, fallback) => (existsSync(path) ? JSON.parse(readFileSync(path, "utf8")) : fallback);
const save = (path, value) => writeFileSync(path, JSON.stringify(value, null, 2) + "\n");
const gh = (...args) => execFileSync("gh", args, { encoding: "utf8" });
const generator = (...args) => execFileSync("dotnet", ["generator/bin/Release/net11.0/CivicPackGenerator.dll", ...args], { stdio: "inherit" });

async function download(url, folder) {
  const response = await fetch(url, { headers: { "user-agent": "civic-pack-refresh/1" } });
  if (!response.ok) throw new Error(`${url} answered ${response.status}`);
  await pipeline(Readable.fromWeb(response.body), createWriteStream(join(folder, basename(new URL(url).pathname))));
}

function upload(tag, folder, objects) {
  try { gh("release", "view", tag); }
  catch { gh("release", "create", tag, "--prerelease", "--title", tag, "--notes", "Civic packs. Licence and attribution of the source are in the catalog."); }
  const assets = JSON.parse(gh("release", "view", tag, "--json", "assets")).assets;
  for (const object of objects) {
    // Skip only a complete file: a half-finished upload is replaced.
    const there = assets.find(asset => asset.name === object);
    if (there?.state !== "uploaded" || there.size !== statSync(join(folder, object)).size) gh("release", "upload", tag, join(folder, object), "--clobber");
  }
}

/** Replacing a release file removes it first, so a copy of the old catalog is published before it is touched. */
function catalog(entries, areas) {
  const folder = mkdtempSync(join(tmpdir(), "catalog-"));
  const path = join(folder, MANIFEST);
  const copy = join(folder, PREVIOUS);
  const published = JSON.parse(gh("release", "view", CATALOG_TAG, "--json", "assets")).assets.some(asset => asset.name === MANIFEST && asset.state === "uploaded");
  // A run that died between removing and uploading left only the copy: start again from it.
  gh("release", "download", CATALOG_TAG, "--pattern", published ? MANIFEST : PREVIOUS, "--dir", folder);
  const before = readFileSync(published ? path : copy);
  writeFileSync(copy, before);
  if (published) put(copy);
  const manifest = JSON.parse(before);
  const fresh = entries.filter(entry => areas.includes(entry.areaCode));
  if (fresh.length !== areas.length) throw new Error(`Catalog areas ${areas} were not all built`);
  manifest.packs = [...manifest.packs.filter(pack => !fresh.some(entry => entry.country === pack.country && entry.areaCode === pack.areaCode)), ...fresh];
  manifest.publishedAt = new Date().toISOString().replace(/\.\d+Z$/, "Z");
  save(path, manifest);
  try { put(path); }
  catch (error) { writeFileSync(path, before); put(path); throw error; }
}

function put(file) {
  for (let attempt = 1; ; attempt++) {
    try { gh("release", "upload", CATALOG_TAG, file, "--clobber"); return; }
    catch (error) { if (attempt === 5) throw error; execFileSync("sleep", [String(attempt * 5)]); }
  }
}

async function refresh(country, rule, verdict, previous, maxDrop) {
  const stamp = verdict.status === "renew" ? new Date() : new Date(verdict.probe);
  const snapshot = (Number.isNaN(stamp.getTime()) ? new Date() : stamp).toISOString().slice(0, 10);
  const source = mkdtempSync(join(tmpdir(), `${country}-source-`));
  const out = mkdtempSync(join(tmpdir(), `${country}-packs-`));
  for (const url of rule.sources) await download(url, source);
  const inputs = readdirSync(source).length === 1 && country !== "FR" ? join(source, readdirSync(source)[0]) : source;
  generator(`--build-foreign-civic-packs=${country}`, `--foreign-source=${inputs}`, `--civic-pack-snapshot=${snapshot}`,
    `--civic-pack-area-names=generator/area-names/${country.toLowerCase()}.tsv`, `--civic-pack-out=${out}`);
  generator(`--verify-foreign-civic-packs=${out}`);
  const entries = read(join(out, `${country.toLowerCase()}.json`));
  for (const entry of entries) {
    const before = previous?.areas?.[entry.areaCode];
    if (before && entry.accessCount < before * (1 - maxDrop))
      throw new Error(`${country} ${entry.areaCode}: ${entry.accessCount} accesses, ${before} last time`);
  }
  if (!dry) {
    upload(`${country.toLowerCase()}-${snapshot}`, out, entries.map(entry => entry.objectPath));
    catalog(entries, rule.catalog);
  }
  console.log(`${country}: ${entries.length} packs of ${snapshot}${dry ? " (dry run, nothing published)" : ""}`);
  return { probe: verdict.probe, snapshot, builtAt: new Date().toISOString().slice(0, 10), expiresAt: entries[0].expiresAt,
    areas: Object.fromEntries(entries.map(entry => [entry.areaCode, entry.accessCount])) };
}

/** GitHub counts every download of a release file: how many, never who. */
function downloads() {
  const releases = JSON.parse(gh("api", "repos/{owner}/{repo}/releases?per_page=100"));
  save("downloads.json", { at: new Date().toISOString().slice(0, 10),
    files: Object.fromEntries(releases.flatMap(release => release.assets.map(asset => [`${release.tag_name}/${asset.name}`, asset.download_count]))) });
}

/** What updates itself and what does not, with the date of the data the internal catalog holds. */
function status() {
  const folder = mkdtempSync(join(tmpdir(), "status-"));
  gh("release", "download", CATALOG_TAG, "--pattern", MANIFEST, "--dir", folder);
  const packs = read(join(folder, MANIFEST)).packs.filter(pack => pack.country);
  const rows = verdicts.map(({ country }) => {
    const held = packs.filter(pack => pack.country === country);
    const oldest = field => held.map(pack => pack[field]).sort()[0] ?? "-";
    return `| ${country} | ${publish[country] ? "weekly, automatic" : "**manual**, does not update itself"} | ${oldest("sourceSnapshot")} | ${oldest("expiresAt")} |`;
  });
  writeFileSync("STATUS.md", ["# Internal catalog status", "", "| Country | Update | Data of | Valid until |", "| --- | --- | --- | --- |", ...rows, ""].join("\n"));
}

const publish = read("publish.json", {});
const state = read("civic-source-state.json", {});
const verdicts = await probeAll({ sourcesDir: "generator/sources", state, now: Date.now() });
mkdirSync("generator", { recursive: true });
// Annotations: every source's answer is readable on the run, listed in publish.json or not.
for (const item of verdicts) console.log(`::notice title=source ${item.country}::${item.status}: ${item.reason}`);
let failed = false;
for (const [country, rule] of Object.entries(publish)) {
  const verdict = verdicts.find(item => item.country === country);
  console.log(`${country}: ${verdict?.status ?? "unknown"} (${verdict?.reason ?? "no descriptor"})`);
  if (verdict?.status === "current" || verdict?.status === "wait") continue;
  try {
    if (verdict?.status !== "rebuild" && verdict?.status !== "renew") throw new Error("the source could not be asked");
    const descriptor = read(`generator/sources/${country.toLowerCase()}.json`);
    state[country] = await refresh(country, rule, verdict, state[country], descriptor.fetch.maxCountDrop ?? 0.05);
  } catch (error) {
    failed = true;
    console.error(`${country} FAILED: ${error.message}`);
  }
}
if (!dry) {
  state.lastRun = new Date().toISOString().slice(0, 10);
  save("civic-source-state.json", state);
  downloads();
  status();
}
process.exitCode = failed ? 1 : 0;
