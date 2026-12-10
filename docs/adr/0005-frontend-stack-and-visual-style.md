# ADR-005: Frontend stack and visual style

- Status: **Accepted** (2026-12-04)
- Deciders: Vigil maintainers
- Evidence: `web/vigil-ui/src/theme.test.ts`; `web/vigil-ui/src/investigation/projector.test.ts`
- Related: [architecture §8, §11](../architecture.md), [ADR-003](0003-live-ui-transport.md)

## Context

The analyst UI has a dashboard, an incident workspace, an agent view and approvals. A first visual pass (dark navy
default, an amber accent, pill badges, the stock shadcn `mira` preset) was rejected as looking like every generated app.
The UI also needs a client for the API (ADR-003), mocks for component tests, and the same read model the server folds.

## Decision

1. **Stack.** React 19.3 + Vite 8, TypeScript 6 strict, TanStack Query (server state) and Router (typed routes),
   Zustand (UI state), shadcn/ui on Base UI with Tailwind v4 (components as source, re-skinned through tokens and
   variants), @xyflow/react 13 + elkjs for the structure graph, Vitest browser mode + MSW for components, Playwright +
   axe for end to end. Every version pinned exactly.
2. **One generator: `@hey-api/openapi-ts`** (not Orval, as the architecture first said). It already generates the
   client from the OpenAPI 3.2 contract (ADR-003) and ships `msw` and `@tanstack/react-query` plugins, so a second
   generator buys nothing. npm `overrides` replace the vulnerable `cross-spawn` and `js-yaml` it pins.
3. **One reducer, two languages.** `src/investigation/projector.ts` ports `InvestigationProjector`. The C# side records
   its fold of every recorded run (`tests/Vigil.Api.Tests/Recordings/*.projection.json`); the UI test folds the same
   events (also in chunks, with redeliveries) and must reach the same state. A change to either needs both.
4. **Visual style: shadcn/ui's own look in its sidebar-08 "inset" frame** (the maintainers' choice, from
   [ui.shadcn.com/blocks/sidebar](https://ui.shadcn.com/blocks/sidebar), after two bespoke directions were built and
   set aside; see Alternatives).
   - Style `base-vega` (the classic shadcn look on Base UI), neutral base colour, Inter, shadcn's radius and density.
     Frame: a collapsible sidebar (app, navigation with the waiting count, the signed-in user with appearance settings)
     and the page in a rounded inset panel with a header (sidebar toggle, breadcrumbs).
   - Light first, dark as an equal theme; first run follows the OS (polarity studies favour dark-on-light text; NN/g).
   - Three deliberate deviations from stock shadcn, all for accessibility and asserted by `theme.test.ts`: form-field
     borders reach 3:1 (WCAG 1.4.11; stock is 1.2:1), light secondary text reaches 4.5:1 on muted fills (stock
     `oklch(0.556)` gives 4.34:1, found by axe), dark secondary text reaches APCA Lc 60 (stock `oklch(0.708)` gives 50).
   - Colour only for meaning, on shadcn's greys: amber means "a human is needed" and nothing else; a true positive is
     the single solid red element; running agents are blue; normal lifecycle states are a glyph and a word. Every status
     has a glyph or shape and a word (WCAG 1.4.1). Severity is a separate shape scale.
   - Atkinson Hyperlegible Mono for entity values standing alone (targets, ids, evidence: 0/O and l/1/I stay apart);
     Atkinson Hyperlegible Next as an opt-in accessibility font. Nothing below 12px.
   - Tables: comfortable rows by default, a remembered compact option for the dashboard.
   - Copy names the action ("Approve containment", "Send back to agents") and uses sentence case.
5. **Agents as a tree with time bars.** The default agent view is an indented delegation tree with one time bar per
   agent on a shared axis (the reading view of Grafana, Temporal, Langfuse); the React Flow graph is the secondary
   "Structure" view. Line style carries state alongside colour: solid neutral done, dashed blue working, dashed outline
   requested, dashed amber waiting for the analyst. To draw it, graph nodes carry `requestedAt`, `startedAt` and
   `finishedAt` (both reducers).
6. **Live data.** The workspace replays an investigation's log from seq 0 through the shared reducer, then follows it
   live (`src/investigation/stream.ts`, not the generated SSE reader): it resumes after the last event it applied,
   reconnects after any drop, a clean close included, until `INVESTIGATION_COMPLETED`, resets its back-off once
   connected and reports its state (catching up, live, reconnecting, finished, not found). Events are applied once per
   animation frame. While agents work, 30 s without an event shows a notice that work is paused and resumes on its own
   (the stream stays up through heartbeats). Commands go through the generated client with an `Idempotency-Key` per
   submission; refusals show the workflow's reason. Lists poll every 3 s; commands refresh them at once.
7. **Evidence and messages.** Two read-only endpoints serve findings and evidence from the artifact store (the same
   views the agents' artifact tools return, without referencing workflow code). The Messages tab builds the Agent
   Communication Explorer from the events (delegations, answers, context packets). The HTTP API writes enums as names.
8. **Tests.** Unit tests in Node (reducer equality with C#, stream resume, contrast). Component tests in Chromium
   (Vitest browser mode) from the recorded runs and against an MSW-mocked API (MSW's Vite plugin serves the worker to
   the test browser only), each with axe: zero serious or critical WCAG 2.2 AA violations, in both themes. End to end:
   Playwright against the stack under Aspire with paced scripted models (`scripts/e2e-ui.ps1`, in `verify-full.ps1`),
   including stopping and restarting the worker mid-investigation.
9. **Contrast is tested.** `theme.test.ts` reads the tokens from `index.css` and asserts WCAG 2.2 AA ratios and APCA Lc
   floors (body Lc 75, secondary Lc 60) for every text/surface pair in both themes, keeps the neutrals neutral (colour
   only for meaning), and fails on text sizes below 12px.

## Consequences

- The look is shadcn's standard; Vigil's character comes from content, meaning colours and plain copy.
- Vendored shadcn components stay stock except the semantic badge variants; upstream updates go through `add --diff`.
- APCA is not yet a standard; WCAG 2.2 AA stays the compliance gate, APCA the design target.
- Open: row-height error rates, monospace for identifier comparison and multi-hour shifts have no controlled studies;
  the density toggle and the hyperlegible option leave room for analysts' feedback.

## Alternatives considered

| Option | Why not |
|---|---|
| Dark-first "sodium night" (first pass) | Rejected as generic; contradicts the polarity evidence; badge overuse |
| "Ledger" (warm light neutrals, IBM Plex, 4px radius, serif report; the style research's recommendation) | Built and gated, but the maintainers preferred shadcn's own look; its evidence (light first, colour only for meaning, 14px floor, glyph + word) carried over |
| Control room (ISA-101 grey, no brand colour) | Strongest on alarm discipline, weakest on craft; 32px default rows contradict "always offer comfortable" |
| Casebook throughout (15/22 body, serif) | Less dense for the dashboard; serif accents are themselves a generated-UI tell outside long-form text |
| Orval + MSW | A second generator next to hey-api; Orval's TypeScript 6 / OpenAPI 3.2 support was not needed |
