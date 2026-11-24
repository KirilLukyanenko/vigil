-- The payment saga's state (ADR-005). One row per payment; every change bumps version.
CREATE TABLE payments (
    id                uuid        PRIMARY KEY,
    -- Idempotency (ADR-003): the same key with the same body returns the same response; a different body is 422.
    idempotency_key   text        NOT NULL UNIQUE,
    request_hash      bytea       NOT NULL,
    payer_account_id  uuid        NOT NULL,
    payee_account_id  uuid        NOT NULL,
    amount_minor      bigint      NOT NULL CHECK (amount_minor > 0),
    currency          char(3)     NOT NULL,
    memo              text        NOT NULL DEFAULT '',
    device_id         text,
    ip_country        text,
    status            text        NOT NULL,
    funds_reserved    boolean     NOT NULL DEFAULT false,
    risk_band         text,
    risk_score        int,
    risk_reasons      text[]      NOT NULL DEFAULT '{}',
    review_deadline   timestamptz,
    rejection_reason  text,
    version           bigint      NOT NULL DEFAULT 1,
    created_at        timestamptz NOT NULL DEFAULT now(),
    updated_at        timestamptz NOT NULL DEFAULT now(),
    completed_at      timestamptz
);
CREATE INDEX payments_review_deadline ON payments (review_deadline) WHERE status = 'InReview';
CREATE INDEX payments_payer ON payments (payer_account_id, created_at DESC);
