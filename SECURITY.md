# Security policy

## Scope

Vigil is a reference implementation that runs locally. It is not hardened for exposure on a network: until OIDC, mTLS
and a Temporal authorizer are added, whoever can reach its Temporal server is trusted, and the Docker deployment runs as
one fixed local identity with every port bound to `127.0.0.1`. Its security telemetry is simulated and its response
actions are not carried out. The design, the review it went through and its accepted risks are documented in the
[security model](docs/concepts/security.md) and [ADR-014](docs/adr/0014-security-review-and-fixes.md).

Issues that matter here are those that break what the project claims to show, for example:

- an agent's action carried out without an approving human decision;
- instructions in telemetry or intelligence data that change a verdict or lead to an action;
- a way around the API's authorization, its input checks or the spending caps;
- workflow state forged through Temporal beyond the accepted risks above;
- secrets or model credentials leaving the worker.

## Supported versions

Only the latest commit on the default branch.

## Reporting a vulnerability

Please do not open a public issue. Use GitHub's private vulnerability reporting (the repository's **Security** tab,
**Report a vulnerability**), with the steps to reproduce, the affected files and what you expected instead. You can
expect an acknowledgement within a week; fixes land on the default branch with a test that fails without them, and the
report is credited unless you ask otherwise.
