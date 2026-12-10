# Contributing

Issues and questions are welcome. Vigil is a reference implementation, so a contribution is most useful when it makes a
pattern clearer, fixes something that does not work as documented, or adds a test that shows a claim holds. Please
report security problems privately, as [SECURITY.md](SECURITY.md) describes, not in an issue.

## Before you open a pull request

- **Run the quality gate:** `pwsh scripts/verify.ps1` must pass. It needs Docker Desktop and the Temporal CLI, and
  takes about four minutes. It never calls a real model. There is no CI service: the gates run locally
  ([Run the tests and the quality gates](docs/how-to/run-tests-and-gates.md)).
- **Workflow changes:** run the full gate too, `pwsh scripts/verify-full.ps1`, and replay the recorded histories
  ([Change a workflow safely](docs/how-to/change-a-workflow-safely.md)).
- **Agents, tools and scenarios:** follow [Add an agent or a tool](docs/how-to/add-an-agent-or-tool.md) and
  [Add a data set](docs/how-to/add-a-scenario.md).
- **Keep the documentation true:** a behaviour change updates the docs it affects, and a new design decision gets a
  record in [docs/adr](docs/adr/).

## Engineering rules

The rules every change follows are in [CLAUDE.md](CLAUDE.md): deterministic workflow code, how agents run inside
workflows, layering (the API never sees prompts, tools or model keys), security, testing and package policy. Code
comments say what the code does where that is not obvious, never its history.

Commit messages have a subject and a body.

## License

By contributing, you agree that your contributions are licensed under the [MIT License](LICENSE).
