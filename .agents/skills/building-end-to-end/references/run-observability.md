# Run Observability Contract

Use this contract to provide a glanceable local view of a Build End-to-End run without creating a second source of truth.

The dashboard artifact is mandatory for every Build End-to-End project run, not opt-in. Initialize it with the authorized controller ledger/run ID during onboarding, then refresh at meaningful transitions and session start/end. Do not wait for implementation. A menu-only invocation without a goal creates no dummy run. If exact writes are unavailable, show the projection inline and explicitly mark durable dashboard creation pending; do not claim it exists. At the first successful sync, deliver the rendered dashboard in the current conversation using the opening policy below. See [project-lifecycle.md](project-lifecycle.md).

## Projection, never authority

Authoritative order:

```text
actual repository/current external/rendered state + fresh evidence
-> validated controller ledger
-> confirmed specification/plan/task/interface/design-contract state
-> human projections
```

Dashboard/progress state cannot grant permissions, prove tests/design, freeze/change an interface or design identity, establish runtime ownership, resolve drift, or advance completion by itself.

## Human language

Use the user's active conversation language for dashboard labels, stage/task titles, checkpoint summaries, next action and final human reports unless repository convention requires another language. Stable machine IDs/enums/commands/paths/hashes/U-/S-/IC-/design identities stay unchanged internally.

For a Russian run, ordinary dashboard prose is Russian. Product/framework names, protocol IDs, `DESIGN.md` and G1-G4 may remain literal.

## Files

Only when exact run-state paths are writable may controller create:

```text
.matreshka/runs/<run-id>/dashboard-state.js
.matreshka/runs/<run-id>/dashboard.html
```

The dashboard uses the Matreshka Agent visual identity. The package synchronizer may upgrade an exact, unmodified prior packaged layout while retaining run data and leaving customized layouts intact. For a new run copy the packaged HTML and initialize state from the packaged state template. The HTML body/layout is immutable after copy **except** the machine-owned visible summary (between `<!--MATRESHKA_SUMMARY_START-->` and `<!--MATRESHKA_SUMMARY_END-->`) and the script snapshot delimited by:

```text
/*MATRESHKA_SNAPSHOT_START*/
/*MATRESHKA_SNAPSHOT_END*/
```

Refresh both blocks together from the same validated state. Escape text as HTML in the visible summary and serialize the script snapshot for an HTML script context. The summary shows progress and the next action even when the viewer disables JavaScript.

If run-state writes are unavailable, keep the same information inline/progress and state that the dashboard is unavailable.

## A1 — embedded last-known-good snapshot

The dashboard must remain useful when sibling `dashboard-state.js` cannot be loaded by the host viewer (`data:`/preview/file restrictions, missing sibling resource, temporary read error).

Therefore:

1. `dashboard-state.js` remains the fresh projection when reachable;
2. `dashboard.html` carries the last-known-good synchronized snapshot inside the marked block;
3. the page renders the embedded snapshot immediately, then overlays live state when the sibling script loads;
4. show the time of the displayed data in live and offline views. If a manual refresh fails, keep those data visible and show a short refresh message;
5. a render exception must not permanently kill future polling;
6. a broken new state must never overwrite the last valid embedded snapshot.

Snapshot state is still projection only. It cannot supersede ledger/current evidence.

## A2 — atomic run-state synchronizer

When the current host exposes the active Matreshka package path and local command execution for authorized run-state writes, prefer:

```text
python3 -B <plugin-root>/scripts/sync_run_state.py \
  .matreshka/runs/<run-id>
```

Run it after a meaningful dashboard-state update and before relying on the projection for handoff/recovery.

The helper is intentionally narrow:

- parses/validates `dashboard-state.js`;
- checks deterministic stage/projection invariants;
- derives only non-semantic exact timestamps that are mechanically provable;
- atomically rewrites normalized dashboard state;
- atomically refreshes the embedded HTML snapshot;
- leaves the previous last-known-good dashboard untouched on validation failure.

It **does not** start a server, bind a port, open a browser, install anything, kill processes, modify product code/tests/ledger/`DESIGN.md`, use Git/network/secrets/remotes, or grant authority.

The command itself requires the same run-state write + local-command authority already needed for those changes. If executing the helper is unavailable, use an equivalent host-native atomic write/validation path and record the weaker guarantee; never pretend synchronization ran.

## A3 — stage transition invariants

`stageOrder` is explicit state, not model memory. Default development order:

```text
source -> g1 -> spec -> g2 -> plan -> implementation -> review -> technical -> g4 -> finish
```

Rules:

1. duplicate stage IDs are invalid;
2. a stage with `ACTIVE`/`IN_PROGRESS` needs an exact `startedAt`;
3. two active stages are invalid unless the exact pair appears in `stateIntegrity.allowedConcurrentStagePairs`;
4. an earlier stage may not remain active after a later sequential stage has started;
5. the synchronizer may fill a missing `finishedAt` **only** when the stage is already semantically terminal and an exact later `startedAt` (or exact run `finishedAt`) proves the timestamp;
6. the synchronizer must never convert `ACTIVE`, `PARTIAL`, `BLOCKED`, `FAILED`, etc. into `PASS` merely because work moved forward;
7. contradictions block snapshot refresh and return to controller reconciliation.

This distinction is intentional: mechanical time/state consistency may be derived; semantic success may not.

## State integrity metadata

Project compact integrity state:

```text
stateIntegrity.status                  PASS | PARTIAL | PENDING
stateIntegrity.findingsCount
stateIntegrity.lastSyncedAt
stateIntegrity.snapshotUpdatedAt
stateIntegrity.normalizations[]
stateIntegrity.allowedConcurrentStagePairs[]
stateIntegrity.source
```

`PARTIAL` means safe mechanical normalization occurred or a non-blocking warning remains. A hard contradiction causes synchronizer failure and preserves the previous snapshot.

## Safe state shape

Project only compact user-benefit fields:

- run ID/title/locale/scenario/mode/profile/tier;
- summarized effective authority;
- `stageOrder`, stage/task status and timing;
- U requirement counts / brief coverage;
- security proof counts;
- latest authoritative test counts;
- technical verification and blind acceptance;
- delivery status versus process rigor and explicit rigor degradations;
- G2 evidence class without allowing a projection to upgrade the historical gate;
- browser/E2E status when applicable;
- Project Intelligence summary;
- Design Intelligence summary;
- timing/timestamps when evidenced;
- token usage only from host counters;
- state-integrity metadata;
- last verified checkpoint and exact next action;
- offset-aware `updatedAt` when available.

Never project secrets/env contents, credentials/cookies/private payloads/customer data, raw prompts/hidden reasoning, raw logs, full topology/interface/design history, private screenshots, personal browser data, or permission-expanding prose.

## Project Intelligence metrics

Recommended compact object:

```text
intelligence.topologyStatus
intelligence.areaCount
intelligence.affectedAreas
intelligence.currentArea
intelligence.interfacesTotal
intelligence.interfacesFrozen
intelligence.interfaceStatus
intelligence.runtimeStatus
intelligence.runtimeServices
intelligence.docsStatus
intelligence.specialist
intelligence.contextGuarantee
```

Recommended completion object:

```text
deliveryStatus: COMPLETE | PARTIALLY_VERIFIED | BLOCKED | HANDOFF_REQUIRED | ...
runRigor: FULL | DEGRADED
rigorDegradations: [G2_INDEPENDENCE, ...]
g2EvidenceClass: CLEAN_FRESH_NATIVE | CLEAN_FRESH_EXTERNAL | CLEAN_DEGRADED_INLINE | GAP | BLOCKED
```

The dashboard/progress may display these fields, but neither projection may
promote `CLEAN_DEGRADED_INLINE`; remove a degradation; or derive `RUN_RIGOR=FULL`.

Counts come from validated controller state. Runtime status is descriptive. Specialist labels add no authority/budget. Drift/conflict statuses stay visibly non-green.

## Design Intelligence metrics

Recommended compact object:

```text
design.relevant
design.status
design.contractPath
design.identity
design.direction
design.prototypeStatus
design.contextGuarantee
design.reviewStatus
design.visualStatus
design.driftStatus
design.screensChecked
design.evidenceCount
design.blockedReason
```

Root `DESIGN.md` path/identity come only from controller state. Prototype existence is not production approval. Design review/visual state never implies E2E or G4 PASS. Apple-inspired design core is never shown as an Apple visual-style badge.

## Timing metrics

Timing is evidence-backed observability, not model memory.

When host exposes a trustworthy clock:

1. record run start before first state-changing action;
2. record meaningful stage/task transition timestamps when they actually occur;
3. record finish only at terminal local status/handoff;
4. derive wall-clock from exact timestamps;
5. derive implementation/fix/reverify time only from known intervals.

Use `EXACT`, `PARTIAL`, `UNAVAILABLE`. Never call wall-clock active compute time. Do not use an arbitrary idle-gap heuristic as exact development time; if active intervals are not known, report wall-clock and the limitation.

## Token/usage metrics

At stage entry/exit and model-call completion actively sample host usage. Record actual skill invocations at dispatch. Apply [stage-activity.md](stage-activity.md) for counters, attribution and offline capture. Runtime token counts remain host telemetry only:

- `EXACT` — all relevant compatible counters are available and aggregate without double count;
- `PARTIAL` — exact observed subset only;
- `UNAVAILABLE` — no authoritative compatible counter.

Never estimate runtime tokens from characters, byte budgets, time, message count or model family. Static context-budget tooling measures package bytes only and must not be displayed as runtime token usage.

## Проекция оптимизации контекста

Когда source-qualified peer Context Optimizer доступен, проецируй только компактный `contextOptimizer` object. Перед вызовом/объяснением прочитай `../orchestrating-subagent-work/references/context-optimizer.md`.

Разделяй измерения:

- `usage.*` — токены текущего Matreshka run из host/provider counters;
- `contextOptimizer.runtimeMeasurement` — диагностика текущего контекста только при семантике `CURRENT_CONTEXT`;
- `contextOptimizer.staticContext.value` — точные bytes инструкций, не runtime tokens;
- `contextOptimizer.snapshotId/capturedAt` — идентичность source-qualified baseline/projection;
- `contextOptimizer.projectMap.*` — нативная карта и навигационная нагрузка;
- `contextOptimizer.health`/findings/recommendations — advisory state;
- `contextOptimizer.ledger.*` — состояние apply/verification, не controller authority;
- `contextOptimizer.trigger.*` — почему была выполнена последняя проверка и когда рекомендована следующая.

Не прибавляй optimizer runtime context к `usage.totalTokens`. Не превращай `approvalRequired`, pending verification или rollback recommendation в permission/completion state. Raw optimizer reports не помещай в dashboard state.

Пользовательские подписи блока — на русском. Рекомендуемые карточки: «Состояние контекста», «Текущий контекст», «Статические инструкции», «Карта проекта», «Ожидает проверки», «Причина проверки», «Изменения».

Автоматические проверки должны быть event-driven. Controller передаёт наблюдаемые сигналы в peer-команду `auto`; числовые пороги принадлежат Context Optimizer и не дублируются в Matreshka. Не запускать полный аудит на каждом сообщении.

## A4 — context-cost guardrail

Package instruction growth is a separate engineering metric from runtime usage.

Use:

```text
python3 -B <plugin-root>/scripts/check_context_budget.py <plugin-root>
```

against `evals/context-budget.json`.

This gate measures exact UTF-8 bytes for declared hot-path surfaces (`build-entry-core`, `controller-preflight-core`, `ui-design-increment`) plus a single-file ceiling. It intentionally does **not** estimate model tokens.

Budget changes require an explicit reviewed config change. Do not solve a budget failure by deleting safety/acceptance requirements; prefer deduplication, progressive disclosure, moving human rationale out of hot-path instructions, or narrowing mandatory reads.

## Test metrics

Show latest authoritative applicable gate counts, not cumulative RED/GREEN/retry sums. Re-running a suite must not inflate counts.

## Visual/layout requirements

Dashboard must remain readable at desktop/mobile widths without overlap:

- shrink-safe `minmax(0,1fr)` grids;
- long statuses/hashes/paths/task titles/design directions may wrap;
- no giant fixed text for long states;
- localized prominent labels when available;
- hierarchy: progress -> metrics -> stages -> Project Intelligence -> Design/UX -> task flow -> verification/authority -> checkpoint/next action.

Dashboard remains dependency-free.

## Waiting for an answer and completion

When the controller actually asks a gating question, project `waitingForUser: {"question": "..."}` in the user’s language. Clear it to null as soon as the answer is reconciled; recover it from the ledger on resume. Show the same question in the embedded view, tab title and saved summary. A next action alone does not imply waiting. Never include a credential value. COMPLETE needs affirmative technical and blind acceptance, G1, G2, plan/G3, G4 and no unfinished product stage/task or pending question. Preserve the prior snapshot on contradictory input. Git publication remains separate.

## Update events

Update projection after meaningful controller transitions, not every thought:

- mode/envelope/ledger init;
- Project Intelligence init/material refresh;
- design relevance/recon/`DESIGN.md`/direction/identity changes;
- source brief/requirements/G1;
- spec/G2;
- plan/interface freeze/context routing/G3;
- task launch/return/review/fix when state materially changes;
- technical verification;
- Design Review/Visual Design Check;
- G4;
- Design Drift Gate;
- Documentation Drift Gate;
- blocker/stop/rescope/handoff/finish.

After writing `dashboard-state.js`, perform the atomic synchronization step when that mechanism is available/authorized. A synchronization failure is an observability blocker to reconcile, not proof that product work failed.

## Opening/serving policy

Deliver the panel in the same chat turn as the first successful sync, even during the interview. On session start or “покажи прогресс”, repeat delivery for the reconciled run. At ordinary transitions refresh the existing view or snapshot without opening more tabs. At session end include the latest link with the checkpoint.

1. Inspect the active client's actual preview capabilities. If it provides a user-visible HTML preview, artifact pane or embedded browser, invoke it on the synchronized dashboard. For a URL-only pane, use a private preview address returned by the host for this file. If the host needs a local preview process, use it only within existing process/port authority and scope it to the dashboard files. A headless test tab, source editor or successful file write does not show the user the page. Reuse this run's pane. Confirm that the rendered project title and next action are visible when inspection is available. Say “открыта” only after the host confirms display.
2. In the reply, give one descriptive, clickable action in the user's language, e.g. **Открыть прогресс проекта**. Use a real user-accessible preview target. When auto-open fails, proceed directly to link delivery. In a hosted chat that cannot access the workspace path, attach the synchronized HTML through the host's private file/HTML artifact mechanism and link its returned target. The embedded state travels with that one file. If the host only downloads the file, label the action **Скачать снимок прогресса** and say to open the downloaded file in the browser. Refresh any exported copy before linking it again.
3. In a local client that supports clickable browser file links to the same filesystem, use the URL-encoded local browser link printed by `sync_run_state.py`, or the client's documented rendered-file link syntax. A remote machine's file URL or localhost is not a user link. Do not wrap the action in a code block, print HTML source, invent a URL, or ask beginners to copy a path into an address bar.
4. If the client has no usable viewer, file link or attachment channel, show the current stage, last checkpoint and next action directly in chat. If sync failed, identify any linked previous snapshot as stale. If no dashboard was saved, say so and omit the link. Never publish the project, install a viewer or launch an external browser just to deliver progress. Engineering/design success is independent of display.

## Reconciliation

On resume/mismatch:

1. inspect actual state/fresh evidence;
2. reconcile controller ledger;
3. reconcile source requirements/G1-G4;
4. reconcile Project Intelligence;
5. reconcile current `DESIGN.md` identity/design evidence/drift;
6. reconcile timing/usage only from trustworthy records;
7. validate stage/projection invariants;
8. refresh dashboard state/snapshot only when authorized;
9. record mismatch + exact next action.

A stale or broken screen is an observability defect, never proof that product/design is complete or incomplete.

At launch apply the [panel refresh, language and version check](stage-activity.md#panel-refresh-language-and-package-updates) contract. Stage details and the current plan stay open.
