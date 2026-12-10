# ADR-006: Context Inspector and Investigation Replay

- Status: **Accepted** (2026-12-04)
- Deciders: Vigil maintainers
- Evidence: `web/vigil-ui/src/investigation/{replay,diff,packets}.test.ts`, `src/features/inspect.browser.test.tsx`,
  `e2e/replay.spec.ts`, `tests/Vigil.Api.Tests/InvestigationApiTests.cs`, the golden-history replays
- Related: [ADR-003](0003-live-ui-transport.md) (one event log for live, resume and replay), [ADR-005](0005-frontend-stack-and-visual-style.md),
  [architecture §11](../architecture.md)

## Context

Two features teach how Vigil works: show exactly what each agent was given (selective context), and replay a
finished investigation step by step. Everything an investigation did is already an event in the sequenced log
(ADR-003), and every context packet is stored with its SHA-256. Two gaps: conflicts between findings lived only in
workflow state (recorded by in-workflow tools), and nothing in the UI could seek through history.

## Decision

1. **Conflicts are events.** The SOC manager's `record_conflict` / `resolve_conflict` tools add `CONFLICT_DETECTED` and
   `CONFLICT_RESOLVED` to the workflow's event buffer when the domain accepts the change. The buffer is flushed with
   the next model call's events, so no workflow command is added: every golden history recorded before the change
   still replays (kept as is, as the backward-compatibility proof). Both reducers project conflicts and add them to the
   timeline.
2. **Replay is a fold of the same log.** No replay service or stored frames: the browser loads the log through the same
   stream (ADR-003) and folds it with the shared reducer. `ReplayIndex` keeps a snapshot every 50 events, so any
   position is the nearest snapshot plus at most 49 events. The cursor is a log position; the URL carries the event's
   sequence number (`/investigations/{id}/replay?seq=N`), so a link opens that exact step. The replayed workspace is the
   live workspace component, read-only.
3. **Key moments are derived, not annotated.** Start, delegations, the parallel fan-out (the first time two or more
   specialists run at once), conflicts, approval requests, human decisions, the report and the end are computed from
   events and projections while indexing.
4. **The browser verifies packets.** The Context Inspector lists packets from `CONTEXT_TRANSFERRED` events, loads each
   from the API, recomputes its SHA-256 (Web Crypto) and compares it with the stored hash and the one the event log
   recorded when it was sent. Token use is shown against the agent's policy budget from the published catalog.
5. **Diff in the browser.** A longest-common-subsequence line diff, shown side by side, against the agent's previous
   packet (over time; the API names it) or any other packet (between agents). Removed lines are red with "−", added
   lines blue with "+" (apart for red-green colour blindness; the markers carry meaning without colour).

## Consequences

- Replay needs nothing beyond the API of ADR-003; a long log costs one stream read and an in-memory index.
- The replay shows what the event log holds. Findings and evidence content are artifacts (claim-check), shown live in
  the Evidence tab, not per replay step.
- The projector and its payload shapes are now also the replay's contract; changes need both reducers, re-recorded
  runs and these tests.

## Alternatives considered

| Option | Why not |
|---|---|
| Server-side replay endpoint returning frames | A second read path for what the shared reducer already computes; frames would duplicate the log |
| Snapshots stored in the database | Folding is fast enough in the browser; persisted projections are a separate, later concern |
| Conflicts as activities (`EmitAsync`) | Adds a workflow command, breaking replay of existing histories; buffering is enough |
| A diff library | A small LCS diff covers packets of tens to hundreds of lines and is fully tested |
