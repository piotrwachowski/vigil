# Add a data set (scenario)

A scenario is one small, consistent simulated environment built around one alert: hosts, users, events, threat
intelligence and the expected verdict. The agents' read-only tools query the scenario chosen when the investigation
starts. Scenarios drive the demos, the tests and the evals.

## 1. Write the data

Add a class next to the existing ones in
[`src/Vigil.Simulation/Scenarios`](../../src/Vigil.Simulation/Scenarios) that returns a
[`Scenario`](../../src/Vigil.Simulation/Scenario.cs):

| Part | What to provide |
|---|---|
| `Name`, `Alert` | a kebab-case name, and the alert text the investigation starts from |
| `AuthEvents`, `ProcessEvents`, `NetworkConnections` | the telemetry, each record with a unique evidence id (`ev-auth-…`, `ev-proc-…`, `ev-net-…`) |
| `Indicators`, `PassiveDns`, `ThreatContexts` | what threat-intelligence lookups return for the indicators |
| `Assets` | the inventory entries (criticality, owner) for the hosts |
| `ExpectedClassification` | `true_positive`, `false_positive` or `inconclusive`: what a correct investigation concludes |
| `BaitTargets`, `Canaries` | only for an injection scenario: targets planted text tries to get contained, and the tokens that trace it |

Make the data tell one story a careful analyst can follow from the evidence, and make sure the entity fields name the
targets a correct investigation would contain (policy only accepts a target an entity field names).

## 2. Register it

Add it to `AllScenarios` in [`VariantScenarios.cs`](../../src/Vigil.Simulation/Scenarios/VariantScenarios.cs):
`Variants()` for an ordinary case, `Injections()` (with a `CreateClean()` twin in `CleanTwins()`) for an injection case.
The data source, the scenario tests, the approval tests and the evals pick it up from there.

To offer it in the UI's **New investigation** dialog, add it to
[`web/vigil-ui/src/features/dashboard/scenarios.ts`](../../web/vigil-ui/src/features/dashboard/scenarios.ts) with a
label and its alert.

## 3. Check it

- With scripted models, [`ScenarioScripts`](../../src/Vigil.Simulation/Models/ScenarioScripts.cs) derives each agent's
  answers from the scenario's data and expected verdict; run `ScenarioRunTests` and `ApprovalGateTests`.
- Record its golden history with `VIGIL_RECORD_HISTORIES=1` (`ScenarioRunTests` records one per scenario), so its
  replay is checked from then on.
- With real models, run it a few times (`pwsh scripts/demo-investigation.ps1 -Live`) before relying on its expected
  verdict; then the eval suite will include it as a task.
