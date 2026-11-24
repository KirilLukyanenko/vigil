-- Double-entry ledger (ADR-002). Amounts are signed minor units: positive adds to the account's balance.

CREATE TABLE accounts (
    id             uuid        PRIMARY KEY,
    kind           text        NOT NULL CHECK (kind IN ('customer', 'merchant', 'holds', 'funding')),
    currency       char(3)     NOT NULL,
    -- Customer accounts keep a cached balance, updated under a row lock with their postings. High fan-in
    -- accounts (merchants, holds, funding) do not, so concurrent payments never queue on one hot row; their
    -- balance is the sum of their postings.
    cached         boolean     NOT NULL,
    balance_minor  bigint      NOT NULL DEFAULT 0,
    version        bigint      NOT NULL DEFAULT 0,
    created_at     timestamptz NOT NULL DEFAULT now(),
    CONSTRAINT cached_balance_not_negative CHECK (NOT cached OR balance_minor >= 0),
    CONSTRAINT uncached_balance_is_zero CHECK (cached OR balance_minor = 0)
);

CREATE TABLE journal_entries (
    id                bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    payment_id        uuid        NOT NULL,
    operation         text        NOT NULL CHECK (operation IN ('seed', 'reserve', 'capture', 'release')),
    -- For a reservation: who will be paid on capture. The capture uses this, not the command.
    payee_account_id  uuid        REFERENCES accounts (id),
    created_at        timestamptz NOT NULL DEFAULT now(),
    -- A payment can be reserved once and settled once, whatever the messaging layer does.
    CONSTRAINT one_operation_per_payment UNIQUE (payment_id, operation)
);
CREATE UNIQUE INDEX one_settlement_per_payment ON journal_entries (payment_id)
    WHERE operation IN ('capture', 'release');

CREATE TABLE postings (
    id            bigint  GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    entry_id      bigint  NOT NULL REFERENCES journal_entries (id),
    account_id    uuid    NOT NULL REFERENCES accounts (id),
    amount_minor  bigint  NOT NULL CHECK (amount_minor <> 0),
    currency      char(3) NOT NULL
);
CREATE INDEX postings_entry ON postings (entry_id);
CREATE INDEX postings_account ON postings (account_id);

-- Every entry balances to zero per currency, and every posting is in its account's currency.
-- Deferred to commit, because an entry's postings are inserted one by one.
CREATE FUNCTION check_entry_balanced() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM postings WHERE entry_id = NEW.entry_id GROUP BY currency HAVING sum(amount_minor) <> 0) THEN
        RAISE EXCEPTION 'journal entry % is unbalanced', NEW.entry_id USING ERRCODE = 'check_violation';
    END IF;
    IF EXISTS (SELECT 1 FROM accounts WHERE id = NEW.account_id AND currency <> NEW.currency) THEN
        RAISE EXCEPTION 'posting % is not in its account''s currency', NEW.id USING ERRCODE = 'check_violation';
    END IF;
    RETURN NULL;
END $$;

CREATE CONSTRAINT TRIGGER postings_balanced AFTER INSERT ON postings
    DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION check_entry_balanced();

-- The journal is append-only: corrections are new entries.
CREATE FUNCTION forbid_journal_change() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'the journal is append-only' USING ERRCODE = 'insufficient_privilege';
END $$;

CREATE TRIGGER postings_append_only BEFORE UPDATE OR DELETE ON postings
    FOR EACH ROW EXECUTE FUNCTION forbid_journal_change();
CREATE TRIGGER journal_entries_append_only BEFORE UPDATE OR DELETE ON journal_entries
    FOR EACH ROW EXECUTE FUNCTION forbid_journal_change();
