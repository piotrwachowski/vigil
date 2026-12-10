# ADR-013: Mutation testing: Stryker.NET on Domain and four Orchestration files, scored from the JSON report

- Status: **Accepted** (2026-12-07)
- Deciders: Vigil maintainers
- Evidence:
  - `scripts/mutation.ps1`, `tests/Vigil.Domain.Tests/stryker-config.json`, `tests/Vigil.Orchestration.Tests/stryker-config.json`;
  - the tests the survivors asked for: `DomainEdgeTests`, `InvestigationRuntimeTests`, `ContextBrokerTests`,
    `MemoryRecordsTests`, `GroundingTests`.

## Context

Vigil needs mutation testing on Domain and Orchestration with an agreed score threshold. What the sources say (checked
2026-12-05 and 2026-12-07):

- **Stryker.NET 5.2.0** is the latest release; its Microsoft Testing Platform (MTP) runner is a preview.
  - Stryker can exit 0 without a score (no test project found, a NaN score), so the score has to be read from the JSON
    report.
  - MTP under-reports kills when test hosts run in parallel (#3832): use concurrency 1.
  - The target framework is read literally, not from `Directory.Build.props` (#3758): set it.
  - Child processes corrupt per-test coverage (#4056) and MTP requests have a hard 3-minute timeout (#3692).
  - **Static initializers:** "static initializer mutant is killed alone but survives after an earlier mutant (… concurrency
    1)" (#4018, open). The MTP runner reuses test hosts, so a static field is initialized once; the fix, "run static
    mutants in a dedicated test-server process" (PR #3695), is open, not released.
- **Configuration** (Stryker.NET docs): `thresholds` `high`/`low`/`break`, where a score below `break` makes Stryker exit
  with 1; `ignore-methods` ("*Exception.ctor" ignores all exception constructors); comments
  `// Stryker disable once all : reason` ignore "ALL mutations within the next SYNTAX CONSTRUCT".
- **Thresholds:** no source gives a number. Stryker's defaults are 80/60/0. Microsoft Learn gives 85/65/65 as an example
  and says to focus on business-critical code. Google reports surviving mutants per change rather than a score
  (Petrović et al., IEEE TSE 2021).

## Decision

1. **Tool and runner.** Stryker.NET 5.2.0 as a pinned local tool, MTP runner, concurrency 1, per-test coverage, target
   framework `net11.0`. The domain property test runs 200 sequences per mutant (`VIGIL_PROPERTY_ITER`) instead of 2,000.
2. **What is mutated.**
   - Domain: every file.
   - Orchestration: four files of pure decision logic, `ContextBroker`, `InvestigationRuntime`, `ResponseActionFunction`
     and `MemoryRecords`. Workflows, activities and wiring are covered by replay and scenario tests instead.
   - Test classes that start processes are excluded (`CrashResumeTests`, `LoadTests`; #4056, #3692).
3. **The score** is computed by `mutation.ps1` from the JSON report: killed and timed-out over killed, timed-out, survived
   and not covered. A missing report or no score fails the run. Not counted:
   - null guards and exception constructors (`ignore-methods`: `*ThrowIfNull`, `*Exception.ctor`); they only guard
     inputs that nullable analysis already rules out, or change a message;
   - static initializers, marked `// Stryker disable once all` with the reason (#4018). The script warns about any
     static mutant that is still tested. The comments go when PR #3695 ships.
4. **Thresholds, enforced twice** (natively with `thresholds.break`, and in the script from the JSON report):
   - Domain **85%** (high 90, low 85, break 85), the maintainers' number.
   - Orchestration **90%** (high 95, low 90, break 90): the measured score rounded down to a multiple of 5, never below
     80 (the maintainers' rule).
5. **When it runs.** By hand: `pwsh scripts/mutation.ps1` (Domain about 15 minutes, Orchestration about 6 hours). On a
   branch, `-Since main` mutates only the changes (a partial score, not compared with the threshold). A full run is due
   before a release. It is not part of `verify.ps1` or `verify-full.ps1`: six hours would make the gates
   unusable.

## Results (2026-12-04 to 2026-12-08)

| Run | Domain | Orchestration (4 files) |
|---|---|---|
| First run | 74.8% | 62.0% |
| After the tests the survivors asked for | 89.0% | 93.8% |
| With guards ignored and static initializers marked | 88.7% | 93.7% (static mutants left out) |

The survivors found real gaps, now tested:
- a finding without recorded evidence or without a statement could be kept;
- any classification could be accepted;
- a rejected conflict change could be logged;
- the token budget and the memory item cap were untested at their limits;
- the exact text a decision writes to memory was barely checked.

## Consequences

- A full Orchestration run takes about 6 hours; mutants that make investigation workflows hang (for example in
  `InvestigationRuntime.Policy`) each wait for Stryker's timeout of about 16 minutes. Run it overnight or with `-Since`.
- The MTP runner is not fully deterministic: between Domain runs, about 5 non-static mutants changed between killed and
  survived without a code change (cause not confirmed; Stryker PR #3897 describes test hosts poisoned by earlier
  mutants). The thresholds leave a margin of a few points for that.
- Remaining Orchestration survivors are accepted: tool-description text (prompt text, measured by the evals), mutants
  with no observable effect (`FirstOrDefault` to `First` where the finding exists, an empty memory list, a failure
  reason that is never shown) and paths no input reaches (`null` where nullable analysis forbids it).
- Assumptions that rest on the maintainers' judgement, not on a source: the four Orchestration files; 80 as the lowest
  Orchestration threshold.
