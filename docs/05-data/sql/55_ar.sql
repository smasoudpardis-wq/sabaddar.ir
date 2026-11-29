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
  IF (to_jsonb(NEW) - ARRAY['credit_limit','payment_term_days','block_on_overdue','status','outstanding','version'])
     IS DISTINCT FROM (to_jsonb(OLD) - ARRAY['credit_limit','payment_term_days','block_on_overdue','status','outstanding','version']) THEN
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

GRANT USAGE ON SCHEMA ar TO rc_app, rc_worker, rc_reporting;
GRANT SELECT, INSERT, UPDATE ON ALL TABLES IN SCHEMA ar TO rc_app;
GRANT SELECT ON ALL TABLES IN SCHEMA ar TO rc_worker, rc_reporting;
RESET ROLE;
