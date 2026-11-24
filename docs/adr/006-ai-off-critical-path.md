# ADR-006: AI is off the critical path and only advises

Status: accepted (2026-11-24, revised the same day when the agent was built)

## Decision
- The scoring every payment goes through is deterministic (rules, velocity features, later a small ML model) and
  fast. Only the review band reaches the agent, asynchronously, through `CaseOpened`.
- The agent advises; a human analyst or an explicit written policy decides. Advice is stored next to the case and
  never changes its status. An architecture test keeps database access out of the agent's assembly.
- Tools are read-only HTTP GETs against the payments and cases APIs (payer's recent payments, payee's incoming
  payments, payer's earlier cases). There is no tool that changes state, so a fooled model can at worst give bad
  advice to a person.
- The final answer is structured output (JSON schema: recommendation, confidence, reasons, evidence,
  injection_suspected) and is validated again in code; anything off-schema is a failed run, not a decision.
- Every run is recorded with the case: model, prompt version, tokens (including cache reads), cost, latency and
  tool calls. A redelivered event does not cost a second run: the agent first asks whether advice for this prompt
  version exists.
- Untrusted text (memo, merchant name, device data) is HTML-escaped inside a data tag, and the system prompt says
  it is data. Prompt-injection payloads are part of the eval set, and an injection attempt is itself reported.
- Budget: a daily cap in dollars, checked against the spend the cases service has recorded, so it holds across
  restarts and replicas.
- No API key or an outage: cases wait for humans; the review deadline releases the funds.

## Loop and model
- The loop is hand-written on the Messages API. Managed Agents would host the loop and a sandbox, but this agent
  needs neither a sandbox nor long sessions: it runs inside the cluster next to the data it reads, three GET tools
  and a handful of turns per case.
- One model by default (Claude Opus 5.5 at low effort), set in configuration. A cheaper model or routing between
  models is adopted only when the eval shows it holds quality on the labelled cases; lower effort on the best model
  is measured first.
- The system prompt and tool list are fixed and cached; per-case data comes after them.

## Evaluation
The simulator labels every payment, so the agent is measured against ground truth: precision, recall, cost and
latency per case. A new prompt or model is replayed against recorded cases in shadow mode and compared before it
is switched on. Every eval run spends real money and is started by the owner.
