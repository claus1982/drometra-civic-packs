#!/usr/bin/env node
// Which country sources have new data?. Reads sources/*.json, asks each http source one cheap
// HEAD request, compares the answer with the state file of the last published run and prints what to rebuild.
// It downloads nothing, writes nothing and costs nothing. Exit 0 = nothing to do, 10 = something to rebuild or renew,
// 2 = a source could not be asked (the others are still reported).
//
//   node scripts/probe.mjs [--state civic-source-state.json] [--sources sources] [--json] [--now 2026-12-22]
//
// State file: { "NO": { "probe": "<value>", "snapshot": "2026-12-19", "builtAt": "2026-12-22", "expiresAt": "2027-03-19" } }
import { readFileSync, readdirSync, existsSync } from "node:fs";
import { join, dirname } from "node:path";
import { fileURLToPath } from "node:url";

const DAY = 86_400_000;
const RENEW_WINDOW_DAYS = 21;

export const probeValue = (rule, headers) => {
  const value = rule === "last-modified" ? headers.get("last-modified") : rule === "etag" ? headers.get("etag") : headers.get("content-length");
  return value ? value.trim() : null;
};

/** Pure decision for one country. `answer` is the probe value, or null when the source could not be asked. */
export function decide(descriptor, entry, answer, now) {
  const fetchRule = descriptor.fetch;
  if (fetchRule.kind !== "http") return { country: descriptor.country, status: "manual", reason: `fetch.kind ${fetchRule.kind}: an operator places the archive` };
  if (answer === null) return { country: descriptor.country, status: "unreachable", reason: "the source did not answer a HEAD request" };
  if (!entry) return { country: descriptor.country, status: "rebuild", reason: "never published", probe: answer };
  const sinceBuild = Math.floor((now - Date.parse(entry.builtAt)) / DAY);
  if (answer !== entry.probe) {
    return sinceBuild >= fetchRule.cadenceDays
      ? { country: descriptor.country, status: "rebuild", reason: `source changed, last build ${sinceBuild} days ago`, probe: answer }
      : { country: descriptor.country, status: "wait", reason: `source changed, but the cadence is ${fetchRule.cadenceDays} days (built ${sinceBuild} days ago)`, probe: answer };
  }
  const untilExpiry = Math.floor((Date.parse(entry.expiresAt) - now) / DAY);
  return untilExpiry <= RENEW_WINDOW_DAYS
    ? { country: descriptor.country, status: "renew", reason: `source unchanged, packs expire in ${untilExpiry} days: re-verify and extend, no new object`, probe: answer }
    : { country: descriptor.country, status: "current", reason: `source unchanged, packs valid ${untilExpiry} more days`, probe: answer };
}

/** The last day of the month `back` months before the previous one, as YYYYMMDD. */
export const monthEnd = (now, back) => {
  const date = new Date(now);
  return new Date(Date.UTC(date.getUTCFullYear(), date.getUTCMonth() - back, 0)).toISOString().slice(0, 10).replaceAll("-", "");
};

/** A source may name its files after the month they describe ({monthEnd}): the newest one that answers is taken. */
async function ask(descriptor, fetchImpl, now) {
  const dates = descriptor.fetch.url?.includes("{monthEnd}") ? [0, 1, 2].map(back => monthEnd(now, back)) : [undefined];
  if (descriptor.fetch.kind !== "http") return { answer: null };
  for (const date of dates) {
    try {
      const url = date ? descriptor.fetch.url.replace("{monthEnd}", date) : descriptor.fetch.url;
      const response = await fetchImpl(url, { method: "HEAD", redirect: "follow", headers: { "user-agent": "civic-pack-probe/1" } });
      if (response.ok) return { answer: probeValue(descriptor.fetch.probe, response.headers), date };
      // Only 404 means "not out yet": on any other refusal an older month would replace the one that is held.
      if (response.status !== 404) return { answer: null };
    } catch {
      return { answer: null };
    }
  }
  return { answer: null };
}

export async function probeAll({ sourcesDir, state, now, fetchImpl = fetch }) {
  const files = readdirSync(sourcesDir).filter(name => /^[a-z]{2}\.json$/.test(name)).sort();
  const results = [];
  for (const file of files) {
    const descriptor = JSON.parse(readFileSync(join(sourcesDir, file), "utf8"));
    const { answer, date } = await ask(descriptor, fetchImpl, now);
    const verdict = decide(descriptor, state[descriptor.country], answer, now);
    results.push(date ? { ...verdict, date } : verdict);
  }
  return results;
}

const main = async () => {
  const args = process.argv.slice(2);
  const option = (name, fallback) => (args.includes(name) ? args[args.indexOf(name) + 1] : fallback);
  const root = dirname(fileURLToPath(import.meta.url));
  const statePath = option("--state", "civic-source-state.json");
  const state = existsSync(statePath) ? JSON.parse(readFileSync(statePath, "utf8")) : {};
  const now = option("--now") ? Date.parse(option("--now")) : Date.now();
  const results = await probeAll({ sourcesDir: option("--sources", join(root, "sources")), state, now });
  if (args.includes("--json")) console.log(JSON.stringify(results, null, 2));
  else for (const r of results) console.log(`${r.country}  ${r.status.padEnd(11)} ${r.reason}`);
  process.exitCode = results.some(r => r.status === "unreachable") ? 2 : results.some(r => r.status === "rebuild" || r.status === "renew") ? 10 : 0;
};

if (process.argv[1]?.endsWith("probe.mjs")) await main();
