# drometra-civic-packs

Offline civic address packs for countries outside Italy, used by Drometra. **No packs are published yet.**

Each pack is derived from an open official dataset and keeps that dataset's licence and attribution. Packs are
reformatted for offline search and their coordinates may be rounded, so they differ from the originals. No source
authority endorses this project.

## Sources and licences

Planned sources. Terms are checked again, and the exact attribution is fixed here, before a country's first pack.

| Country | Source | Licence | Attribution |
| --- | --- | --- | --- |
| Spain | CartoCiudad (CNIG) | CC BY 4.0 | CC-BY 4.0 ign.es |
| France | Base Adresse Nationale | Licence Ouverte / Open Licence (Etalab) | to be fixed |
| Netherlands | BAG (PDOK) | CC0 per the catalogue entry, to be confirmed | to be fixed |
| Austria | BEV Adressregister | CC BY 4.0 | © Österreichisches Adressregister, Stichtagsdaten vom (date) |
| Germany | Official house coordinates and Länder portals | varies by Land, often dl-de/by-2.0 | to be fixed |

Italian data (not distributed here) comes from ANNCSU, Agenzia delle Entrate and Istat, under
[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).

## Generator

`generator/` builds and verifies the packs from open address registers (.NET 11). One descriptor per country is in
`generator/sources/`; Italy (ANNCSU) has its own reader. `refresh.mjs` runs weekly and rebuilds what `publish.json`
lists when its source changes. It writes only the internal catalog.

```
dotnet build -c Release generator
node refresh.mjs --dry-run
```

The pack format keeps the identifier `DRMCPACK`, which installed readers expect.

**Licence.** The code is under the [Apache License 2.0](LICENSE). The data is not: every pack keeps the licence and
attribution of its source. No support is guaranteed.
