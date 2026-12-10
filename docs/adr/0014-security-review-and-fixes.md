# ADR-014: Security review and fixes before any exposure: identity, side doors, untrusted content, spending caps and audit integrity

- Status: **Accepted** (2026-12-08)
- Deciders: Vigil maintainers
- Evidence:
  - Tests: `ApiSecurityTests`, `ForgedCarryTests`, `UntrustedContentTests`, `ApiDatabaseRoleTests`, `SpendingCapTests`,
    `AuditIntegrityTests`, `AppHostModelTests`, and the security cases in `HumanLoopTests`, `ContextBrokerTests`,
    `MemoryRecordsTests`, `MemoryStoreTests`, `PersistenceTests` and `InvestigationApiTests`.
- Related: [ADR-004](0004-human-in-the-loop.md) (approval gate), [ADR-012](0012-persistent-memory.md) (memory),
  [architecture §10](../architecture.md)

## Context

Vigil needs a security review before it is exposed beyond one developer's machine. It has two inputs an attacker can
shape: the alert and telemetry (read by agents) and the API (used by people). It also has one side door: whoever reaches
Temporal can start and steer workflows. The review targets OWASP ASVS 5.0.0 Level 2, the OWASP Top 10 for LLM
Applications 2026 and the OWASP Top 10 for Agentic Applications 2026. OIDC identity, mTLS and a Temporal authorizer come
later.

## How the review was done

1. **2026-12-05:** an independent review of the MVP found 9 issues. A review of the hardening changes made after the MVP
   added 4 more. All were fixed.
2. **2026-12-08, on the code with those fixes:** two reviews that did not see each other's results.
   - Claude Security plugin 0.13.1, whole repository at `medium`: 87 researchers, every finding confirmed by at least two
     verifiers, 3 h 19 min, 11 findings (3 Medium).
   - A manual pass against ASVS 5.0 L2, LLM Top 10 2026 and Agentic Top 10 2026: 7 gaps.
   - The fixes were made in three batches, grouped by cause.
3. Every fix has a test, and each was checked the other way round: with the fix removed (by a mutation that still compiles),
   its own test fails. The three batches of the second round ran 17, 16 and 11 such checks. An automated review of each
   batch found one more issue (log injection in the new refusal log), also fixed.

## Decision

**Identity and the API:**
- Identity headers are honoured only in the `Testing` environment; elsewhere the configured user and roles. An actor name
  has 1–256 characters and no control characters, checked by the API and by the domain for every decision.
- A Docker deployment runs as one fixed local identity, analyst only, with every port on loopback (a change to an
  earlier decision; otherwise there is no usable deployment without OIDC).
- Host filtering (`localhost`, `127.0.0.1`, `[::1]`); Content-Security-Policy, `nosniff` and Referrer-Policy on every
  response, set in `OnStarting` so error responses keep them.
- Deny by default: a fallback authorization policy requires a user wherever an endpoint names no policy; health, system
  info and OpenAPI are explicitly anonymous; the static UI is served before authentication.
- Settings within fixed ranges (`InvestigationLimits`), checked by the API and clamped by the workflow. Idempotency keys
  are bounded, and a reused key with a different decision is 422 (IETF draft -09).
- `/api/agents` no longer returns the prompts. The API connects as `vigil_api`, a read-only login.
- Every refused request (401, 403, and 4xx answers to commands) is logged as a security event with method, path, status,
  actor and endpoint, control characters escaped, never the body.

**Temporal as a side door:**
- The investigation accepts carried-over state only from its own continue-as-new; otherwise it fails with `ForgedCarry`
  before any agent runs. Restored state cannot carry an approval no human gave.
- The dev server runs headless in every mode; `Vigil:Temporal:PublishUi` turns its unauthenticated UI on.
- An id the registry holds for another investigation is refused (409 at the API, `InvestigationExists` in the workflow),
  so a second run never writes into an old record once Temporal has forgotten it.

**Untrusted content reaching agents and memory:**
- Every collaborator's findings and every evidence record carry the untrusted-data notice.
- Memory text puts the analyst's words first and quotes the alert and the agents' report on one line each, at most 1,000
  characters, so untrusted text can never pose as the analyst.
- Embedding input is capped at 4,000 characters. A failed or hung memory lookup (own 10 s deadline) is retried; the last
  attempt builds the context with a visible "memory unavailable" marker and event.
- Memory keeps up to a quarter of a context packet's budget, even when a padded alert fills the rest, and the packet says
  when matching items were left out.

**Spending caps** (OWASP LLM10):
- The budget stops the manager before every round, not only its delegations; `INVESTIGATION_COMPLETED` says why it
  stopped. A continuation carrying a human's approval still runs, so approved containment is carried out.
- Three responses in a row with only policy-refused proposals are tolerated (the `FunctionInvokingChatClient` default),
  the next ends the round.
- A specialist's sub-agents are capped by the investigation's task limit, counted before any runs, so also within one
  response.

**Memory writes and audit integrity:**
- Entities are at most 253 characters (a DNS name) and 32 per item. PostgreSQL data errors (classes 22 and 54) are not
  retried; other failures are retried for at most 30 minutes. Each case is then logged as a failed write.
- A person's text (reasons, answers, instructions, the alert) may hold tabs and line breaks but no other control
  character: refused by the API and by the Update validators, so nothing is recorded.
- A NUL in model text becomes U+FFFD in events, findings and context packets; the in-memory stores refuse NUL as
  PostgreSQL does, so tests fail where production would.
- Events leave the workflow's buffer only after their write succeeded, so a decision never stands without its
  `HUMAN_DECISION` event.

**The approver** (OWASP ASI09):
- A rejected action may be proposed again only with evidence the rejected proposal did not cite.
- The approval card labels the proposal's reason "Agent's rationale (unverified)".

**Browser exposure in development:** the Vite dev and preview servers forbid framing (`frame-ancestors
'none'`, `X-Frame-Options: DENY`), except in Vitest's test mode, whose browser tests run in an iframe.

## Accepted risks (until OIDC, mTLS and a Temporal authorizer are added, unless noted)

- **Temporal trusts whoever reaches it.** The memory curation workflow and the decision Updates take the actor from their
  payload. Mitigated by loopback-only ports and a headless dev server; to be fixed by mTLS and an authorizer.
- **One fixed identity in Docker:** no per-person audit there until OIDC.
- **Lesson entities come from the alert** (ADR-012): an alert can choose which entities a taught lesson is matched on
  and which lessons a new one conflicts with. Entity caps limit it; planned adaptive red-teaming will attack it.
- **The API login can read every table**, including `agent_definitions.spec` (the prompts), though no endpoint returns
  them. Column-level grants come later.
- **The budget can be overshot** by the work in flight when it runs out: at most one manager run (11 model calls) and the
  delegations of one response, each within its caps. Reserving each delegation's worst case would refuse today's parallel
  delegation under the default budget.
- **A decision whose event write failed answers with an error** although the decision stands; its event follows with the
  next flush.
- **Assumptions**, measured or reasoned but not sourced: the settings ranges, 128-character idempotency
  keys, 32 entities, 30 minutes of memory retries, the 10-second lookup deadline, 1,000 quoted characters, memory's quarter of
  the packet, and refusing DEL and C1 controls along with C0.

## Consequences

- The quality gate grew by about 100 security tests, and golden histories replay unchanged. The API contract
  (`docs/api/openapi.json`) changed once: `/api/agents` returns `AgentView` without the prompts, and the
  refusals (400, 422) are documented.
- Development needs one extra step to see workflow histories: `$env:Vigil__Temporal__PublishUi = 'true'; aspire run`.
- New endpoints are private unless marked anonymous, and a test lists the anonymous ones.
- Found while testing, beyond the reports: a NUL in a delegated task or a findings summary failed the delegation silently,
  and PostgreSQL compresses index values, so only incompressible entities hit the GIN size limit (54000).

## Findings referenced in the code

Code comments cite findings by these ids ("security review finding 4", "finding F2", "gap G5").

**The first review (2026-12-05)**

| Id | Severity | Finding | Fixed by |
|---|---|---|---|
| 1 | Medium | Identity taken from request headers in every deployment, so the approving actor could be spoofed | Headers only in tests; a configured identity elsewhere; actor rules in API and domain |
| 2 | Medium | Temporal has no authentication and bypasses the API's checks; a start request could carry forged state | `ForgedCarry` check; restored approvals need their human decision; headless dev server |
| 3 | Low–Medium | DNS rebinding and framing against the loopback API | Host filtering; CSP, `frame-ancestors 'none'`, `nosniff`, Referrer-Policy |
| 4 | Low–Medium | Client-supplied `InvestigationSettings` were not validated | `InvestigationLimits`: API refuses, workflow clamps |
| 5 | Low | An `Idempotency-Key` was not bound to the decision it guards | Bounded keys; a reused key with another decision is 422 |
| 6 | Low | System prompts exposed through the API | `AgentView` without prompts |
| 7 | Low | Second-order injection paths without the untrusted-data marker | Notices on findings and evidence records |
| 8 | Info | Hygiene: the API used the database superuser, the dashboard image was a nightly | Read-only `vigil_api` login; pinned dashboard image |
| 9 | Info | A local model gateway listened on all interfaces (outside this repository) | Outside the repository |
| M1 | Medium | Alert text could forge an "Analyst (…):" line in a memory case | One labelled field per line; untrusted text quoted |
| M2 | Low–Medium | A lesson's entities come from the alert | Accepted risk (above) |
| M3 | Low–Medium | The whole alert embedded without limit; a refused memory write retried forever | 4,000-character embedding input; refusals not retried |
| M5 | Low | `GET /api/memory` unbounded | `limit` 1–500, `scope` and `kind` checked |

**The second review (2026-12-08): scan findings (F) and checklist gaps (G)**

| Id | Severity | Finding | Fixed by |
|---|---|---|---|
| F1 | Medium | A specialist's sub-agent calls had no cap | Per-agent cap in every workflow, counted before any run |
| F2 | Medium | An over-long entity broke the GIN index insert, and the memory write retried forever | Entity limits; data errors not retried; 30-minute retry bound |
| F3 | Medium | The Temporal dev server's UI was published in `aspire run` (DNS rebinding) | Headless unless `Vigil:Temporal:PublishUi` |
| F4 | Low | The budget never stopped the manager's own runs | Budget checked before every round |
| F5 | Low | One fixed identity in Docker | Accepted risk (above) |
| F6 | Low | A padded alert pushed every memory item out of the context, silently | Quoted text capped; memory's share of the budget; "omitted" marker |
| F7 | Low | Lesson entities come from alert text | Accepted risk (above) |
| F8 | Low | A NUL in a reason or answer: the decision stood without its `HUMAN_DECISION` event | Control characters refused; events kept until written |
| F9 | Low | The Vite dev UI could be framed (clickjacking) | `frame-ancestors 'none'`, `X-Frame-Options: DENY` |
| F10 | Low | A closed investigation's id could be reused once Temporal forgot it | 409 at the API; `InvestigationExists` in the workflow |
| F11 | Low | A NUL in model text failed the workflow | NUL becomes U+FFFD in events, findings and packets |
| G1 | Medium | The budget was not a hard stop; a loop of refused proposals had no bound | Budget before every round; three refused rounds tolerated |
| G2 | Low–Medium | Memory dropped by the context budget without a marker | As F6 |
| G3 | Low | Security headers were lost on error responses | Headers set in `OnStarting` |
| G4 | Low | A hung embedding call used up every context-build attempt | 10-second lookup deadline, treated as an outage |
| G5 | Low | A rejected action could be proposed again at once; the agent's reason was shown unlabelled | New evidence required; "Agent's rationale (unverified)" |
| G6 | Low | Refused commands were not logged | Refused-request log (event 4000) |
| G7 | Low | No fallback authorization policy; the API login can read the prompts table | Fallback policy; the table read is an accepted risk |
