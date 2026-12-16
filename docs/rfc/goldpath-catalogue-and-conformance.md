# RFC: Goldpath as a specified platform: a module catalogue, language-neutral module specs and a conformance runner, with .NET as the first implementation

- Status: **PROPOSED** (2026-12-11). Documents only: nothing here moves code, a package, a
  dependency or a default. Merging the pull request that adds this file accepts the target
  structure (§2), the wave order (§8) and §9's answers as recommended. Any answer the owner
  changes is recorded in §9 before the merge.
- Date: 2026-12-11. Asked for by the owner the same day: the restructuring is **deep, not light**.
  Goldpath keeps showing gaps between modules, between a module's library surface and its CLI and
  template support, and between what a module promises and what proves the promise. The owner
  wants one defined order that every module follows.
- Method: the order is taken from an independent, language-neutral engineering standard for
  service kits. Below it is called **the reference standard**. Only its *structure and approach*
  were studied. No text, schema or code from it enters this repository, and it is not named
  here. It was **not** treated as right by default. Every difference in either direction got a
  verdict (Appendix A). The target structure in §2 comes from those verdicts, not from the
  reference standard's layout. In 31 of the 52 rows Goldpath's own way stays, wholly (21) or as
  the kept half of a merge (10).
- Composes with:
  - [ADR-0002](../adr/ADR-0002-industry-standard-specs.md): the scenario format must be an
    industry standard, so §9 Q2 recommends Arazzo over a home-grown YAML.
  - [ADR-0005](../adr/ADR-0005-executable-standards.md): every requirement has a verifier.
  - [ADR-0009](../adr/ADR-0009-docs-are-generated.md): the catalogue is generated, never
    hand-kept.
  - [ADR-0012](../adr/ADR-0012-goldpath-is-a-platform.md): product modules ride the published
    core.
  - [goldpath-versioning](goldpath-versioning.md) D2: the pre-1.0 break rules.
  - [goldpath-ga-readiness](goldpath-ga-readiness.md): G4's surface freeze interacts with
    renames (§9 Q1).
  - [goldpath-platform-sdk](goldpath-platform-sdk.md): where the product-floor guard lands.
- Contradicts no ADR. It proposes one new ADR (ADR-0016, §8 W0) that states what this RFC makes
  true: Goldpath is specified language-neutrally, and the .NET packages are its first
  implementation.

---

## 1. Scope / Non-Goals

**Scope.** Every Goldpath module gets the same five artefacts, in the same places, at the same
level of rigour:

1. A **descriptor**: machine-readable identity, maturity, dependencies, configuration keys and
   implementation status.
2. A **language-neutral spec**: numbered requirements, each saying how it is verified.
3. **Conformance scenarios**: data, not code, run by one **runner** against a **reference app**.
4. The **.NET implementation**: the package, its analyzers, its CLI verbs, its template wiring
   and its ops pack. This is what Goldpath has today.
5. A **catalogue entry**, generated from the descriptor, which is the single list of what exists
   and how far along it is.

The same RFC places the six platform candidates that grew up in the first product built on
Goldpath (qorpe/api-portal). §7 says where each lives now and what moving it breaks.

**Non-goals.**

- **A second language implementation.** The structure makes one possible and checkable, but
  building one is not in scope. Neutrality is proved by the runner treating the .NET reference
  app as a black box (HTTP, stdout, OTLP), nothing more.
- **Rewriting what is composed.** ADR-0003 stands. A spec describes outward behaviour. It never
  requires Goldpath to wrap a Microsoft or Mediant type that already behaves that way.
- **Replacing the RFC, the ADR or the open-threads ledger.** Goldpath's decision process is
  ahead of the reference standard's (Appendix B). The module spec is a new artefact that sits
  under the module RFC, not instead of it.
- **Copying the reference standard's module list.** Its catalogue has about seventy entries,
  most of them planned or proposed. Goldpath catalogues what it ships plus what an accepted RFC
  commits it to, and keeps its own rule that a module is born through an RFC.
- **A docs site.** The catalogue is a generated markdown page, consistent with ADR-0009.

---

## 2. Seam Map: the target structure

This layout is the outcome of the verdicts in Appendix A. A row number (D-nn) points to the
difference that produced each piece.

```text
goldpath/
├── catalogue/
│   ├── modules.yaml                 ← GENERATED from every descriptor (D-01, D-44); never edited
│   └── README.md                    ← GENERATED page: module × maturity × impl status × RFC × spec
├── spec/                            ← the language-neutral half (NEW)
│   ├── charter.md                   ← normative language, requirement-ID scheme, maturity levels (D-03, D-13)
│   ├── contracts/                   ← cross-cutting outward contracts, JSON Schema (D-31…D-37)
│   │   ├── problem.schema.json      ← error body (RFC 9457 + `code`, `traceId`, `correlationId`)
│   │   ├── log-record.schema.json   ← one JSON line per event
│   │   ├── health.schema.json
│   │   ├── headers.md               ← correlation, tenant, idempotency, trace propagation
│   │   └── config-keys.schema.json  ← logical key names and their .NET binding
│   ├── modules/<module-id>/
│   │   ├── module.yaml              ← descriptor (D-02), validated by schemas/catalogue/v1
│   │   ├── spec.md                  ← requirements table: ID · level · requirement · verified-by (D-12)
│   │   ├── contract/                ← module-owned schemas (admin DTOs, events) (D-38)
│   │   └── scenarios/               ← Arazzo 1.0 workflows + expectations (D-14, §9 Q2)
│   └── retired-ids.md               ← IDs are never reused (D-13)
├── conformance/
│   ├── runner/                      ← language-neutral runner, versioned WITH the specs (D-15, §9 Q3)
│   ├── reference-app/               ← GENERATED by `goldpath new` from a fixed manifest (D-17)
│   └── expected-failures.yaml       ← issue-linked; an unexpected pass fails the run (D-16)
├── schemas/                         ← unchanged: manifest v1 + corpus, authoring, specanchor pins
│   └── catalogue/v1/                ← NEW: module descriptor + catalogue schema (D-02)
├── packages/  analyzers/  tools/  templates/  ui/  samples/  tests/  benchmarks/  stryker/
│                                    ← unchanged: the .NET implementation (D-40…D-43 keep)
└── docs/  adr/ rfc/ guide/ ops/ strategy/ upgrades/
                                     ← unchanged; RFC template gains a 9th section (§4)
```

What does **not** move:

- `packages/`, `analyzers/`, `tools/Goldpath.Cli` and `templates/` keep their names and layout.
  Goldpath's single release train, PublicAPI ledgers, ops packs and golden-manifest matrix are
  ahead of the reference standard (Appendix B), so .NET stays the implementation as it is laid
  out today.
- `tests/Goldpath.Messaging.Conformance` stays as the .NET-level engine suite. The new runner
  sits **above** it: the engine suite proves an adapter against MassTransit, and the runner
  proves the module against its spec from outside the process (D-18).
- The manifest stays the single source of truth for composition (ADR-0001). The descriptor
  describes a module and the manifest switches it. Neither duplicates the other (D-05).

---

## 3. Manifest Surface

- **No change to `schemas/manifest/v1`** in this RFC. Every `features.<key>` gains a descriptor
  whose `manifestKey` names it. `corpus-check.sh` gains a check that every key in the schema has
  exactly one descriptor, and that every descriptor naming a key finds it (D-05).
- **New schema `schemas/catalogue/v1/module.schema.json`.** Fields:
  - `id` (kebab-case), `prefix` (requirement-ID prefix), `title`, `ring` (A/B/C/product);
  - `maturity` (the three axes of §4.1);
  - `manifestKey`, `depends`, `standards` (pinned versions);
  - `config` (logical key, type, default, meaning);
  - `implementations` (per implementation: package, status, since);
  - `rfc` (link) and `ops` (runbook link).
- **#582 is closed in W0.** specdrift's embedded manifest schema predates `products`,
  `featuresWorker`, `approvals`, `fileExchange` and the Oracle locking provider. Going forward,
  specdrift reads the schema from the pinned Goldpath train, not from its own copy (D-21).

## 4. API Surface: the spec surface and what it promises

### 4.1 Maturity: three axes, one vocabulary (D-03, D-04)

| Axis | Values | Lives in | Replaces |
|---|---|---|---|
| Catalogue status | `planned` → `specifying` → `preview` → `stable` | descriptor | the free-text status column of `docs/rfc/README.md` (which stays, for the RFC's own status) |
| Spec stability | `experimental` · `preview` · `stable` | `spec.md` status line | nothing: new |
| Implementation status (per implementation) | `planned` · `in-progress` · `conforming` | descriptor `implementations` | `[Experimental]` on the .NET surface stays and must agree: `[Experimental]` ⇒ not `stable` |

Promotion rules (D-04):

- **`preview`** means the .NET implementation passes every scenario of the module, apart from
  issue-linked expected failures.
- **`stable`** means it passes all of them, with no expected failures, and the module has
  survived one train with no breaking spec change.
- `stable` is also what [goldpath-ga-readiness](goldpath-ga-readiness.md) G4 should mean for a
  module.

### 4.2 Requirement IDs (D-13)

- The form is **`GPR-<PREFIX>-<NNN>`**. The `R` keeps requirement IDs apart from analyzer
  diagnostics (`GPnnnn`), `goldpath check` findings (`GPCnnnn`) and specdrift rules (`SPECnnnn`).
- Numbers are never reused. Retired numbers go to `spec/retired-ids.md`, and a gate checks it.
- A requirement row has no RFC 2119 keyword only when it is a MUST.
- Every row names how it is verified:
  - `scenario`: by ID;
  - `analyzer`: a `GPnnnn` diagnostic;
  - `gate`: a `scripts/*.sh` gate;
  - `review-only`: with a reason.
- That gives ADR-0005 a per-requirement form.

### 4.3 The RFC template gains a ninth section (D-11)

`## 9. Spec and conformance` names the module's spec, its requirement prefix, the scenarios that
must pass before the RFC can be marked implemented, and the expected failures it ships with. The
existing eight sections are unchanged. The module RFC still explains *why*; the spec states
*what*, testably.

## 5. Analyzer Rules and gates

No new Roslyn rule in this RFC. What changes is the gates:

- **`spec-structure.sh`** (W0):
  - every requirement ID is defined once;
  - every cited ID exists;
  - every descriptor validates;
  - every module folder has a catalogue row;
  - every spec row names a verifier that exists: a scenario file, a GP id in
    `AnalyzerReleases.*`, or a script.
- **`catalogue-freshness.sh`** (W0): the generated `catalogue/` is byte-identical to a fresh
  generation (the `docs-freshness.sh` pattern).
- **`conformance-gate.sh`** (W1):
  - runs the runner against the generated reference app;
  - an unexpected pass is red;
  - an expected failure without an issue link is red.
- **Analyzer ↔ requirement trace** (W4): each `GPnnnn` in `AnalyzerReleases.Shipped.md` cites the
  `GPR-` requirement it enforces (D-24).
- The api-portal's `spec-trace.py` idea (§7.3) becomes `goldpath spec trace`. Every built
  requirement must be named by a running test or scenario. This one rule closes the class "a
  module promises what nothing proves".

## 6. Ops Package

- Each `packages/<X>/ops/` runbook stays where it is (D-42, Goldpath ahead). The descriptor links
  to it, and `catalogue-freshness.sh` refuses a descriptor whose `ops` link is missing for a
  module above `planned`.
- The runner writes `conformance-report.json`. The release train attaches it next to the SBOM
  and provenance it already ships, as the per-train **evidence pack** (D-19).
- GitHub Actions minutes are not assumed. Every gate here runs locally with `bash` and `python3`
  (the stop hook pattern), and CI runs the same commands once it is available.

---

## 7. Test Plan and platform candidates from qorpe/api-portal

### 7.1 How this RFC is proven

- **W0:** `spec-structure.sh --selftest` plants:
  - a duplicate ID;
  - a dangling citation;
  - a descriptor with no catalogue row;
  - a `scenario` verifier with no file.

  Each must go red.
- **W1:** the runner proves itself against the generated reference app with one **planted
  fault** per contract (a problem body without `code`, a log line without `traceId`, `/health/ready`
  answering 200 while a check is down). Each must go red before it ships.
- **Neutrality check:** the runner gets only a base URL, a container image, stdout and an OTLP
  endpoint. A runner import of any Goldpath assembly is a gate failure.

### 7.2 The six candidates

| # | Candidate | Lives now (qorpe/api-portal) | Verdict | Goldpath home | What moving it breaks |
|---|---|---|---|---|---|
| C1 | **The governed-change engine** (submit / approve / reject / withdraw / resubmit, JSON diff, multi-stage roles, materializers, keyset pages); about 1.2k LOC, 11 test files, mutation-gated at 70 | `src/Qorpe.ApiPortal.Approval` (packable, EF Core + BCL only, an architecture test enforces it); materializers in 6 module files; contract kit `MaterializerContractKit` in `src/Qorpe.ApiPortal.Testing` | **Merge into `Goldpath.Approvals`**, not a second package. Goldpath already ships amount ladders, four-eyes, delegation and escalation (111 tests). The portal adds a *change-set subject*: diff, materialize on approval, one pending change per aggregate. Two approval packages would repeat the Bulk-vs-Approvals name clash already visible in `Goldpath.Bulk` | `Goldpath.Approvals` gains a "governed change" surface; the materializer contract kit ships in a `Goldpath.Approvals.Testing` package | 6 project refs become a package pin; namespace `Qorpe.ApiPortal.Approval` → `Goldpath.Approvals`; `AddApiPortalApproval` → the Approvals registration; the partial unique indexes now in the portal's migrations move into the package's migration (GP1801 ownership); TFM gains net8.0; the portal's stryker config and SPEC-GOV-001 test paths move; RFC-0001 §11.2 already plans the graduation (it named the package `Goldpath.Approval`, which this verdict changes) |
| C2 | **The adapter kit** (`AdapterClient`, connection options with static key / client credentials / mTLS, failure classifier, secrets and correlation seams, health check, trace redaction); about 1.25k LOC, tested against a real TLS Kestrel stub | `adapters/Qorpe.ApiPortal.Adapters.Kit` | **Adopt as a new opt-in package `Goldpath.Integration`**. Not a lift-and-shift: it removes ServiceDefaults' standard resilience handler per client, so the two must be reconciled in one place. Ports stay product-specific, except `IDocumentStore`/`IMalwareScanner`, which go into the FileExchange family (§9 Q10) | `packages/Goldpath.Integration` + spec module `integration` | Section names `Portal:Adapters:{name}` / `Portal:Secrets` become `Goldpath:Integration:*` (portal config migration); option names `Qorpe.ApiPortal.Adapters.Kit.*` change; the S3 document store's data-protection purpose must keep a **compatibility purpose**, or already-sealed objects become unreadable; ADR P-0011 is superseded on the portal side |
| C3 | **`spec-lint.py`, `spec-trace.py`, `docs-guard.sh`** | `scripts/` (153 + 1,145 + 318 lines); run by the portal's CI and its `requirement-spec` skill | **Adopt the generic halves as CLI verbs** `goldpath spec lint` and `goldpath spec trace` (deterministic, ADR-0004), with paths and allow-lists from config. Docs-guard's generic checks (links, anchors, mermaid, ADR index) **merge into `docs-freshness.sh`**, which already does links and anchors better. The portal-only inventories (ports, modules, realm users, ports in compose, the assumption sheet, the coverage register) **stay in the portal** | `tools/Goldpath.Cli` + `docs-freshness.sh` | The portal keeps a thin `docs-guard.sh` for its inventories; its §11/§12 call the CLI; the TypeScript "is this test run" analysis needs a port or a pinned Python helper (§9 Q3 decides the language); the `P-nnnn` ADR prefix stays a portal convention |
| C4 | **The real-stack tenant-isolation sweep** (discovers every route, calls it with the other tenant's ids, asserts B's rows answer like absent rows and never change, runs every job for symmetry, probes `GoldpathTenant.Bypass`) | `tests/Qorpe.ApiPortal.Api.Tests/RealStack/` (about 1.4k LOC with seed and host) | **Adopt as `Goldpath.MultiTenancy.Testing`**: a harness generic in `DbContext`, `Program`, seeder and auth stand-in. Plus **scenarios** in the multi-tenancy spec. The seed stays in the product | `packages/Goldpath.MultiTenancy.Testing` | It needs a **public Jobs test seam**: the sweep builds `GoldpathJobContext`/`GoldpathJobChunk` by reflection today, which is a Goldpath gap in its own right; the portal's facts become thin subclasses; SPEC-REP-002/AC-7 test names move |
| C5 | **The CSV formula-injection guard** (RFC 4180 quoting + `'` prefix on `= + - @ \t \r` at every split point), with a browser twin and a shared fixture | `src/Qorpe.ApiPortal.Composition/PortalSurface.cs` (`PortalCsv`), `ui/admin-console/src/csv.ts`, `tests/fixtures/csv-cells.json` | **Adopt**: a contract in `spec/contracts` (the cell table is the language-neutral fixture) plus a .NET helper in `Goldpath.ApiDefaults`; Bulk's repair-queue export and Console exports use it | `spec/contracts/csv-cells.json` + `Goldpath.ApiDefaults` | Small: the portal swaps `PortalCsv` for the helper; SPEC-REP-002 AC-4/AC-5 test paths change; the TS twin can move to `@qorpe/ui` later |
| C6 | **The pack floor** (snapshots `IServiceCollection` and refuses an extension that removes, replaces or moves a core registration, or adds authentication/authorization machinery; forces extension endpoints under a prefix with a named, authenticated policy) | `src/Qorpe.ApiPortal.Composition/PackFloor.cs` (353 lines, internal) + `packs/*.targets` + `tests/Qorpe.ApiPortal.PackContract.Tests` | **Adopt into `Goldpath.Sdk`** as the product-module floor; ADR-0012's platform promise needs exactly this guard. Drop the private-field read of `AuthorizationOptions.PolicyMap` first (fragile across framework versions) | `packages/Goldpath.Sdk` | Typed to `PortalPack`/`PortalModule` and `Portal*` MSBuild properties; those generalise; the MSBuild reference guard becomes an Sdk `.targets` |

### 7.3 Golden manifest impact

None in W0–W1. W3 adds one GM shape that composes `approvals` with the governed-change surface,
and one that composes `integration`. Both run in the PR subset once they exist.

---

## 8. DoD: waves, breaks and effort

Effort is in focused engineer-weeks with the agent pipeline. The calendar assumes the
owner's review latency of recent RFCs. S ≤ 1 week, M 2–3 weeks, L ≥ 4 weeks.

| Wave | Content | Train | Breaks? | Size | Calendar |
|---|---|---|---|---|---|
| **W0: the skeleton** | ADR-0016; `spec/charter.md`; the descriptor + catalogue schemas; descriptors for all 25 shipped packages **as they are** (honest maturity, all specs `planned`); the generated catalogue; `spec-structure.sh` + `catalogue-freshness.sh`; #582 fixed in specdrift | preview.10 (additive) | No | M (2 weeks) | 2026-12-15 → 2027-01-02 |
| **W1: the outward contracts and the runner** | The five cross-cutting contracts as JSON Schema; the runner v0 (Arazzo + JSON Schema expectations, stdout log capture, OTLP span capture); the generated reference app; `conformance-gate.sh`; ServiceDefaults + ApiDefaults specified and conforming | preview.11 | **Yes, small**: the problem body gains a required `code`; the log line becomes a schema (the default console formatter changes); `/alive` leaves the MultiTenancy exempt paths. All are listed in the upgrade guide | L (4 weeks) | 2027-01-04 → 2027-01-29 |
| **W2: Ring B back-filled** | Specs + scenarios for the modules the first product composes, in this order: MultiTenancy, Idempotency, AuditTrail, Locking, Jobs, Notification, Approvals, Messaging/outbox (the engine suite's facts restated as scenarios); expected failures filed as issues, not fixed in the wave | preview.11 → preview.12 | No (specs describe current behaviour; a gap becomes an expected failure + issue) | L (4–5 weeks) | 2027-01-25 → 2027-02-26 |
| **W3: the platform intake** | C1–C6 of §7.2, each its own RFC revision or module RFC: Approvals governed-change revision; `Goldpath.Integration` RFC; `goldpath spec lint|trace`; `Goldpath.MultiTenancy.Testing` + the Jobs test seam; the CSV contract; the Sdk floor | preview.12 | **Yes**: the Approvals surface widens (additive) and the Jobs test seam becomes public; the portal-side renames are the portal's breaks, not Goldpath's | L (4 weeks, parallel with W2's tail) | 2027-02-15 → 2027-03-12 |
| **W4: tooling and templates converge** | `goldpath conformance run`, `goldpath catalogue`; the templates generate the reference app and a service's own `scope: service` scenario run; the analyzer ↔ requirement trace; the RFC template's ninth section back-filled on implemented RFCs | preview.13 | Additive CLI verbs; **the surface-freeze snapshot is re-based once** (§9 Q1) | M (3 weeks) | 2027-03-15 → 2027-04-02 |
| **W5: api-portal moves** | See §8.2 | portal-side | portal-side | M (2–4 weeks) | 2027-04 → 2027-05 |

**Total:** about 13–15 engineer-weeks for Goldpath plus 2–4 for the portal. The portal and
alignment land around **May 2027**, inside the owner's May–June window. This assumes W2 and W3
overlap as shown, and that the G1/G5 messaging work stays on its own track (Wolverine by
2026-12-31, the engine-free API on preview.11). That work is not re-planned here.

### 8.1 How preview versions break (preview.10+)

- [goldpath-versioning](goldpath-versioning.md) D2 already allows breaks on a `0.x` minor or a
  preview bump, with **no compatibility shims**. The upgrade guide is the contract. This RFC
  keeps that rule and adds three constraints:
  1. **preview.10 carries no restructuring break.** It is already a breaking train (Campaign
     R2/R3, Approvals concurrency, the delegation signature, the webhook https default; see
     [the preview.10 guide](../upgrades/0.1.0-preview.10.md)). W0 is additive only.
  2. **One break class per train.** preview.11 carries the outward contracts (W1) beside G1's
     already planned engine-free messaging break. preview.12 carries the platform intake (W3).
     preview.13 re-bases the frozen surface once.
  3. **Every break is a spec change first.** A requirement row changes (with its revision note)
     in the same PR as the code. The upgrade guide section cites the `GPR-` IDs it changes. This
     is the reference standard's "change note lists the IDs" idea, carried by the upgrade guides
     Goldpath already writes (D-27).
- The **1.0 sequence** moves right by the restructuring's length if §9 Q1 is answered as
  recommended:
  - preview.10 → preview.13 → `1.0.0-rc.1`;
  - G4's verdict tables are re-run on the re-based surface;
  - the other gates are unchanged.

### 8.2 What api-portal must do to move (W5)

1. **Stay on `0.1.0-preview.9` until R1 ships** (mid–late February 2027), as §9 Q8 recommends.
   Then step one train at a time: preview.10 (its upgrade guide; Campaign is not composed, so
   mainly the Approvals, Notification and admin read-role sections), preview.11 (problem `code`,
   log schema, messaging engine-free API), preview.12/13 (the intake).
2. **Replace the local engine** with `Goldpath.Approvals`' governed-change surface:
   - six project refs become one package pin;
   - namespace and registration renames;
   - the migration that hands the `approval` schema to the package's migration owner;
   - the materializer kit from `Goldpath.Approvals.Testing`.
3. **Replace `Adapters.Kit`** with `Goldpath.Integration`:
   - move config from `Portal:Adapters:*` / `Portal:Secrets` to `Goldpath:Integration:*`;
   - keep the old data-protection purpose for the S3 document store as a compatibility reader
     until every sealed object is re-sealed.
4. **Swap the scripts.** Call `goldpath spec lint|trace` from `docs-guard.sh` §11/§12 and keep
   the portal-only inventories.
5. **Thin the tests.** The tenant-isolation sweep and the pack-floor tests become subclasses of
   the Goldpath harnesses, with the portal's seed and its pack types.
6. **Pin the catalogue.** The portal's `.specdrift/goldpath-manifest.v1.schema.json` vendored
   copy is deleted once #582 is fixed, and its own `scope: service` scenarios run in its CI.
7. **Update the docs in the same changes**, as the portal's own rule requires:
   - repo-structure, overview and configuration;
   - RFC-0001 §11.2–§12 and RFC-0005;
   - ADRs P-0004/0005/0011/0012 superseded where they move;
   - spec-trace paths for SPEC-GOV-001, SPEC-ADP-001, SPEC-ORG-004, SPEC-REP-002 and
     SPEC-CMP-001.

### 8.3 This RFC's own DoD

- [ ] Merged by the owner: the acceptance.
- [ ] ADR-0016 written and accepted (W0's first PR).
- [ ] An open thread opened in `../strategy/open-threads.md` carrying W0–W5 with their triggers.
- [ ] One issue per wave on the `0.1.0-preview.10` … `preview.13` milestones.

---

## 9. Owner decisions this merge accepts

Each question has a recommendation, and the text above is written to it.

| # | Question | Recommendation | Why |
|---|---|---|---|
| Q1 | Restructure **before 1.0** (shift `1.0.0-rc.1` by about one quarter and re-base the G4 freeze once), or ship 1.0 as-is and restructure for 2.0? | **Before 1.0** | 1.0 freezes names. A spec-first 2.0 would mean breaking every adopter twice. G4's review is 2,136 of 3,349 lines in and would be re-run once, not thrown away |
| Q2 | Scenario format: **Arazzo 1.0** (OpenAPI Initiative workflow spec) with JSON Schema expectations and a small `x-goldpath` extension for logs, spans and messages, or a home-grown YAML format like the reference standard's? | **Arazzo** | ADR-0002 forbids a custom DSL. Arazzo has tooling and models know it. The log/span extension is the only part that is ours |
| Q3 | The runner's language: Python standard library (neutral, versioned with the specs, like the gates already in `scripts/`), or a .NET tool? | **Python stdlib**, packaged as a container image | A .NET runner cannot prove the specs are language-neutral. Python is already a gate language here (`license-gate.py`, `merge-tier.py`) |
| Q4 | Do the specs live in this repository, or in their own (`qorpe/goldpath-spec`)? | **This repository** until a second implementation is committed | One PR changes spec and code together. Splitting is cheap later, because `spec/` has no build dependency |
| Q5 | Maturity: the three axes of §4.1, with `[Experimental]` kept and tied to them? | **Yes** | It makes the "implemented" column of the RFC index honest, and gives G4 a per-module meaning |
| Q6 | Requirement ID form `GPR-<PREFIX>-<NNN>`? | **Yes** | It cannot collide with `GPnnnn`, `GPCnnnn` or `SPECnnnn` |
| Q7 | Small decisions: keep them in RFC §9 tables and `open-threads.md`, or add an append-only decisions log? | **Keep Goldpath's way** | `open-threads.md` already carries trigger and proof per item, which an append-only log does not |
| Q8 | api-portal moves **after R1** (from March 2027), not during it? | **After R1** | R1's product core is due mid–late February. Moving during R1 puts three trains of breaks on the critical path |
| Q9 | The governed-change engine: merge into `Goldpath.Approvals`, or ship as `Goldpath.Governance`? | **Merge** (C1) | One approval vocabulary. The Bulk/Approvals naming clash already shows the cost of two |
| Q10 | The adapter kit: a new opt-in `Goldpath.Integration`, or fold into ServiceDefaults? `IDocumentStore`/`IMalwareScanner` into the FileExchange family? | **New package; yes** | ServiceDefaults is the floor every app composes. Outbound adapters are opt-in. Documents are files |
| Q11 | Config keys: keep `Goldpath:<Module>:<Key>` and define a logical name per key in the spec, or rename to a dotted logical form? | **Keep**; add the logical name as metadata only | Goldpath's keys are already uniform. A rename would break every adopter for no outward gain |
| Q12 | The problem body: add a required `code` (upper snake case) and a `type` URI per code from a catalogue? | **Yes, on preview.11** | Clients cannot branch on `title`. Campaign's free-form `errorCode` and the admin `{ok,message}` show the gap. Additive for readers, a break only for tests that snapshot the body |

---

## Appendix A: the two-way differences matrix

Direction:

- **→GP**: the reference standard has it and Goldpath lacks it.
- **←GP**: Goldpath has it and the reference standard lacks it, or does it differently.
- **≠**: both have it, done differently.

Verdicts:

- **keep**: Goldpath's way stays.
- **adopt**: take the approach.
- **merge**: both, combined.
- **owner**: §9 decides.

Size is the gap's cost if adopted or merged (S/M/L). The reference standard's evidence paths are
kept in the owner's private companion note, not here (IP rule).

### A.1 Modules and their maturity

| # | Dir | Difference | Verdict | Reason | Goldpath evidence | Size |
|---|---|---|---|---|---|---|
| D-01 | →GP | One machine-readable catalogue of every module with status, tier and wave | **adopt** (generated) | Goldpath's module list is spread over five hand-kept places (RFC index, coverage matrix, README train table, modules-and-infrastructure guide, console registry) | `docs/rfc/README.md`, `docs/strategy/coverage-matrix.md`, `docs/guide/modules-and-infrastructure.md` | M |
| D-02 | →GP | A per-module descriptor (id, prefix, deps, config keys, per-implementation status) validated by a schema | **adopt** | It is the input the catalogue, the CLI wizard and specdrift's `drift.yaml` can all derive from | `templates/**/.specdrift/drift.yaml`, csproj `<Description>` | M |
| D-03 | →GP | Separate axes for catalogue status, spec stability and implementation status | **adopt** | "implemented" in the RFC index conflates them; Approvals and FileExchange are "implemented" and all `[Experimental]` | `docs/rfc/README.md`, `docs/strategy/api-review-1.0/` | S |
| D-04 | ≠ | Promotion rule: the reference standard promotes on passing scenarios; Goldpath on RFC DoD + G4 verdicts | **merge** | Scenario pass for `preview`, plus a train without a spec break and G4 for `stable` | `docs/rfc/goldpath-ga-readiness.md` | S |
| D-05 | ←GP | Goldpath composes modules through one manifest with compile-time absence; the reference standard has a per-service manifest with runtime `enabled` switches | **keep** | ADR-0001's compile-time absence is stronger (no dead code, no switch to forget) | `schemas/manifest/v1/`, ADR-0001 | — |
| D-06 | ←GP | Goldpath ships 25 packages, 24 on NuGet; every reference-standard module is still experimental and its kit is unpublished | **keep** | Goldpath's maturity is real and published; the restructure must not stall shipping | `packages/README.md`, `CHANGELOG.md` | — |
| D-07 | ≠ | Module granularity: the reference standard splits the service floor into about twelve modules (config, error model, logging, health, tracing, metrics, context…); Goldpath has one `ServiceDefaults` + `ApiDefaults` | **merge** | Keep the two packages (one call, ADR-0003); give them **several specs** (one per contract), so each contract matures on its own | `packages/Goldpath.ServiceDefaults`, `packages/Goldpath.ApiDefaults` | M |
| D-08 | ←GP | Goldpath has domain-heavy modules the reference standard only plans (Campaign, Bulk, Archival, Approvals, FileExchange, Jobs, Notification, Locking, Idempotency, AuditTrail, MultiTenancy) | **keep** | These are Goldpath's value; W2 specifies the ones a product composes first | `packages/` | — |
| D-09 | →GP | "A module is written only when a real project needs it" as a stated rule | **merge** | Goldpath already acts this way (the pilot product drove Approvals v2 and Campaign R2/R3); make it a catalogue field (`drivenBy`) instead of a new rule | `docs/rfc/goldpath-approvals-v2.md` | S |
| D-10 | ←GP | Ring A/B/C layering with dependency direction | **keep** | It is a clearer dependency rule than the reference standard's tiers | `docs/strategy/foundation.md` | — |

### A.2 Library feature set per module

| # | Dir | Difference | Verdict | Reason | Goldpath evidence | Size |
|---|---|---|---|---|---|---|
| D-11 | →GP | Each module spec carries two tables: what the platform provides, and what the kit adds | **adopt** into RFC §2 Seam Map | Goldpath's Seam Map already says "READY-MADE vs written by Goldpath" in prose; tabulate it per requirement | `docs/rfc/goldpath-idempotency.md` §2 | S |
| D-12 | →GP | Numbered, testable requirements per module | **adopt** | Today the promise lives in RFC prose and tests; nothing maps one to the other | `docs/rfc/*.md` | L (W2) |
| D-13 | →GP | Never-reused IDs, a retired-IDs list and a structure check | **adopt** | Cheap, and it makes traceability durable | — | S |
| D-29 | →GP | A secrets module and an outbound HTTP client module with auth kinds | **adopt** as `Goldpath.Integration` (C2) | api-portal grew exactly this | `packages/Goldpath.ServiceDefaults` (resilience only) | M |
| D-30 | →GP | A compatibility-key mechanism (`compat.v1-*` keys with removal dates) | **keep Goldpath's way** | Pre-1.0 Goldpath ships no shims (versioning D2); after 1.0, `[Obsolete]` + the support window covers it | `docs/rfc/goldpath-versioning.md` | — |
| D-46 | ←GP | Public API ledgers per package (`PublicAPI.Shipped/Unshipped.txt`, RS0017) and the 1.0 API review | **keep** | The reference standard's kit has no equivalent API ledger | `packages/*/PublicAPI.*.txt`, `docs/rfc/goldpath-1.0-api-review.md` | — |
| D-47 | ←GP | Mutation gates per package and a measured performance write-up | **keep** | Stronger than a weekly mutation report | `stryker/`, `packages/*/ops/*-benchmarks.md` | — |
| D-50 | →GP | A public test seam per module (contract kits, harnesses) | **adopt** | api-portal reaches Jobs internals by reflection; C4 needs a seam | `packages/Goldpath.Jobs` (internal constructors) | M |

### A.3 Spec-first and conformance

| # | Dir | Difference | Verdict | Reason | Goldpath evidence | Size |
|---|---|---|---|---|---|---|
| D-14 | →GP | Scenarios as data (request, expected status/body/headers/logs/spans) | **adopt, in Arazzo** (§9 Q2) | ADR-0002: an industry format, not a DSL | `tests/Goldpath.Messaging.Conformance` (.NET-only) | L |
| D-15 | →GP | One runner, versioned with the specs, black-box against a container | **adopt** (§9 Q3) | It is what makes "language-neutral" checkable | — | L |
| D-16 | →GP | Expected-failures file with a mandatory issue link; an unexpected pass fails | **adopt** | It turns a gap into a tracked issue instead of a skipped test | — | S |
| D-17 | ≠ | Reference app: hand-written in the reference standard's kit (against its own rule); Goldpath proves the template through the GM matrix | **merge, Goldpath ahead** | Generate the reference app with `goldpath new` from a fixed manifest; ADR-0008 already proves generated shapes | `.github/gm-shapes.yml`, `docs/strategy/golden-manifests-v1.md` | M |
| D-18 | ←GP | Goldpath's bus conformance suite runs two engines side by side with a differential and a mixed fleet | **keep** | Nothing in the reference standard proves an engine swap; the runner sits above it, not instead of it | `tests/Goldpath.Messaging.Conformance` | — |
| D-19 | →GP | A conformance report as a release artefact (evidence pack) | **adopt** | Fits beside the SBOM and provenance the train already ships | `scripts/sbom.sh` | S |
| D-20 | →GP | `scope: service`: a subset of scenarios each adopter runs in its own CI | **adopt** in W4 | It gives an adopter proof that its own app still honours the contracts after it customises them | templates' `.claude/` stop gate | M |
| D-48 | ←GP | Spec authoring for adopters' business rules (specanchor cards, `goldpath spec ready`) | **keep** | The reference standard specifies modules only, not an adopter's domain | `docs/rfc/goldpath-authoring.md`, `schemas/specanchor/` | — |

### A.4 CLIs and tooling

| # | Dir | Difference | Verdict | Reason | Goldpath evidence | Size |
|---|---|---|---|---|---|---|
| D-21 | ≠ | The validator embeds its own copy of the manifest schema (#582); the reference standard validates every schema and every fenced example in its docs | **adopt** (fix #582 + validate fenced examples) | A stale embedded schema is a silent wrong answer to every AI skill calling `spec_validate` | `tools/Goldpath.Cli/SpecdriftGate.cs`, issue #582 | S |
| D-22 | ←GP | `goldpath add feature` as an anchor-driven transform verified by specdrift and rolled back whole; `db`, `export compose`, `discover`, `check` | **keep** | Richer than the reference standard's CLI, whose upgrade/init/doctor are not built | `docs/guide/cli-reference.md` | — |
| D-23 | →GP | `upgrade` and `doctor` verbs | **merge** | `goldpath upgrade` reads the upgrade guide's `[schema]`/`[code]` markers; `doctor` = `check` + environment. Not urgent | `docs/upgrades/` | M |
| D-25 | ←GP | An MCP server for deterministic tools (specdrift `mcp`) | **keep** | Already shipped; the reference standard's MCP adapter is optional and newer | `docs/rfc/spec-engine-v1.md` | — |
| D-26 | →GP | SARIF output from the CLI | **adopt** | One line in code-scanning; cheap | `tools/Goldpath.Cli` | S |
| D-49 | ←GP | A deterministic merge-tier classifier and an independent review agent with fixed classes | **keep** | The reference standard relies on lanes and code owners | `scripts/merge-tier.py`, `scripts/review-agent.sh` | — |

### A.5 Templates and scaffolding

| # | Dir | Difference | Verdict | Reason | Goldpath evidence | Size |
|---|---|---|---|---|---|---|
| D-40 | ←GP | `dotnet new` template pack with two layouts, a worker, an AppHost, and proven shapes per PR | **keep** | The reference standard's kit ships one layout and refuses the others | `templates/`, `.github/gm-shapes.yml` | — |
| D-41 | →GP | Three architecture profiles stated once in the standard (layered, feature slices, modular monolith) | **merge** | Goldpath has vertical-slice and clean-architecture; a modular monolith is what the first product actually is (one host, many modules); RFC-0005's upstream asks (second-module scaffolding, non-sample context name) are this | `templates/`, api-portal RFC-0005 §8 | M |
| D-42 | ←GP | Every module ships an ops pack (runbook, board, bench) | **keep** | "No runbook = no module" is ahead | `packages/*/ops/` | — |
| D-43 | ←GP | Skills ship inside the template, versioned with the standard, and are eval'd | **keep**; **adopt** the rule "measure with and without, including a should-not-use task" | Goldpath evals exist; the negative-task rule is a cheap improvement | `evals/skills/`, ADR-0007 | S |

### A.6 Analyzers

| # | Dir | Difference | Verdict | Reason | Goldpath evidence | Size |
|---|---|---|---|---|---|---|
| D-24 | ≠ | Goldpath has 50 Roslyn diagnostics; the reference standard's kit enforces architecture by tests and names rules by requirement ID | **merge** | Keep the analyzers (shift-left, IDE-visible); each cites the requirement it enforces, so a spec row's verifier can be an analyzer | `analyzers/Goldpath.Analyzers/AnalyzerReleases.Shipped.md` | M |
| D-44 | →GP | Docs counts derived, not hand-kept (`ai-sdlc-status.md` still says 42 analyzer rules; the shipped and unshipped ledgers hold 50 ids) | **adopt** | The catalogue generator writes the count | `docs/strategy/ai-sdlc-status.md`, `analyzers/Goldpath.Analyzers/AnalyzerReleases.*.md` | S |
| D-45 | →GP | Architecture rules on the reference app (layer dependencies) | **owner** (low) | The templates' layouts would benefit, but GP2001 + `product-guard.sh` cover the platform boundary already | `scripts/product-guard.sh` | S |

### A.7 Outward contracts

| # | Dir | Difference | Verdict | Reason | Goldpath evidence | Size |
|---|---|---|---|---|---|---|
| D-31 | →GP | Error body as a schema with a required machine `code` and a `type` catalogue | **adopt** (§9 Q12) | Goldpath has RFC 9457 + `traceId`/`correlationId`, but no code catalogue; three shapes coexist (problem, admin `{ok,message}`, campaign `errorCode`) | `packages/Goldpath.ServiceDefaults`, `docs/rfc/goldpath-admin-contract.md` | M |
| D-32 | →GP | A log record schema (one JSON line, required fields, truncation markers) | **adopt** | Goldpath defines none; span tags are ad-hoc `goldpath.*` names per package | `packages/Goldpath.Messaging/Filters.cs`, `docs/ops/trace-correlation.md` | M |
| D-33 | ≠ | Health: the reference standard has live/started/ready with a body schema; Goldpath has `/health/live` + `/health/ready`, and MultiTenancy exempts `/alive`, a path that does not exist | **merge** | Keep Goldpath's two routes (Aspire's convention), add the body schema, fix the `/alive` inconsistency | `packages/Goldpath.ServiceDefaults/GoldpathServiceDefaultsExtensions.cs` | S |
| D-34 | →GP | Inbound trace context untrusted by default, with an allow-list of internal hosts | **owner** | A real security posture choice; Goldpath accepts inbound `traceparent` and correlation by config today | `packages/Goldpath.Abstractions/GoldpathHeaders.cs` | S |
| D-35 | ←GP | Off-request work linked by span links (`TraceLink`), sampling by profile | **keep** | Ahead | `packages/Goldpath.Sdk`, `docs/ops/trace-correlation.md` | — |
| D-36 | ≠ | Config keys: one dotted logical name bound per platform vs Goldpath's uniform `Goldpath:<Module>:<Key>` | **keep** (§9 Q11) | Already uniform; add logical names as metadata | package READMEs | S |
| D-37 | →GP | Security counters with fixed names (authentication failures, authorization denials) | **adopt** | Cheap; Goldpath's meters are per package | `packages/Goldpath.Auth` | S |
| D-38 | ←GP | A frozen, revisioned admin HTTP contract with route-contract tests | **keep** | The reference standard has no operator API | `docs/rfc/goldpath-admin-contract.md` | — |
| D-39 | ←GP | Integration-event contracts per app (`<Name>.Contracts`) and the bus wire contract S4 | **keep** | Ahead | `docs/rfc/goldpath-event-contracts.md` | — |

### A.8 Docs, catalogue and process

| # | Dir | Difference | Verdict | Reason | Goldpath evidence | Size |
|---|---|---|---|---|---|---|
| D-27 | →GP | A release change note that lists the requirement IDs, scenarios and schemas changed, each marked breaking or not | **merge** | Goldpath's upgrade guides are more useful to adopters; add the ID list | `docs/upgrades/` | S |
| D-28 | ≠ | Decisions: the reference standard keeps an append-only numbered decisions table and an empty ADR folder; Goldpath has 15 ADRs, RFC §9 owner answers and `open-threads.md` with triggers | **keep** (§9 Q7) | Goldpath's is ahead: each deferral carries its trigger and its proof | `docs/adr/`, `docs/strategy/open-threads.md` | — |
| D-51 | →GP | Protected verification paths: scenarios, gates and CI config may not change in the same MR as the implementation | **merge** | Goldpath's merge tiers already put gates in Tier C; add "a scenario changes in its own PR" for spec'd modules | `.github/merge-tiers.yml` | S |
| D-52 | ←GP | Live ledgers reconciled with GitHub by a gate (`ledger-check.sh`), schema honesty (`schema-honesty.sh`) | **keep** | Ahead | `scripts/ledger-check.sh`, `scripts/schema-honesty.sh` | — |

(Row numbers D-01 … D-52 are stable identifiers for discussion. They are grouped by area, so
they are not in numeric order.)

**Count:** 52 differences, 26 →GP, 18 ←GP and 8 ≠. Verdicts:

- **keep**: 21.
- **adopt**: 19.
- **merge**: 10. Every merge keeps Goldpath's half, so Goldpath's way stays, wholly or in part,
  in 31 rows.
- **owner**: 2. Plus the twelve questions of §9.

## Appendix B: where Goldpath is ahead

1. **It ships.** 24 packages on NuGet on one train, with a CHANGELOG and upgrade guides per
   train. Nothing on the reference standard's side is published.
2. **Compile-time composition.** A disabled module does not exist in the app (ADR-0001). The
   reference standard switches modules at runtime.
3. **Proven shapes.** The golden-manifest matrix generates and runs every template shape on
   every PR (ADR-0008). The reference standard's kit hand-writes its reference app.
4. **Engine conformance with a differential and a mixed fleet.** Two bus engines are proven
   against each other, wire-compatible both ways.
5. **Domain modules.** Campaign, Bulk, Archival, Approvals, FileExchange, Jobs and Notification
   exist, are mutation-gated and benchmarked. The reference standard plans them for its later
   waves.
6. **An operator surface.** A frozen admin contract and an embedded console.
7. **Public-API discipline.** PublicAPI ledgers, a surface-freeze gate and a line-by-line 1.0 API
   review.
8. **Decision hygiene.** ADRs, RFCs with owner-answered questions, and an open-threads ledger
   where every deferral names its trigger and its closing proof, reconciled with GitHub by a gate.
9. **Adopter-side spec authoring.** specanchor cards and `goldpath spec ready` for an adopter's
   own business rules.
10. **A deterministic merge policy and an independent review agent.**

Goldpath's real gap is narrower than "follow the reference standard". Its promises are written
as prose and proven by .NET tests that only a .NET reader can audit. Its catalogue and its
outward contracts are scattered or missing. Waves W0–W2 close exactly that. W3 brings home what
the first product had to build for itself.
