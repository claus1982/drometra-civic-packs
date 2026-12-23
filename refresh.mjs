#!/usr/bin/env node
// Periodic refresh of the published packs: ask each source whether it changed, rebuild and verify the countries listed in
// publish.json, upload the new objects and then point the INTERNAL catalog at them. A failure leaves the catalog as it was.
// Italy (ANNCSU) is also published: when publish.json says IT "public", the Italian packs the internal catalog holds go
// to the public 'catalog' release, the one the app reads. Italy is built only when the register is newer than both.
//   node refresh.mjs [--dry-run] [--rebuild-italy]
// --dry-run builds and verifies, publishes nothing and keeps no state. --rebuild-italy builds Italy again from the
// register the catalog already holds: for a correction of the generator.
import { execFileSync } from "node:child_process";
import { createHash } from "node:crypto";
import { createWriteStream, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, statSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { basename, join } from "node:path";
import { Readable } from "node:stream";
import { pipeline } from "node:stream/promises";
import { probeAll } from "./generator/probe.mjs";
import { healPublicCatalog, publishPublicCatalog } from "./public-catalog.mjs";

const CATALOG_TAG = "catalog-internal";
const MANIFEST = "manifest-v2.json";
const PREVIOUS = "manifest-v2.previous.json";
const PUBLIC_CATALOG = "catalog/manifest-v2.json";
const ANNCSU = "https://anncsu.open.agenziaentrate.gov.it/age-inspire/opendata/anncsu/getds.php?INDIR_";
const ANNCSU_REGIONS = "PIEM VALL LOMB TREN VENE FRIU LIGU EMIL TOSC UMBR MARC LAZI ABRU MOLI CAMP PUGL BASI CALA SICI SARD".split(" ");
const dry = process.argv.includes("--dry-run");
const rebuild = process.argv.includes("--rebuild-italy");
const read = (path, fallback) => (existsSync(path) ? JSON.parse(readFileSync(path, "utf8")) : fallback);
function save(path, value) { writeFileSync(path, `${JSON.stringify(value, null, 2)}\n`); }
const gh = (...args) => execFileSync("gh", args, { encoding: "utf8" });
const generator = (...args) => execFileSync("dotnet", ["generator/bin/Release/net11.0/CivicPackGenerator.dll", ...args], { stdio: "inherit" });

async function download(url, folder, name = basename(new URL(url).pathname)) {
  const response = await fetch(url, { headers: { "user-agent": "civic-pack-refresh/1" }, signal: AbortSignal.timeout(15 * 60_000) });
  if (!response.ok) throw new Error(`${url} answered ${response.status}`);
  await pipeline(Readable.fromWeb(response.body), createWriteStream(join(folder, name)));
}

/** A published object is never replaced: catalogs already name its bytes. Only a half-finished upload is sent again. */
function upload(tag, folder, entries) {
  try { gh("release", "view", tag); }
  catch { gh("release", "create", tag, "--prerelease", "--title", tag, "--notes", "Civic packs. Licence and attribution of the source are in the catalog."); }
  const assets = JSON.parse(gh("release", "view", tag, "--json", "assets")).assets;
  for (const { objectPath, downloadBytes, sha256Download } of entries) {
    const there = assets.find(asset => asset.name === objectPath);
    if (there?.state !== "uploaded") gh("release", "upload", tag, join(folder, objectPath), "--clobber");
    else if (there.size !== downloadBytes || (there.digest && there.digest !== `sha256:${sha256Download}`))
      throw new Error(`${tag}/${objectPath} is already published with other bytes`);
  }
}

/** Every published entry must be fresh enough to be worth publishing. */
const freshEnough = expiresAt => expiresAt > new Date(Date.now() + 21 * 86_400_000).toISOString().slice(0, 10);
function requireValid(label, expiresAt) {
  if (!freshEnough(expiresAt)) throw new Error(`${label} would expire on ${expiresAt}: the source is too old`);
}

/** Replacing a release file removes it first, so a copy of the old catalog is published before it is touched. */
function catalog(change) {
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
  change(manifest);
  manifest.publishedAt = new Date().toISOString().replace(/\.\d+Z$/, "Z");
  save(path, manifest);
  try { put(path); }
  catch (error) { writeFileSync(path, before); put(path); throw error; }
}

/** "all" offers every built area in place of the country's; a list offers only those. An area lost by the source stops the run before this. */
function replaceAreas(entries, wanted) {
  const all = wanted === "all";
  const areas = all ? entries.map(entry => entry.areaCode) : wanted;
  const fresh = entries.filter(entry => areas.includes(entry.areaCode));
  if (fresh.length !== areas.length) throw new Error(`Catalog areas ${areas} were not all built`);
  return manifest => {
    const gone = pack => fresh.some(entry => entry.country === pack.country && (all || entry.areaCode === pack.areaCode));
    manifest.packs = [...manifest.packs.filter(pack => !gone(pack)), ...fresh];
  };
}

const italian = manifest => manifest.packs.filter(pack => !pack.country);
const snapshotOf = manifest => italian(manifest).map(pack => pack.sourceSnapshot).sort()[0] ?? "";

function internalCatalog() {
  const folder = mkdtempSync(join(tmpdir(), "internal-"));
  // A run that died between removing and uploading left only the copy. A download that fails is not that: it stops here.
  const name = JSON.parse(gh("release", "view", CATALOG_TAG, "--json", "assets")).assets
    .some(asset => asset.name === MANIFEST && asset.state === "uploaded") ? MANIFEST : PREVIOUS;
  gh("release", "download", CATALOG_TAG, "--pattern", name, "--dir", folder);
  return read(join(folder, name));
}

/** No Italian area may disappear or lose more accesses than the rule allows. */
function requireComplete(next, held, maxDrop) {
  for (const before of italian(held)) {
    const after = italian(next).find(pack => pack.areaType === before.areaType && pack.areaCode === before.areaCode);
    if (!after) {
      // A region with several provinces is offered by province: the old region pack goes when they are there.
      const parts = before.areaType === "region" ? italian(next).filter(pack => pack.regionCode === before.regionCode) : [];
      if (parts.length === 0) throw new Error(`IT ${before.areaCode} is missing`);
      const total = parts.reduce((sum, pack) => sum + pack.accessCount, 0);
      if (total < before.accessCount * (1 - maxDrop)) throw new Error(`IT region ${before.areaCode}: ${total} accesses in its provinces, ${before.accessCount} before`);
      continue;
    }
    if (after.accessCount < before.accessCount * (1 - maxDrop))
      throw new Error(`IT ${before.areaCode}: ${after.accessCount} accesses, ${before.accessCount} before`);
  }
}

function replaceItaly(next, maxDrop) {
  return manifest => {
    requireComplete(next, manifest, maxDrop);
    requireValid("IT", next.expiresAt);
    manifest.packs = [...italian(next), ...manifest.packs.filter(pack => pack.country)];
    if (next.municipalities) manifest.municipalities = next.municipalities;
    for (const field of ["expiresAt", "sourceDataset", "attribution", "licenseUrl"]) manifest[field] = next[field];
  };
}

/** The date of the register is the name of the file inside the archive: the first bytes are enough. */
async function registerDate() {
  const response = await fetch(`${ANNCSU}VALL`, { headers: { "user-agent": "civic-pack-refresh/1", range: "bytes=0-255" }, signal: AbortSignal.timeout(60_000) });
  if (!response.ok) throw new Error(`ANNCSU answered ${response.status}`);
  const found = Buffer.from(await response.arrayBuffer()).toString("latin1").match(/INDIR_[A-Z]{4}_(\d{4})(\d{2})(\d{2})\.csv/);
  if (!found) throw new Error("ANNCSU did not send a register archive");
  return found.slice(1).join("-");
}

async function buildItaly() {
  const source = mkdtempSync(join(tmpdir(), "it-source-"));
  const out = mkdtempSync(join(tmpdir(), "it-packs-"));
  for (const region of ANNCSU_REGIONS) await download(`${ANNCSU}${region}`, source, `${region}.zip`);
  generator(...ANNCSU_REGIONS.map(region => `--build-civic-pack=${join(source, `${region}.zip`)}`), `--civic-pack-out=${out}`, "--civic-pack-province-catalog");
  const built = read(join(out, MANIFEST));
  for (const pack of built.packs) {
    const bytes = readFileSync(join(out, pack.objectPath));
    if (createHash("sha256").update(bytes).digest("hex") !== pack.sha256Download) throw new Error(`${pack.objectPath} does not match its entry`);
    pack.releaseTag = `it-${snapshotOf(built)}`;
  }
  return { built, out };
}

/** Returns the date of the Italian data the internal catalog holds after this step. */
async function italy(rule) {
  const maxDrop = rule.maxCountDrop ?? 0.02;
  if (rule.public && !dry) healPublicCatalog(gh);
  const answer = await fetch(`${releases}/${PUBLIC_CATALOG}`, { signal: AbortSignal.timeout(60_000) });
  if (!answer.ok) throw new Error(`The public catalog answered ${answer.status}`);
  const shared = await answer.json();
  const held = internalCatalog();
  // Public packs close to expiry are not imported: the register is asked and, when newer, built.
  const usable = snapshotOf(shared) > snapshotOf(held) && freshEnough(shared.expiresAt);
  if (usable) {
    if (dry) requireComplete(shared, held, maxDrop);
    else catalog(replaceItaly(shared, maxDrop));
    console.log(`::notice title=IT::data of ${snapshotOf(shared)} taken from the public catalog${dry ? " (dry run)" : ""}`);
  }
  const current = usable ? snapshotOf(shared) : snapshotOf(held);
  const register = await registerDate();
  console.log(`::notice title=source IT::${register > current ? "rebuild" : "current"}: register of ${register}, held ${current}`);
  // A dry run always builds, to prove that this runner can.
  if (register <= current && !dry && !rebuild) return current;
  const { built, out } = await buildItaly();
  requireComplete(built, shared, maxDrop);
  requireValid("IT", built.expiresAt);
  const same = italian(built).filter(pack => italian(shared).some(other => other.sha256Installed === pack.sha256Installed)).length;
  console.log(`::notice title=IT build::${built.packs.length} packs of ${snapshotOf(built)}, ${same} identical to the public catalog`);
  if (dry) return current;
  upload(`it-${snapshotOf(built)}`, out, built.packs);
  catalog(replaceItaly(built, maxDrop));
  return snapshotOf(built);
}

/** The public catalog offers Italy only: the other countries stay internal until they are proven on a phone. */
function italyToPublic(maxDrop) {
  const held = internalCatalog();
  const next = { ...held, packs: italian(held) };
  const outcome = publishPublicCatalog(gh, next, current => {
    requireComplete(next, current, maxDrop);
    requireValid("IT", next.expiresAt);
  }, { dry });
  console.log(`::notice title=IT public::${outcome}: ${next.packs.length} packs of ${snapshotOf(next)}`);
}

function put(file) {
  for (let attempt = 1; ; attempt++) {
    try { gh("release", "upload", CATALOG_TAG, file, "--clobber"); return; }
    catch (error) { if (attempt === 5) throw error; execFileSync("sleep", [String(attempt * 5)]); }
  }
}

/** The Czech register keeps the municipality-to-district table in a second archive. */
async function hierarchy(url) {
  const folder = mkdtempSync(join(tmpdir(), "hierarchy-"));
  await download(url, folder, "hierarchy.zip");
  execFileSync("unzip", ["-q", "-o", "-j", join(folder, "hierarchy.zip"), "strukturovane-CSV/vazby-cr.csv", "-d", folder]);
  return join(folder, "vazby-cr.csv");
}

/** A register that names its municipalities only by code comes with a table the generator has to be given. */
function townTable(country) {
  const table = `generator/municipalities/${country.toLowerCase()}.tsv`;
  return existsSync(table) ? [`--civic-pack-municipalities=${table}`] : [];
}

async function refresh(country, rule, verdict, previous, maxDrop) {
  const stamp = verdict.status === "renew" ? new Date() : new Date(verdict.probe);
  // A source that names its files after a date says it itself.
  const dated = verdict.date?.replace(/^(\d{4})(\d{2})(\d{2})$/, "$1-$2-$3");
  const snapshot = dated ?? (Number.isNaN(stamp.getTime()) ? new Date() : stamp).toISOString().slice(0, 10);
  const named = url => url.replace("{date}", verdict.date);
  const source = mkdtempSync(join(tmpdir(), `${country}-source-`));
  const out = mkdtempSync(join(tmpdir(), `${country}-packs-`));
  for (const url of rule.sources) await download(named(url), source);
  const inputs = readdirSync(source).length === 1 && country !== "FR" ? join(source, readdirSync(source)[0]) : source;
  const extra = townTable(country);
  if (rule.hierarchy) extra.push(`--ruian-hierarchy=${await hierarchy(named(rule.hierarchy))}`);
  generator(...extra, `--build-foreign-civic-packs=${country}`, `--foreign-source=${inputs}`, `--civic-pack-snapshot=${snapshot}`,
    `--civic-pack-area-names=generator/area-names/${country.toLowerCase()}.tsv`, `--civic-pack-out=${out}`);
  generator(`--verify-foreign-civic-packs=${out}`);
  const entries = read(join(out, `${country.toLowerCase()}.json`));
  const lost = Object.keys(previous?.areas ?? {}).filter(area => !entries.some(entry => entry.areaCode === area));
  if (lost.length) throw new Error(`${country} ${lost}: published last time, missing from this archive`);
  for (const entry of entries) {
    const before = previous?.areas?.[entry.areaCode];
    if (before && entry.accessCount < before * (1 - maxDrop))
      throw new Error(`${country} ${entry.areaCode}: ${entry.accessCount} accesses, ${before} last time`);
  }
  for (const entry of entries) requireValid(`${country} ${entry.areaCode}`, entry.expiresAt);
  if (!dry) {
    upload(`${country.toLowerCase()}-${snapshot}`, out, entries);
    catalog(replaceAreas(entries, rule.catalog));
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
  const manifest = internalCatalog();
  const rows = [...new Set(["IT", ...verdicts.map(item => item.country)])].map(country => {
    const held = country === "IT" ? italian(manifest) : manifest.packs.filter(pack => pack.country === country);
    // The Italian entries carry no expiry of their own: the catalog's is theirs.
    const oldest = field => held.map(pack => pack[field] ?? manifest[field]).sort()[0] ?? "-";
    return `| ${country} | ${publish[country] ? "weekly, automatic" : "**manual**, does not update itself"} | ${oldest("sourceSnapshot")} | ${oldest("expiresAt")} |`;
  });
  writeFileSync("STATUS.md", ["# Internal catalog status", "", "| Country | Update | Data of | Valid until |", "| --- | --- | --- | --- |", ...rows, ""].join("\n"));
}

const publish = read("publish.json", {});
const releases = `https://github.com/${process.env.GITHUB_REPOSITORY ?? "claus1982/drometra-civic-packs"}/releases/download`;
const state = read("civic-source-state.json", {});
const verdicts = await probeAll({ sourcesDir: "generator/sources", state, now: Date.now() });
mkdirSync("generator", { recursive: true });
// Annotations: every source's answer is readable on the run, listed in publish.json or not.
for (const item of verdicts) console.log(`::notice title=source ${item.country}::${item.status}: ${item.reason}`);
let failed = false;
if (publish.IT) {
  const guard = async step => {
    try { await step(); }
    catch (error) {
      failed = true;
      console.log(`::error title=IT::${error.message}`);
    }
  };
  await guard(async () => { state.IT = { snapshot: await italy(publish.IT) }; });
  // What the internal catalog already holds is published even when the register cannot be asked today.
  if (publish.IT.public) await guard(() => italyToPublic(publish.IT.maxCountDrop ?? 0.02));
}
for (const [country, rule] of Object.entries(publish).filter(([country]) => country !== "IT")) {
  const verdict = verdicts.find(item => item.country === country);
  console.log(`${country}: ${verdict?.status ?? "unknown"} (${verdict?.reason ?? "no descriptor"})`);
  if (verdict?.status === "current" || verdict?.status === "wait") continue;
  try {
    if (verdict?.status !== "rebuild" && verdict?.status !== "renew") throw new Error("the source could not be asked");
    const descriptor = read(`generator/sources/${country.toLowerCase()}.json`);
    state[country] = await refresh(country, rule, verdict, state[country], descriptor.fetch.maxCountDrop ?? 0.05);
  } catch (error) {
    failed = true;
    console.log(`::error title=${country}::${error.message}`);
  }
}
if (!dry) {
  state.lastRun = new Date().toISOString().slice(0, 10);
  save("civic-source-state.json", state);
  downloads();
  status();
}
process.exitCode = failed ? 1 : 0;
