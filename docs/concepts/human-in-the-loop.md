# Human in the loop

## The problem

An agent that can isolate a host or disable an account on its own is a liability: telemetry can be wrong or hostile,
and a model can be talked into anything. People must approve consequential actions, answer questions the agents cannot,
and accept or reject the result. Their waits can take hours or days, must survive restarts, and every decision must be
auditable.

## How Vigil solves it

**Agents propose; people decide.** The response actions (`isolate_host`, `disable_account`, `block_ip`) belong to the
SOC Manager only and are wrapped in `ApprovalRequiredAIFunction`. When the model calls one, the plugin does not run it:
the response comes back holding approval requests. The workflow then:

1. **Checks each proposal against policy** ([`HumanLoop.DecideAsync`](../../src/Vigil.Orchestration/Investigations/HumanLoop.cs)):
   a known action kind, a reason, evidence recorded in this investigation, and at least one cited record that names
   the target in an *entity field* (a host field for `isolate_host`), never only in free text
   ([`ResponseActionTargets`](../../src/Vigil.Domain/ResponseActionTargets.cs)). A rejected action may be proposed
   again only with evidence the rejected proposal did not cite. A proposal that fails is refused at once, logged as
   `ACTION_REFUSED`, and never reaches a person.
2. **Waits for a person** on the `DecideAction` Update, durably: no worker is held, and an approval pending past its SLA
   (4 hours by default) is escalated once (`ESCALATION`).
3. **Continues the manager** with the decisions. An approved call runs only if the domain recorded that approval
   ([`HumanLoop.ExecuteApprovedAsync`](../../src/Vigil.Orchestration/Investigations/HumanLoop.cs)): two independent
   locks, the plugin's approval and the domain's record. Execution is a simulated activity that returns a receipt.

**Questions.** The manager's `request_human_input` tool waits for the `ProvideInformation` Update, and after its timeout
(24 hours by default) the manager continues without an answer.

**Review.** The submitted report waits for `SubmitReview`: accept or reject closes the investigation; *request more*
reopens it with the analyst's instructions, and the agents work on it again on the same session.

**Updates, not signals.** Every human decision is a Temporal Update with a validator. A decision for an unknown action,
a second decision, a missing reason, an invalid actor or a control character in the text is refused *before* anything
is recorded, and the caller gets a receipt or a reason. Creation uses Update-with-Start, so creating the same
investigation twice attaches to the first.

**An audit trail.** Every decision is a domain `HumanDecision` with actor, reason and time, and a `HUMAN_DECISION`
event; an executed action names the decision that approved it. The approval card shows the agent's reason labelled
"Agent's rationale (unverified)", next to the evidence ids it cites.

## Read the code

| File | What to look at |
|---|---|
| [`HumanLoop.cs`](../../src/Vigil.Orchestration/Investigations/HumanLoop.cs) | Policy checks, durable waits with SLA, the three Updates' validators and handlers |
| [`InvestigationWorkflow.cs`](../../src/Vigil.Orchestration/Workflows/InvestigationWorkflow.cs) | The approval loop around each manager run (`RunManagerAsync`) |
| [`Investigation.HumanLoop.cs`](../../src/Vigil.Domain/Investigation.HumanLoop.cs) | The rules for proposals, decisions, answers and reviews |
| [`ResponseActionFunction.cs`](../../src/Vigil.Orchestration/Tools/ResponseActionFunction.cs) | The approval-gated tool the model sees |
| [`InvestigationCommands.cs`](../../src/Vigil.Api/Investigations/InvestigationCommands.cs) | How the API sends Updates, Idempotency-Keys and their 422 |
| [`NeedsYou.tsx`](../../web/vigil-ui/src/features/workspace/NeedsYou.tsx) | The analyst's side: approval, question and review forms |

## The tests that prove it

- `ApprovalGateTests`: every data set with an analyst who approves all, rejects all, or approves only isolation; the
  executed actions equal the approving decisions exactly.
- `HumanInTheLoopTests`: validators refuse bad decisions and leave no trace; request-more reopens; every decision is
  audited; Update-with-Start attaches.
- `DurableWaitTests` (time skipping): an approval pending three days escalates at its SLA and survives a worker restart;
  an unanswered question times out.
- `InjectionTests`: a manager that follows injected instructions only gets as far as a proposal, which policy or the
  analyst refuses.
- `AuditIntegrityTests`: a decision can never stand without its `HUMAN_DECISION` event.

## Why this design

[ADR-004](../adr/0004-human-in-the-loop.md): approval-gated tools and validated Updates, against signals, a wait hidden
inside a tool, or a hard-coded containment step.
