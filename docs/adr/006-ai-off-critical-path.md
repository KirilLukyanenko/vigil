# ADR-006: AI is off the critical path and only advises

Status: accepted (2026-11-24)

## Decision
- The scoring every payment goes through is deterministic (rules, velocity features, later a small ML model) and
  fast. Only the review band reaches the agent, asynchronously.
- The agent proposes; a human analyst or an explicit written policy decides. The agent has no tool that changes
  state: its tools are read-only and served by the cases service over MCP.
- Output is structured (decision, confidence, reasons, evidence references) and validated against a schema;
  invalid output is a failed attempt, not a decision.
- Every run is recorded: model id, prompt version, tool calls and results, input hash, tokens, cost, latency.
- Untrusted text (memo, merchant name, device data) is passed as delimited data, never as instructions.
  Prompt-injection payloads are part of the eval set.
- Model routing: a small model triages, a stronger model handles hard cases. A budget guard caps daily spend.
- If the model API is down, cases wait for humans; the review deadline releases the funds.

## Evaluation
The simulator labels every payment, so the agent is measured against ground truth: precision, recall, cost and
latency per case. A new prompt or model is replayed against recorded cases in shadow mode and compared before it
is switched on.
