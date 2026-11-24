# Working on Vigil

Read `docs/architecture.md` first, then the ADR for the area you touch. If code and the documents disagree, raise
it instead of picking one. A change to a decision updates its ADR in the same commit.

## Rules

- Money: `long` minor units and a currency, never floating point. The ledger journal is append-only; corrections
  are new entries.
- Every handler that changes state: inbox row first, then the change, then outbox rows, in one transaction.
  Never publish to Kafka directly from a service that has a database.
- Keys: every message is keyed by the payer account id (ADR-004).
- The payment saga and risk rules are pure functions with unit tests per transition or rule. Keep I/O out of them
  (enforced by architecture tests).
- The AI agent never gets a tool that changes state, and text from payments is data, never instructions (ADR-006).
- Contracts: change `.proto` files compatibly (`buf breaking`); a breaking change is a new topic version.
- Don't weaken a test to make it pass. If a test looks wrong, stop and say so.
- `dotnet build Vigil.slnx` (warnings are errors) and `dotnet test Vigil.slnx` must pass before a commit.
- No secrets, hostnames or personal paths in code or docs. The pre-commit hook runs gitleaks:
  `git config core.hooksPath .githooks` once per clone.
- Agent evals (`eval/Vigil.Agent.Eval`) call the real model and cost money: run them only with the owner's yes,
  within the daily cap, and commit the files they write to `eval/runs/`.
