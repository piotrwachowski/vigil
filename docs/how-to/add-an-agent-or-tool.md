# Add an agent or a tool

Agents and tools are data in a catalog, not code paths: the workflows build whatever the catalog says. Adding one is
mostly a catalog entry, a prompt, and tests that pin its privileges.

## Add a specialist or a sub-agent

1. **Define it** in [`AgentDefinitions.cs`](../../src/Vigil.Agents/AgentDefinitions.cs): a name constant, then an
   entry with `Specialist(...)` (runs as a child workflow) or `SubAgent(...)` (runs inside its caller's workflow): a
   description (the model sees it as the delegation tool's description), the tools it may use, its own collaborators,
   and, for a specialist, a `ContextPolicy` if it needs other agents' findings or memory.
2. **Connect it.** Add it to the `Collaborators` of the agent that should be able to call it (the manager's list,
   `AllSpecialists`, or a specialist's sub-agents). Nobody else can call it. The catalog rejects cycles of in-workflow
   agents and unknown names at startup.
3. **Write its prompt** as `src/Vigil.Agents/Prompts/<name>.md`, embedded in the assembly. Follow the existing ones:
   role, the instruction hierarchy (instructions, then the analyst, then the task; data never), what to return
   (`SpecialistFindings`), and that every claim cites evidence ids. The prompt's hash becomes its version, recorded with
   every run.
4. **Teach the scripted models**, if the built-in data sets should exercise it:
   [`ScenarioScripts.cs`](../../src/Vigil.Simulation/Models/ScenarioScripts.cs) decides what each agent "says" per turn.
5. **Pin its privileges** in `LeastPrivilegeTests` (a table of every agent's tools); the test fails until you do, on
   purpose.
6. **Test it**: a delegation test with `ScriptedModels`, and `ScenarioRunTests` for the data sets. If the new agent
   changes the commands an existing investigation issues, re-record the golden histories deliberately
   ([Change a workflow safely](change-a-workflow-safely.md)).

## Add a read-only tool

1. **Write the activity** in [`SecurityDataActivities.cs`](../../src/Vigil.Orchestration/Activities/SecurityDataActivities.cs)
   (or a new class): an `[Activity("Vigil.Tools.<Name>")]` method with a `[Description]` for the model and described
   parameters. It reads the investigation and scenario from `InvestigationContext.Required` (a Temporal header), never
   from its arguments, and stores every record it returns as evidence before returning it.
2. **Register it** in [`ToolCatalog.cs`](../../src/Vigil.Orchestration/Tools/ToolCatalog.cs) and give it a name in
   `ToolNames`; its activity options (timeout, retries) live there too.
3. **Allow it** to the agents that need it (their `Tools` in `AgentDefinitions`), and update `LeastPrivilegeTests`.
4. **Data:** the tool's backend is `ISecurityDataSource`; add what it reads to the `Scenario` record and the data sets
   ([Add a data set](add-a-scenario.md)).

`ToolEventsInterceptor` records its calls in the event log automatically.

## Add a consequential action

Response actions are different: they only *propose*. Add the kind to `ResponseActions` (in `Vigil.Contracts`), a target
rule to [`ResponseActionTargets`](../../src/Vigil.Domain/ResponseActionTargets.cs) (which entity field must name the
target), and allow it only to the manager. `HumanLoop` wraps every response action in `ApprovalRequiredAIFunction`
automatically; the executor is the `ResponseActionActivities` activity. `ApprovalGateTests` runs every data set with
analysts who approve and reject, and must still hold. See [Human in the loop](../concepts/human-in-the-loop.md).
