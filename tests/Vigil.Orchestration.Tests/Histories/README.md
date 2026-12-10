# Golden workflow histories

Recorded Temporal workflow histories (JSON, exported from the dev server or `WorkflowEnvironment`).
Replay tests run every workflow in `Vigil.Orchestration/Workflows` against these files with
`WorkflowReplayer`, so any non-deterministic change fails the quality gate.

The first histories are recorded in Stage 1.
