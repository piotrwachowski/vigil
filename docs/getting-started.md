# Getting started

This tutorial runs Vigil on your machine, takes one investigation from alert to closed report, and shows you where to
look in the code afterwards. It takes about 20 minutes and needs no API key: the agents run on scripted models.

## 1. Install the prerequisites

| Tool | Version | Used for |
|---|---|---|
| .NET SDK | 11.0.100 or a later 11.0 patch (`global.json`) | building and running everything |
| Docker Desktop | Linux containers | PostgreSQL 18 with pgvector, and the Docker mode |
| PowerShell | 7.4 or later | the scripts in `scripts/` |
| Node.js | 22.13 or later | the React UI |
| Temporal CLI | 1.10 or later | the Temporal dev server the demos start |
| Aspire CLI | 17 | `aspire run` and `aspire deploy` (optional for this tutorial) |

Then restore the tools and packages once:

```powershell
dotnet tool restore
dotnet build
cd web/vigil-ui; npm ci; cd ../..
```

## 2. Start the stack

```powershell
pwsh scripts/demo-ui.ps1
```

The script builds the solution, then starts a Temporal dev server, a throwaway PostgreSQL container, the worker
(`Vigil.Worker`: workflows, activities and agents), the API (`Vigil.Api`) and the UI (Vite). When it prints
`Open http://127.0.0.1:5250`, open that address. The stack stops after 30 minutes or on Ctrl+C.

The scripted models are paced (about half a second per model call), so you can watch the agents work.

## 3. Start an investigation

1. Choose **New investigation**.
2. The **Data set** is the simulated environment the agents' tools will query. Keep **Suspicious laptop**: its alert
   (Word starting PowerShell with an encoded command, then HTTPS to an unknown IP) is filled in for you.
   See [What is real and what is simulated](README.md#what-is-real-and-what-is-simulated).
3. Start it. The investigation's workspace opens.

## 4. Watch the agents

- The **agent tree** grows as the SOC Manager delegates: it decides on its own which specialists to ask (identity,
  endpoint, network, threat intelligence, forensics, risk assessment), and some specialists ask their own sub-agents.
- The **timeline** shows every step from the event log: tasks, tool calls, findings, model calls.
- **Messages** shows who asked whom for what, and the context packet each agent received.

Each specialist runs in its own Temporal child workflow; each model call and tool call is a Temporal activity. That is
what makes the run durable: see [Durable agents](concepts/durable-agents.md).

## 5. Decide on containment

When the manager concludes the laptop is compromised, it proposes containment (isolate the host, disable the account,
block the IP). Nothing runs yet: each proposal waits under **Waiting for you**, with its evidence and the
agent's rationale, labelled unverified.

Approve one and reject another, each with a reason. The reason is recorded with your name in the audit trail. An
approved action is then carried out (simulated: you get a receipt, nothing is isolated). See
[Human in the loop](concepts/human-in-the-loop.md).

## 6. Review the report

The manager submits a report: a classification (true positive, false positive or inconclusive), a confidence and the
key evidence. Send it back once with **Send back to agents** and an instruction ("check the VPN logs"): the
investigation reopens and the agents work on it again. Then accept the second report. The investigation closes, and
your decision is written to persistent memory, where later investigations can find it.

## 7. Replay and inspect

- **Replay** plays the whole investigation back from the event log, step by step.
- The **Context** tab shows exactly what each agent was given for each task, and what changed between two packets.

Both read the same append-only event log as the live view: see
[Event log and observability](concepts/event-log-and-observability.md).

## 8. See durability for yourself

```powershell
pwsh scripts/demo-crash.ps1
```

This starts an investigation, kills the worker process in the middle of the specialists' work, waits for Enter, then
starts a new worker. The new worker continues exactly where the killed one stopped; the script prints which worker
process made which model call, and no call is repeated.

## Where to go next

- Read the [concepts](README.md#concepts) in order; each ends with the files to read and the tests that prove it.
- Run the same tutorial with real models: [Run with real models](how-to/run-with-real-models.md).
- Run the tests: [Run the tests and the quality gates](how-to/run-tests-and-gates.md).
- For day-to-day development, `aspire run` starts the same stack under the Aspire dashboard (logs, traces, metrics),
  and `aspire deploy` runs it as containers in Docker Desktop.
