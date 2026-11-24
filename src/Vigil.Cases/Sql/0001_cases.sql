-- Review cases: one per payment that risk put in the review band. Decisions are made here, by people
-- (or a written policy), and recorded with who decided and why (ADR-006).
CREATE TABLE cases (
    id                uuid        PRIMARY KEY,
    payment_id        uuid        NOT NULL UNIQUE,
    payer_account_id  uuid        NOT NULL,
    payee_account_id  uuid        NOT NULL,
    amount_minor      bigint      NOT NULL,
    currency          char(3)     NOT NULL,
    -- Untrusted text from the payer: shown to analysts and the agent as data, never as instructions.
    memo              text        NOT NULL DEFAULT '',
    risk_score        int         NOT NULL,
    risk_reasons      text[]      NOT NULL DEFAULT '{}',
    review_deadline   timestamptz NOT NULL,
    status            text        NOT NULL CHECK (status IN ('open', 'resolved', 'expired')),
    decision          text        CHECK (decision IN ('approve', 'decline')),
    decided_by        text,
    note              text,
    created_at        timestamptz NOT NULL DEFAULT now(),
    closed_at         timestamptz,
    CONSTRAINT decided_cases_have_a_decider CHECK (status <> 'resolved' OR (decision IS NOT NULL AND decided_by IS NOT NULL))
);
CREATE INDEX cases_open ON cases (review_deadline) WHERE status = 'open';
