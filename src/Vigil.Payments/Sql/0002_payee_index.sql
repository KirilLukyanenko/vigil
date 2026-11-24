-- Read-only history lookups for the investigator: payments received by an account.
CREATE INDEX payments_payee ON payments (payee_account_id, created_at DESC);
