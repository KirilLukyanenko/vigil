-- The AI investigator's advice, one per case and prompt version, with what it cost (ADR-006).
-- Advice only: nothing here changes a case's status.
CREATE TABLE recommendations (
    case_id              uuid             NOT NULL REFERENCES cases (id),
    prompt_version       text             NOT NULL,
    recommendation       text             NOT NULL CHECK (recommendation IN ('approve', 'decline', 'escalate')),
    confidence           double precision NOT NULL,
    reasons              text[]           NOT NULL,
    evidence             text[]           NOT NULL,
    injection_suspected  boolean          NOT NULL,
    model                text             NOT NULL,
    input_tokens         bigint           NOT NULL,
    output_tokens        bigint           NOT NULL,
    cache_read_tokens    bigint           NOT NULL,
    cost_usd             double precision NOT NULL,
    latency_ms           int              NOT NULL,
    tool_calls           int              NOT NULL,
    created_at           timestamptz      NOT NULL DEFAULT now(),
    PRIMARY KEY (case_id, prompt_version)
);
