# Paris pilot: release assets (staging area)

Approved 2026-12-07 for the Paris pilot only: `FR:area:75` and a preview catalog for debug builds. The live `catalog`
release is not touched.

| Release (prerelease) | Asset | SHA-256 |
| --- | --- | --- |
| `fr-2026-12-07` | `civic-fr-75-20261207-2426c7c5cf81dc52.pack.dbr` (729,704 B) | `28587416c558b0fa8627bbb8293ff4d04b9251dbe06a8bae957438398f5b4c5b` |
| `catalog-preview` | `manifest-v2.json` | see `sha256sum` |

```
gh release create fr-2026-12-07 pilot/fr-2026-12-07/civic-fr-75-20261207-2426c7c5cf81dc52.pack.dbr --prerelease \
  --title "France: Paris pilot (BAN 2026-12-07)" --notes "Base Adresse Nationale (adresse.data.gouv.fr), Licence Ouverte / Open Licence 2.0 (Etalab); données reformatées."
gh release create catalog-preview pilot/catalog-preview/manifest-v2.json --prerelease \
  --title "Catalog preview (debug builds only)" --notes "Lists only the Paris pilot. The live catalog is separate and unchanged."
```

The release tag is the pack's `releaseTag` (BAN snapshot of 2026-12-07); the app reads `<releaseTag>/<objectPath>`.
