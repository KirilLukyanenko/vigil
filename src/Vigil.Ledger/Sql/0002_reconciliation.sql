-- Incremental reconciliation (ADR-012): the periodic check reads only what was committed since the previous one.

-- The transaction that wrote the row. Ids are handed out before commit, so "id > last seen" would lose a row whose
-- transaction commits late; a transaction id compared with the previous check's snapshot does not.
-- NULL means "before this migration". Adding the column and then its default does not rewrite the table.
ALTER TABLE journal_entries ADD COLUMN tx_id xid8;
ALTER TABLE journal_entries ALTER COLUMN tx_id SET DEFAULT pg_current_xact_id();
ALTER TABLE postings ADD COLUMN tx_id xid8;
ALTER TABLE postings ALTER COLUMN tx_id SET DEFAULT pg_current_xact_id();
CREATE INDEX journal_entries_tx ON journal_entries (tx_id) WHERE tx_id IS NOT NULL;
CREATE INDEX postings_tx ON postings (tx_id) WHERE tx_id IS NOT NULL;

-- Per account, the sum of its postings up to reconciliation_state.snapshot. Computed from the journal only, never
-- from accounts.balance_minor: that is the value under test.
CREATE TABLE reconciliation_balances (
    account_id     uuid   PRIMARY KEY,
    balance_minor  bigint NOT NULL
) WITH (fillfactor = 50); -- room for in-page updates: most rows change in every check under load

-- One row: what the last check found and where the next one starts. Every replica exports its gauges from here.
CREATE TABLE reconciliation_state (
    id                               boolean PRIMARY KEY DEFAULT true CHECK (id),
    snapshot                         pg_snapshot, -- NULL until the first full check
    unbalanced_entries               bigint NOT NULL DEFAULT 0,
    cached_balance_mismatches        bigint NOT NULL DEFAULT 0,
    negative_cached_balances         bigint NOT NULL DEFAULT 0,
    settlements_without_reservation  bigint NOT NULL DEFAULT 0,
    negative_holds                   bigint NOT NULL DEFAULT 0,
    open_holds                       bigint NOT NULL DEFAULT 0,
    checked_at                       timestamptz,
    full_checked_at                  timestamptz,
    full_attempted_at                timestamptz,
    -- Rows ever updated or deleted in the append-only journal, as Postgres counts them, at the last full check.
    journal_edits                    bigint NOT NULL DEFAULT 0
);
INSERT INTO reconciliation_state DEFAULT VALUES;
