SET ROLE rc_migrator;

CREATE TABLE ar.credit_account (
  tenant_id          uuid NOT NULL,
  id                 uuid NOT NULL,
  tenant_customer_id uuid NOT NULL,
  credit_identity_enc bytea NOT NULL,            -- full name / national id / economic code, AES-256-GCM (BR-080, D05 §9)
  identity_type      text   NOT NULL CHECK (identity_type IN ('Individual','Legal')),
  identity_hash      bytea  NOT NULL CHECK (length(identity_hash) = 32),  -- keyed HMAC of the national id: one account per identity (AB-07)
  masked_name        text   NOT NULL CHECK (length(masked_name) BETWEEN 1 AND 120),  -- what screens and the portal show
  created_by         uuid   NOT NULL,
  created_at         timestamptz NOT NULL DEFAULT now(),
  credit_limit       bigint NOT NULL CHECK (credit_limit >= 0),
  payment_term_days  int    NOT NULL DEFAULT 30 CHECK (payment_term_days BETWEEN 0 AND 365),
  block_on_overdue   boolean NOT NULL DEFAULT true,
  status             text NOT NULL DEFAULT 'Active' CHECK (status IN ('Active','Suspended','Closed')),
  outstanding        bigint NOT NULL DEFAULT 0,  -- projection of ar.receivable_entry (DI-050)
  reactivated_on     date,                       -- a manager lifted a block on this day: invoices already past the auto-block limit then do not block again (CRD-008)
  advance            bigint NOT NULL DEFAULT 0 CHECK (advance >= 0),  -- paid ahead of any invoice (BR-084): the customer's credit, usable on a later sale
  version            bigint NOT NULL DEFAULT 0,
  PRIMARY KEY (tenant_id, id),
  UNIQUE (tenant_id, tenant_customer_id),
  UNIQUE (tenant_id, identity_hash)
);
CALL core.enable_tenant_rls('ar.credit_account');

-- CRD-001: every change of limit, term, block flag or status is kept with who, why and the approval that allowed it (append-only).
CREATE TABLE ar.credit_account_change (
  tenant_id   uuid NOT NULL,
  id          uuid NOT NULL,
  account_id  uuid NOT NULL,
  kind        text NOT NULL CHECK (kind IN ('Created','Limit','Term','Status','BlockOnOverdue')),
  old_value   text,
  new_value   text NOT NULL,
  reason      text CHECK (length(reason) <= 500),
  approval_id uuid,
  changed_by  uuid NOT NULL,
  changed_at  timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, id),
  FOREIGN KEY (tenant_id, account_id) REFERENCES ar.credit_account (tenant_id, id)
);
CREATE INDEX ix_ar_account_change ON ar.credit_account_change (tenant_id, account_id, changed_at);
CALL core.enable_tenant_rls('ar.credit_account_change');
CREATE OR REPLACE FUNCTION ar.account_change_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION 'credit account changes are append-only' USING ERRCODE = 'RC001';
END $$;
CREATE TRIGGER tr_ar_account_change_ao BEFORE UPDATE OR DELETE ON ar.credit_account_change
  FOR EACH ROW EXECUTE FUNCTION ar.account_change_append_only();

-- A closed account is final; a limit below what is owed is refused only as a NEW limit (it may stay below after a write-off elsewhere).
CREATE OR REPLACE FUNCTION ar.credit_account_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF OLD.status = 'Closed' AND NEW IS DISTINCT FROM OLD THEN
    RAISE EXCEPTION 'a closed credit account does not change' USING ERRCODE = 'RC001';
  END IF;
  IF NEW.status = 'Closed' AND OLD.status <> 'Closed' AND NEW.outstanding <> 0 THEN
    RAISE EXCEPTION 'a credit account with a balance is not closed' USING ERRCODE = 'RC038';
  END IF;
  IF (to_jsonb(NEW) - ARRAY['credit_limit','payment_term_days','block_on_overdue','status','outstanding','advance','reactivated_on','version'])
     IS DISTINCT FROM (to_jsonb(OLD) - ARRAY['credit_limit','payment_term_days','block_on_overdue','status','outstanding','advance','reactivated_on','version']) THEN
    RAISE EXCEPTION 'the identity and owner of a credit account are fixed' USING ERRCODE = 'RC001';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER tr_ar_credit_account_guard BEFORE UPDATE ON ar.credit_account
  FOR EACH ROW EXECUTE FUNCTION ar.credit_account_guard();

CREATE TABLE ar.receivable_entry (
  tenant_id   uuid NOT NULL,
  id          uuid NOT NULL,
  account_id  uuid NOT NULL,
  entry_type  text NOT NULL CHECK (entry_type IN ('Charge','Collection','CreditNote','WriteOff','Adjustment')),
  amount      bigint NOT NULL CHECK (amount > 0),
  sign        smallint NOT NULL CHECK (sign IN (-1, 1)),   -- +1 increases outstanding
  due_date    date,
  open_amount bigint,                                      -- Charge only
  source_type text NOT NULL,
  source_id   uuid NOT NULL,
  recorded_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, id),
  UNIQUE (tenant_id, source_type, source_id, entry_type),  -- BR-032
  FOREIGN KEY (tenant_id, account_id) REFERENCES ar.credit_account (tenant_id, id),
  CHECK (entry_type <> 'Charge' OR (sign = 1 AND due_date IS NOT NULL AND open_amount BETWEEN 0 AND amount)), -- DI-053
  CHECK (entry_type = 'Charge' OR open_amount IS NULL)
);
CREATE INDEX ix_ar_open_charges ON ar.receivable_entry (tenant_id, account_id, due_date)
  WHERE entry_type = 'Charge' AND open_amount > 0;
CALL core.enable_tenant_rls('ar.receivable_entry');

-- Append-only except decreasing open_amount of a Charge (allocation).
CREATE OR REPLACE FUNCTION ar.guard_entry() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE'
     OR (to_jsonb(NEW) - 'open_amount') IS DISTINCT FROM (to_jsonb(OLD) - 'open_amount')
     OR NEW.open_amount > OLD.open_amount THEN
    RAISE EXCEPTION 'receivable entries are append-only (only open_amount may decrease)' USING ERRCODE = 'RC001';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER tr_ar_guard BEFORE UPDATE OR DELETE ON ar.receivable_entry
  FOR EACH ROW EXECUTE FUNCTION ar.guard_entry();

-- US-123 / CRD-004 / BR-084: money taken from a customer against what they owe. One row per receipt; its allocations say which invoices
-- (Charges) it paid, oldest due date first unless the user chose. Whatever no invoice can take is the customer's advance. A fact: append-only
-- except that the journal entry is attached once, in the same transaction.
CREATE TABLE ar.collection (
  tenant_id        uuid NOT NULL,
  id               uuid NOT NULL,
  account_id       uuid NOT NULL,
  amount           bigint NOT NULL CHECK (amount > 0),
  allocated        bigint NOT NULL CHECK (allocated >= 0),
  advance          bigint NOT NULL CHECK (advance >= 0),
  method           text   NOT NULL CHECK (method IN ('Cash','ExternalCardTerminal','OnlineGateway')),
  reference_no     text,
  shift_id         uuid,
  payment_id       uuid,
  journal_entry_id uuid,
  recorded_by      uuid NOT NULL,
  recorded_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, id),
  FOREIGN KEY (tenant_id, account_id) REFERENCES ar.credit_account (tenant_id, id),
  CHECK (allocated + advance = amount)
);
CREATE INDEX ix_ar_collection_account ON ar.collection (tenant_id, account_id, recorded_at);
CALL core.enable_tenant_rls('ar.collection');
CREATE OR REPLACE FUNCTION ar.collection_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' OR OLD.journal_entry_id IS NOT NULL
     OR (to_jsonb(NEW) - 'journal_entry_id') IS DISTINCT FROM (to_jsonb(OLD) - 'journal_entry_id') THEN
    RAISE EXCEPTION 'a collection is a fact: only its journal entry is attached, once' USING ERRCODE = 'RC001';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER tr_ar_collection_guard BEFORE UPDATE OR DELETE ON ar.collection FOR EACH ROW EXECUTE FUNCTION ar.collection_guard();

CREATE TABLE ar.collection_allocation (
  tenant_id     uuid NOT NULL,
  collection_id uuid NOT NULL,
  charge_id     uuid NOT NULL,
  amount        bigint NOT NULL CHECK (amount > 0),
  PRIMARY KEY (tenant_id, collection_id, charge_id),
  FOREIGN KEY (tenant_id, collection_id) REFERENCES ar.collection (tenant_id, id),
  FOREIGN KEY (tenant_id, charge_id) REFERENCES ar.receivable_entry (tenant_id, id)
);
CALL core.enable_tenant_rls('ar.collection_allocation');

-- The allocation itself takes the amount off the invoice, so the database never lets an invoice be paid twice over (RC039).
CREATE OR REPLACE FUNCTION ar.collection_allocation_apply() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_account uuid; v_other uuid;
BEGIN
  SELECT account_id INTO v_account FROM ar.collection WHERE tenant_id = NEW.tenant_id AND id = NEW.collection_id;
  UPDATE ar.receivable_entry SET open_amount = open_amount - NEW.amount
   WHERE tenant_id = NEW.tenant_id AND id = NEW.charge_id AND entry_type = 'Charge' AND account_id = v_account AND open_amount >= NEW.amount;
  IF NOT FOUND THEN
    RAISE EXCEPTION 'allocation of % to charge % exceeds what is open or is for another account', NEW.amount, NEW.charge_id USING ERRCODE = 'RC039';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER tr_ar_allocation_apply BEFORE INSERT ON ar.collection_allocation FOR EACH ROW EXECUTE FUNCTION ar.collection_allocation_apply();
CREATE OR REPLACE FUNCTION ar.collection_allocation_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION 'allocations are append-only' USING ERRCODE = 'RC001';
END $$;
CREATE TRIGGER tr_ar_allocation_ao BEFORE UPDATE OR DELETE ON ar.collection_allocation FOR EACH ROW EXECUTE FUNCTION ar.collection_allocation_append_only();

-- US-124 / CRD-010: a debt given up (a manager approved it, SoD-02): what was still open of the chosen invoices goes to bad-debt expense.
-- A fact like a collection: append-only, the journal entry attached once, and taking the amount off an invoice is done by the row itself.
CREATE TABLE ar.write_off (
  tenant_id        uuid NOT NULL,
  id               uuid NOT NULL,
  account_id       uuid NOT NULL,
  amount           bigint NOT NULL CHECK (amount > 0),
  reason           text   NOT NULL CHECK (char_length(btrim(reason)) BETWEEN 3 AND 500),
  approval_id      uuid   NOT NULL,
  journal_entry_id uuid,
  recorded_by      uuid   NOT NULL,
  recorded_at      timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tenant_id, id),
  FOREIGN KEY (tenant_id, account_id) REFERENCES ar.credit_account (tenant_id, id)
);
CALL core.enable_tenant_rls('ar.write_off');
CREATE TRIGGER tr_ar_write_off_guard BEFORE UPDATE OR DELETE ON ar.write_off FOR EACH ROW EXECUTE FUNCTION ar.collection_guard();

CREATE TABLE ar.write_off_charge (
  tenant_id    uuid NOT NULL,
  write_off_id uuid NOT NULL,
  charge_id    uuid NOT NULL,
  amount       bigint NOT NULL CHECK (amount > 0),
  PRIMARY KEY (tenant_id, write_off_id, charge_id),
  FOREIGN KEY (tenant_id, write_off_id) REFERENCES ar.write_off (tenant_id, id),
  FOREIGN KEY (tenant_id, charge_id) REFERENCES ar.receivable_entry (tenant_id, id)
);
CALL core.enable_tenant_rls('ar.write_off_charge');
CREATE OR REPLACE FUNCTION ar.write_off_charge_apply() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE v_account uuid;
BEGIN
  SELECT account_id INTO v_account FROM ar.write_off WHERE tenant_id = NEW.tenant_id AND id = NEW.write_off_id;
  UPDATE ar.receivable_entry SET open_amount = open_amount - NEW.amount
   WHERE tenant_id = NEW.tenant_id AND id = NEW.charge_id AND entry_type = 'Charge' AND account_id = v_account AND open_amount >= NEW.amount;
  IF NOT FOUND THEN
    RAISE EXCEPTION 'write-off of % from charge % exceeds what is open or is for another account', NEW.amount, NEW.charge_id USING ERRCODE = 'RC039';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER tr_ar_write_off_charge_apply BEFORE INSERT ON ar.write_off_charge FOR EACH ROW EXECUTE FUNCTION ar.write_off_charge_apply();
CREATE TRIGGER tr_ar_write_off_charge_ao BEFORE UPDATE OR DELETE ON ar.write_off_charge FOR EACH ROW EXECUTE FUNCTION ar.collection_allocation_append_only();

-- US-125 / CRD-007 / CRD-008: what the store chose for reminders and the automatic block. Empty = off (both are off until the store turns them on).
CREATE TABLE ar.credit_policy (
  tenant_id          uuid PRIMARY KEY,
  auto_block_days    int CHECK (auto_block_days BETWEEN 1 AND 365),   -- suspend an account whose invoice is this many days past its due date
  remind_before_days int CHECK (remind_before_days BETWEEN 1 AND 30), -- remind the customer when an invoice is this near its due date
  remind_after_days  int CHECK (remind_after_days BETWEEN 1 AND 90), -- and again once it is this many days late
  updated_by         uuid NOT NULL,
  updated_at         timestamptz NOT NULL DEFAULT now()
);
CALL core.enable_tenant_rls('ar.credit_policy');

GRANT USAGE ON SCHEMA ar TO rc_app, rc_worker, rc_reporting;
GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA ar TO rc_app;
GRANT SELECT ON ALL TABLES IN SCHEMA ar TO rc_worker, rc_reporting;
-- the nightly job suspends an account that is too late (CRD-008) and says so in its history; nothing else of an account is the worker's
GRANT UPDATE (status, version) ON ar.credit_account TO rc_worker;
GRANT INSERT ON ar.credit_account_change TO rc_worker;
RESET ROLE;
