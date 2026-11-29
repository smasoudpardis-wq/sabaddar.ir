-- D10 §5.13 / D03 PM-09: independent consistency oracles, run nightly in production and after every test/load run.
-- Run as superuser (creates the tenant-directory role); the runner itself executes as rc_worker under RLS.

-- Tenant directory (D-37): the ONLY BYPASSRLS role; can read nothing but tenant ids/status, via one function.
-- (role rc_tenant_directory is created in 00_bootstrap_superuser.sql)
GRANT USAGE ON SCHEMA platform, core TO rc_tenant_directory;
GRANT SELECT (id, status) ON platform.tenant TO rc_tenant_directory;

CREATE OR REPLACE FUNCTION core.list_tenant_ids() RETURNS SETOF uuid
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS
$$ SELECT id FROM platform.tenant WHERE status <> 'Closed' ORDER BY id $$;
GRANT CREATE ON SCHEMA core TO rc_tenant_directory;  -- a new owner needs CREATE on the schema; revoked at once (fitness 6)
ALTER FUNCTION core.list_tenant_ids() OWNER TO rc_tenant_directory;
REVOKE CREATE ON SCHEMA core FROM rc_tenant_directory;
REVOKE ALL ON FUNCTION core.list_tenant_ids() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION core.list_tenant_ids() TO rc_worker;

SET ROLE rc_migrator;
-- INV-004.1 / D-19 (US-062): run by the Workers every minute: in every store the active reservations whose time has
-- passed become Expired and give their quantity back. The balances are locked in (variant, warehouse) order first, as
-- every posting does (INV-004), so expiry never deadlocks with a sale. Returns how many reservations expired.
CREATE OR REPLACE FUNCTION inv.expire_reservations() RETURNS int
LANGUAGE plpgsql AS $$
DECLARE t uuid; n int := 0; c int;
BEGIN
  FOR t IN SELECT * FROM core.list_tenant_ids() LOOP
    PERFORM set_config('app.tenant_id', t::text, true);   -- RLS scopes every statement below to tenant t
    PERFORM 1 FROM inv.stock_balance b
      JOIN (SELECT DISTINCT warehouse_id, variant_id FROM inv.stock_reservation WHERE status = 'Active' AND expires_at <= now()) e
        ON e.warehouse_id = b.warehouse_id AND e.variant_id = b.variant_id
      ORDER BY b.variant_id, b.warehouse_id FOR UPDATE OF b;
    WITH x AS (UPDATE inv.stock_reservation SET status = 'Expired', closed_at = now()
               WHERE status = 'Active' AND expires_at <= now() RETURNING warehouse_id, variant_id, qty_base),
         g AS (SELECT warehouse_id, variant_id, sum(qty_base) AS q, count(*) AS k FROM x GROUP BY 1, 2),
         u AS (UPDATE inv.stock_balance b SET reserved = b.reserved - g.q, version = b.version + 1
               FROM g WHERE b.warehouse_id = g.warehouse_id AND b.variant_id = g.variant_id RETURNING g.k)
    SELECT coalesce(sum(k), 0) INTO c FROM u;
    n := n + c;
  END LOOP;
  PERFORM set_config('app.tenant_id', '', true);
  RETURN n;
END $$;
REVOKE ALL ON FUNCTION inv.expire_reservations() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION inv.expire_reservations() TO rc_worker;

-- SAL-011 [ASM 24h]: carts (Draft or Held) idle for a day are Cancelled in every store, unless payments are in force on
-- them (those wait for a person: void or finalize). Run by the Workers with the reservation expiry. Returns how many.
CREATE OR REPLACE FUNCTION sales.expire_idle_carts(p_idle interval DEFAULT interval '24 hours') RETURNS int
LANGUAGE plpgsql AS $$
DECLARE t uuid; n int := 0; c int;
BEGIN
  FOR t IN SELECT * FROM core.list_tenant_ids() LOOP
    PERFORM set_config('app.tenant_id', t::text, true);
    UPDATE sales.sale s SET status = 'Cancelled', cancelled_at = now(), cancel_reason = 'auto-expired after inactivity', version = s.version + 1
     WHERE s.status IN ('Draft','Held') AND s.last_activity_at < now() - p_idle
       AND NOT EXISTS (SELECT 1 FROM sales.sale_tender x WHERE x.tenant_id = s.tenant_id AND x.sale_id = s.id AND x.voided_at IS NULL);
    GET DIAGNOSTICS c = ROW_COUNT;
    n := n + c;
  END LOOP;
  PERFORM set_config('app.tenant_id', '', true);
  RETURN n;
END $$;
REVOKE ALL ON FUNCTION sales.expire_idle_carts(interval) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION sales.expire_idle_carts(interval) TO rc_worker;

CREATE OR REPLACE FUNCTION core.run_oracles()
RETURNS TABLE (oracle text, tenant_id uuid, detail text)
LANGUAGE plpgsql AS $$
DECLARE t uuid;
BEGIN
  FOR t IN SELECT * FROM core.list_tenant_ids() LOOP
    PERFORM set_config('app.tenant_id', t::text, true);   -- RLS scopes every query below to tenant t

    -- O-2 stock projection = ledger (both directions), quantity and value (INV-001, INV-006)
    RETURN QUERY
      SELECT 'O-2'::text, t, format('warehouse=%s variant=%s on_hand=%s ledger=%s value=%s ledger_value=%s',
                                    x.warehouse_id, x.variant_id, x.on_hand, x.ledger, x.value_on_hand, x.ledger_value)
      FROM (SELECT COALESCE(b.warehouse_id, m.warehouse_id) AS warehouse_id, COALESCE(b.variant_id, m.variant_id) AS variant_id,
                   COALESCE(b.on_hand, 0) AS on_hand, COALESCE(m.q, 0) AS ledger,
                   COALESCE(b.value_on_hand, 0) AS value_on_hand, COALESCE(m.v, 0) AS ledger_value
            FROM inv.stock_balance b
            FULL JOIN (SELECT warehouse_id, variant_id, sum(qty_base) q, sum(total_cost) v FROM inv.stock_movement GROUP BY 1, 2) m
              ON m.warehouse_id = b.warehouse_id AND m.variant_id = b.variant_id) x
      WHERE x.on_hand <> x.ledger OR x.value_on_hand <> x.ledger_value;

    -- O-6 what a balance holds back = its active reservations (INV-004.1)
    RETURN QUERY SELECT 'O-6', t, format('warehouse=%s variant=%s reserved=%s reservations=%s', x.warehouse_id, x.variant_id, x.reserved, x.held)
      FROM (SELECT COALESCE(b.warehouse_id, r.warehouse_id) AS warehouse_id, COALESCE(b.variant_id, r.variant_id) AS variant_id,
                   COALESCE(b.reserved, 0) AS reserved, COALESCE(r.q, 0) AS held
            FROM inv.stock_balance b
            FULL JOIN (SELECT warehouse_id, variant_id, sum(qty_base) q FROM inv.stock_reservation WHERE status = 'Active' GROUP BY 1, 2) r
              ON r.warehouse_id = b.warehouse_id AND r.variant_id = b.variant_id) x
      WHERE x.reserved <> x.held;

    -- O-3 negative available where not allowed (DB CHECK should make this impossible)
    RETURN QUERY SELECT 'O-3', t, format('variant=%s available=%s', variant_id, on_hand - reserved)
      FROM inv.stock_balance WHERE NOT allow_negative AND on_hand - reserved < 0;

    -- O-4 duplicate invoice numbers / duplicate postings per source
    RETURN QUERY SELECT 'O-4', t, format('invoice_no=%s count=%s', invoice_no, count(*))
      FROM sales.sale WHERE invoice_no IS NOT NULL GROUP BY branch_id, fiscal_year, invoice_no HAVING count(*) > 1;
    RETURN QUERY SELECT 'O-4', t, format('journal source %s/%s/%s count=%s', source_type, source_id, purpose, count(*))
      FROM acc.journal_entry WHERE source_type IS NOT NULL GROUP BY source_type, source_id, purpose HAVING count(*) > 1;
    -- O-4 an idempotency record is InProgress only inside its own transaction; a committed one is a bug (US-006)
    RETURN QUERY SELECT 'O-4', t, format('idempotency key %s committed InProgress', key)
      FROM core.idempotency_record WHERE status = 'InProgress';

    -- O-5 posted journals balanced with >= 2 lines
    RETURN QUERY SELECT 'O-5', t, format('journal=%s dr=%s cr=%s lines=%s', e.id, sum(l.debit), sum(l.credit), count(l.*))
      FROM acc.journal_entry e LEFT JOIN acc.journal_line l ON l.entry_id = e.id
      WHERE e.status IN ('Posted', 'Reversed') GROUP BY e.id
      HAVING COALESCE(sum(l.debit), 0) <> COALESCE(sum(l.credit), 0) OR count(l.*) < 2;

    -- O-12 every finalized sale has exactly one live original tax invoice
    RETURN QUERY SELECT 'O-12', t, format('sale=%s live_tax_invoices=%s', s.id, count(ti.id))
      FROM sales.sale s
      LEFT JOIN tax.tax_invoice ti ON ti.source_type = 'Sale' AND ti.source_id = s.id AND ti.kind = 'Original'
                                  AND ti.status <> 'Superseded'
      WHERE s.status = 'Finalized' GROUP BY s.id HAVING count(ti.id) <> 1;

    -- O-13 credit account outstanding = receivable sub-ledger
    RETURN QUERY SELECT 'O-13', t, format('account=%s outstanding=%s ledger=%s', a.id, a.outstanding, COALESCE(sum(r.sign * r.amount), 0))
      FROM ar.credit_account a LEFT JOIN ar.receivable_entry r ON r.account_id = a.id
      GROUP BY a.id, a.outstanding HAVING a.outstanding <> COALESCE(sum(r.sign * r.amount), 0);

    -- O-15 an invoice's open amount = its amount − what collections allocated to it (credit notes extend this when they land)
    RETURN QUERY SELECT 'O-15', t, format('charge=%s open=%s expected=%s', c.id, c.open_amount,
                                         c.amount - COALESCE((SELECT sum(al.amount) FROM ar.collection_allocation al WHERE al.charge_id = c.id AND al.tenant_id = c.tenant_id), 0)
                                                  - COALESCE((SELECT sum(w.amount) FROM ar.write_off_charge w WHERE w.charge_id = c.id AND w.tenant_id = c.tenant_id), 0))
      FROM ar.receivable_entry c
      WHERE c.entry_type = 'Charge'
        AND c.open_amount <> c.amount
                             - COALESCE((SELECT sum(al.amount) FROM ar.collection_allocation al WHERE al.charge_id = c.id AND al.tenant_id = c.tenant_id), 0)
                             - COALESCE((SELECT sum(w.amount) FROM ar.write_off_charge w WHERE w.charge_id = c.id AND w.tenant_id = c.tenant_id), 0);

    -- O-14 audit hash chain intact
    RETURN QUERY SELECT 'O-14', t, format('chain broken at seq %s', audit.verify_chain())
      WHERE audit.verify_chain() IS NOT NULL;
  END LOOP;
END $$;
GRANT EXECUTE ON FUNCTION core.run_oracles() TO rc_worker;
RESET ROLE;
