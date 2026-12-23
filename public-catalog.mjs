// The public 'catalog' release is what the app reads. A new manifest is uploaded beside the old one, checked, and the two
// names are swapped: the old manifest stays in the release as manifest-v2-backup-<id>.json, so it can be named back.
import { createHash } from "node:crypto";
import { mkdtempSync, readFileSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

const TAG = "catalog";
const MANIFEST = "manifest-v2.json";
const BACKUP = /^manifest-v2-backup-(\d+)\.json$/;

const assetsOf = gh => JSON.parse(gh("api", `repos/{owner}/{repo}/releases/tags/${TAG}`)).assets;
/** Retried: between the two renames the public name is free, and a passing error must not leave it so. */
function rename(gh, id, name) {
  for (let attempt = 1; ; attempt++) {
    try { return gh("api", "-X", "PATCH", `repos/{owner}/{repo}/releases/assets/${id}`, "-f", `name=${name}`); }
    catch (error) { if (attempt === 3) throw error; }
  }
}

/** What a phone would see as different. The date of publication is not. */
const content = manifest => JSON.stringify([manifest.expiresAt, manifest.attribution, manifest.licenseUrl, manifest.municipalities?.sha256Installed,
  manifest.packs.map(pack => `${pack.releaseTag}/${pack.objectPath}`).sort()]);

/** A run that died between the two renames left no public manifest: the newest backup takes its name back. */
export function healPublicCatalog(gh) {
  const assets = assetsOf(gh);
  if (assets.some(asset => asset.name === MANIFEST)) return;
  const backups = assets.filter(asset => BACKUP.test(asset.name)).sort((a, b) => b.id - a.id);
  if (!backups.length) throw new Error("The public catalog has no manifest and no backup of one");
  rename(gh, backups[0].id, MANIFEST);
}

/** Uploads the bytes under a name of their own and returns the asset, only if GitHub holds exactly those bytes. */
function stage(gh, folder, bytes) {
  const digest = createHash("sha256").update(bytes).digest("hex");
  const name = `manifest-v2-${digest.slice(0, 16)}.json`;
  writeFileSync(join(folder, name), bytes);
  const find = () => assetsOf(gh).find(asset => asset.name === name);
  if (!find()) gh("release", "upload", TAG, join(folder, name));
  const staged = find();
  if (staged?.size !== bytes.length || (staged.digest && staged.digest !== `sha256:${digest}`))
    throw new Error(`${TAG}/${name} is not the manifest that was uploaded`);
  return staged;
}

function swap(gh, staged) {
  const old = assetsOf(gh).find(asset => asset.name === MANIFEST);
  rename(gh, old.id, `manifest-v2-backup-${old.id}.json`);
  try { rename(gh, staged.id, MANIFEST); }
  catch (error) { rename(gh, old.id, MANIFEST); throw error; }
}

/** Publishes `next` when it differs from the public manifest. `check` receives the public one and throws to refuse. */
export function publishPublicCatalog(gh, next, check, { dry = false } = {}) {
  if (!dry) healPublicCatalog(gh);
  const folder = mkdtempSync(join(tmpdir(), "public-"));
  gh("release", "download", TAG, "--pattern", MANIFEST, "--dir", folder);
  const current = JSON.parse(readFileSync(join(folder, MANIFEST), "utf8"));
  if (content(current) === content(next)) return "unchanged";
  check(current);
  if (dry) return "would change";
  const manifest = { ...next, publishedAt: new Date().toISOString().replace(/\.\d+Z$/, "Z") };
  swap(gh, stage(gh, folder, Buffer.from(`${JSON.stringify(manifest, null, 2)}\n`)));
  return "published";
}
