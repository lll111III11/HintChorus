<!-- language tabs -->
## Language / 语言

| Language | Entry |
| --- | --- |
| 中文 | [仓库首页中文说明](../../README.md) ｜ [完整技术文档](../zh/README.md) |
| English | this page |
| Français | [docs/fr/README.md](../fr/README.md) |
| Русский | [docs/ru/README.md](../ru/README.md) |
| Español | [docs/es/README.md](../es/README.md) |
| Multilingual / 多语言 (all 22 client languages + translation files) | [docs/languages.md](../languages.md) |

---

# HintChorus — virtual UI layer for SCP:SL (HC Virtual ID)

**Let unrelated plugins share one screen without any of them changing a line of code.**
> **Keywords**: SCP:SL ｜ SCP Secret Laboratory ｜ LabAPI ｜ EXILED ｜ hint ｜ HUD ｜ hint framework ｜ hint isolation ｜ UI isolation ｜ multiple plugins ｜ hints overwriting each other ｜ hint position ｜ plugin compatibility ｜ zero code changes ｜ CC0


> **15.0.0.0 (Beta, 2026-12-14): adapted for the SCP:SL 15.0.0 public beta (LabAPI 2.0 / DisplayKit); the official 15.0.0 release is still pending and this build will keep tracking it.** Adds HTML + CSS templates → in-game DisplayKit element UI for selected plugins (EXPAS included).

> The game exposes exactly **one** hint channel, and the last writer wins. HintChorus turns that single
> channel into **independent slots**, one per caller, attributed automatically from the call stack —
> so a plugin that just calls `SendHint` / `SendBroadcast` works as-is, and stops clobbering everyone else.

> **14.2.9.6 — HC Virtual ID virtual layer**
>
> HintChorus is formally a **virtual UI layer**. Plugin calls (`SendHint` / `Show` / `SendBroadcast` / console / CASSIE / admin chat / hit marker) still behave like real API calls and return immediately; each write derives a deterministic **HC Virtual ID** from `surface + caller + call site`, enters an async sync queue, and is applied to its own slot by the 40 ms main loop before merged rendering and single-writer emission. Use `Hint vid [id|sync]` to inspect or synchronize. The 15.0.0 notes below are kept for history.

> **15.0.0 (history) — UI Middle Layer & Real Language Packs**
>
> HintChorus is in Beta: usable on regular production servers, but keep an eye on it.
>
> - **Real language packs.** Every runtime string comes from embedded `en/zh/fr/ru/es` packs (193 keys each). External packs at `configs/<port>/HintChorus/lang/<code>.lang` override any key; missing keys fall back per line (requested → base language → English → Chinese). `Hint lang` lists packs, `Hint lang reload` hot-reloads.
> - **Hint pipeline anatomy.** [15.0-hint-internals.md](../15.0-hint-internals.md) documents the full server path `HintDisplay.Show` → `HintMessage`, the byte-level wire format, all 20 `HintParameter` types, 3 `HintEffect` types, the `SuppressedReceivers` mute switch and the 15.0 verification checklist.
> - **Patch Arbiter + Snapshot Rollback + Shield** stay in place: Harmony's five uninstall entry points are instrumented; external `Unpatch All` is restored synchronously in the same call stack; a 0.25 s shield remains as a backstop.
> - **Compatibility fallback**: `Hint orvs` detects mainstream hint plugins. None found → option **1** = restore vanilla + replay. Found → numbered per-plugin rollback with hot-applied last data.
> - Default logging keeps normal events and exceptions only (crash detection); detailed logging remains opt-in.
>
> If something breaks: ① run `Hint orvs native` to roll back; ② or remove/delete HintChorus and restart.
> Target build: current public branch 14.2.x; patch targets will be re-verified after 15.0 "Megapatch III" ships.

> **Language note**: the DLL embeds five runtime language packs (`en` / `zh` / `fr` / `ru` / `es`); any language can be added with `configs/<port>/HintChorus/lang/<code>.lang`, overriding keys one by one and falling back per line. See [languages.md](../languages.md).

## Concise / Detailed

- **Concise**: HintChorus splits the game's single hint channel into per-caller isolated slots with zero plugin changes; it includes patch arbitration, a load-first `0.dll`, and `Hint orvs` rollback.
- **Detailed**: HintChorus is a server-side dynamic UI isolation layer for SCP:SL. It intercepts hints, broadcasts, console, CASSIE, admin chat and hit markers, attributes each call to its caller and gives it an independent slot. The patch arbiter restores this layer synchronously after external clears; `0.dll` loads before other plugins; a first-run setup wizard and safe update check are included.
- **First run**: the server console wizard asks one item at a time (auto update, detailed logs, RNR, writing the config) and shows the next question only after you answer yes/no. Commands: `Hc setup`, `Hc setup yes|no`, `Hc setup <1-4> on|off`, `Hc setup done`, `Hc setup skip`. Server console only; not registered to RA or anywhere else.

[![License: CC0-1.0](https://img.shields.io/badge/License-CC0--1.0-lightgrey.svg)](https://creativecommons.org/publicdomain/zero/1.0/)
![Platform](https://img.shields.io/badge/SCP%3ASL-LabAPI-blue)

## Download

**One file is enough.** The main DLL releases its own prerequisite bootstrap on first run.

| | |
| --- | --- |
| Direct download (beta build) | [`HintChorus.dll`](../HintChorus.dll) |
| Release page (recommended) | [Releases](https://github.com/lll111III111/HintChorus/releases) |

Since Beta, release files no longer carry the `alpha-` prefix — the **assembly name stays `HintChorus`**, so renaming the
file changes nothing about loading, nor about how the bootstrap locates it.

Install:

1. Drop `HintChorus.dll` into `plugins/global/`
2. Start the server (the first run writes `0HintChorus.Bootstrap.dll` and asks you to restart once — by design)
3. Optionally edit `configs/<port>/HintChorus/config.yml` (**keys are snake_case**; see [`docs/default-config.yml`](../docs/default-config.yml))

## What it does

1. **Attribution** — intercepts the six UI entry points (hint / broadcast / console / CASSIE / admin chat / hitmarker)
   and walks the call stack to find **which plugin and which call site** is emitting.
2. **Deterministic UiId** — `UUIDv5(surface | assembly | call site | [IL offset])`; stable across restarts, persistable, aliasable.
3. **One slot per UiId** — merged, stably ordered by priority, emitted by a single writer.
4. **Stable layout** — see below.

Plugin authors need **no code changes** and no reference to this plugin.

## Layout: why the positions stop jumping

The hint block is anchored to the bottom, so any change in its height shifts every line inside it.
Two layout modes are provided (`layout_mode`):

| Mode | How | Trade-off |
| --- | --- | --- |
| **`rows`** (default) | fixed row count for the volatile region + one reserved row per owner, blank rows fill the gaps | absolutely stable, but occupies screen space |
| **`offsets`** | no blank rows; each line gets a `<voffset>` correction that pins it to its own slot | equally stable, **and wastes no space** |
| `compact` | nothing is padded | most compact, positions shift as content comes and goes |

`offsets` follows the *idea* of **RueI (CC0)** — "not a grid- or line-based system, it computes the offset" —
with its own implementation, measuring line heights through the text-metrics table shipped in this repo.
**No third-party code is included**; see [`THIRD-PARTY.md`](../THIRD-PARTY.md).

`offsets` is off by default because two values need tuning for your screen/font:

```yaml
layout_mode: rows        # switch to offsets to save screen space
offset_row_height: 40    # height of one row, in voffset units (full screen ≈ 2140)
offset_sign: 1           # set to -1 if the whole block drifts the wrong way
offset_font_size: 20     # font size used to measure text width
```

## Positions: three syntaxes in one

The game gives a single hint channel, so "position" ultimately becomes a per-line `<voffset>`.
HintChorus unifies the sources onto a **3×3 anchor grid** plus a **0–1000 vertical scale**:

| Source | How it is written | Switch |
| --- | --- | --- |
| **① Existing-syntax compatibility** | the text already carries `<voffset>` / `<pos>` / `<align>` / `<line-height>` / `<indent>` / `<margin>` → **passed through untouched** (not re-ordered, not re-aligned) | `honor_plugin_position_syntax` |
| **② Own syntax · marker** | `{{hc:top-right}}` or `{{hc:pos=750,align=left,offset=-90}}` — stripped from the text, players never see it | `enable_position_markers` |
| **③ Own syntax · C# API** | `UiIsolation.SetHintPosition("MyPlugin", "pos=750,align=left")` — **the same grammar** as the marker | — |
| **④ Automatic layout** | if none of the above, by name — `exp` / `level` / `经验` → middle then 90 down; `score` / `排行` → top-right; `kill` / `击杀` → top-left; `timer` → top-centre; `music` → bottom-right | `auto_layout_by_plugin_name` |

**Resolution priority**: explicit API → marker → the plugin's own tags → curated table / name → default (bottom-centre, natural stacking).

> **Full specification of the own syntax** (three dimensions, grammar, aliases, examples, FAQ):
> [`docs/position-spec.en.txt`](../position-spec.en.txt).

## Compatibility

- Both **LabAPI** and **EXILED** call styles are handled, with no changes required on the plugin side.
- Covered surfaces: hint / broadcast / console / CASSIE / admin chat / hitmarker / server settings (SSS) / intercom display.
- Loads with `LoadPriority.Highest` plus a `0`-prefixed bootstrap, so patches are installed **before** other plugins.
- `FrameworkCompat` prints a "call style → interception point" table and marks unimplemented entries as
  blind spots instead of silently missing them.

> Known conflict: a framework that patches the hint display **itself** must be used *instead of* this plugin —
> both need to own the same single channel.

## Docs

| Document | Contents |
| --- | --- |
| [`docs/zh/`](../docs/zh/) | 中文文档（主）— deep dive and API guide |
| [`docs/fr/README.md`](../docs/fr/README.md) | Résumé en français |
| [`docs/ru/README.md`](../docs/ru/README.md) | Краткое описание на русском |
| [`docs/es/README.md`](../docs/es/README.md) | Resumen en español |
| [`docs/languages.md`](../docs/languages.md) | **Multilingual hub** — all 22 client languages + translation files |
| [`docs/translations/`](../docs/translations/) | 17 external translation files (drop into the server's `translations/` folder) |
| [`docs/default-config.yml`](../docs/default-config.yml) | **Authoritative default config** (66 keys, generated from the built assembly) |
| [`docs/api-guide.zh.txt`](../docs/api-guide.zh.txt) | API guide for plugin authors (Chinese) |
| [`docs/patch-target-report.txt`](../docs/patch-target-report.txt) | Per-target verification report |
| [`CHANGELOG.md`](../CHANGELOG.md) | Changes |

## Build

```bash
dotnet build src/HintChorus.csproj -c Release -p:ManagedDir="<your server>/SCPSL_Data/Managed"
```

The bootstrap is a separate project (`bootstrap/`); its output is **embedded** into the main assembly and
released at runtime.

## License

## Related projects

Ecosystem neighbours — **not** dependencies of this project; linked so you can compare approaches:

- [**RueI**](https://github.com/pawslee/RueI) — CC0 hint framework; this project took the *idea* of "compute an offset instead of using a grid or lines" for its `offsets` layout mode
- [**HintServiceMeow**](https://github.com/MeowServer/HintServiceMeow) — MIT hint framework that places each hint by coordinates
- [**LabAPI**](https://github.com/northwood-studios/LabAPI) — the server-side plugin API this project builds on

> Use *either* this project *or* a framework that patches the hint display itself — both need to own the single hint channel.

---


**CC0-1.0** — public domain dedication, no conditions attached: see [`LICENSE`](../LICENSE).
Third-party content and referenced ideas are excluded from that dedication and listed separately in
[`THIRD-PARTY.md`](../THIRD-PARTY.md).

