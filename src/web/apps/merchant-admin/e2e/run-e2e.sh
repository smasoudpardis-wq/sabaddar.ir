#!/usr/bin/env bash
# US-021 + US-022 end-to-end proof: Keycloak (realm-as-code) + RetailCloud.Api + merchant-admin BFF + Valkey + browser.
# Prerequisites: Keycloak on 127.0.0.1:8080 (src/backend/dev/keycloak), Valkey on VALKEY_URL (default 127.0.0.1:6379),
# a test DB prepared by src/backend/scripts/setup-test-db.sh, PGHOST/PGPORT/PGUSER (superuser, seeding only) and
# RC_TEST_PG (app role), the BFF built (npm run build), and NODE_PATH pointing at a node_modules with playwright.
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"; APP="$(cd "$HERE/.." && pwd)"; BACKEND="$(cd "$APP/../../../backend" && pwd)"
KC=${KC:-http://127.0.0.1:8080}; DB=${DB:-rc_it}; LOGS=${LOGS:-$(mktemp -d)}
export VALKEY_URL=${VALKEY_URL:-redis://127.0.0.1:6379}
ISSUER="$KC/realms/merchant"

# 1. Keycloak: subject of owner@spike.test; remove any TOTP from earlier runs so enrolment is exercised every time.
ADMIN=$(curl -sf -d grant_type=password -d client_id=admin-cli -d username=admin -d password=admin \
  "$KC/realms/master/protocol/openid-connect/token" | python3 -c 'import json,sys;print(json.load(sys.stdin)["access_token"])')
AUTH="authorization: Bearer $ADMIN"
SUB=$(curl -sf -H "$AUTH" "$KC/admin/realms/merchant/users?username=owner@spike.test&exact=true" | python3 -c 'import json,sys;print(json.load(sys.stdin)[0]["id"])')
for c in $(curl -sf -H "$AUTH" "$KC/admin/realms/merchant/users/$SUB/credentials" | python3 -c 'import json,sys;print(" ".join(c["id"] for c in json.load(sys.stdin) if c["type"]=="otp"))'); do
  curl -sf -X DELETE -H "$AUTH" "$KC/admin/realms/merchant/users/$SUB/credentials/$c"
done
curl -sf -X DELETE -H "$AUTH" "$KC/admin/realms/merchant/users/$SUB/sessions" 2>/dev/null || true
CASHIER_SUB=$(curl -sf -H "$AUTH" "$KC/admin/realms/merchant/users?username=cashier@spike.test&exact=true" | python3 -c 'import json,sys;print(json.load(sys.stdin)[0]["id"])')
# newowner@spike.test signs up from scratch (UC-10): no TOTP, no RetailCloud user.
NEW_SUB=$(curl -sf -H "$AUTH" "$KC/admin/realms/merchant/users?username=newowner@spike.test&exact=true" | python3 -c 'import json,sys;print(json.load(sys.stdin)[0]["id"])')
for c in $(curl -sf -H "$AUTH" "$KC/admin/realms/merchant/users/$NEW_SUB/credentials" | python3 -c 'import json,sys;print(" ".join(c["id"] for c in json.load(sys.stdin) if c["type"]=="otp"))'); do
  curl -sf -X DELETE -H "$AUTH" "$KC/admin/realms/merchant/users/$NEW_SUB/credentials/$c"
done

# 2. Seed: the owner is TenantOwner of store A (MFA required, IAM-003), Cashier of store B (no MFA), and a foreign store.
T1=0194f000-0000-7000-8000-0000000000a1; T2=0194f000-0000-7000-8000-0000000000a2; TF=0194f000-0000-7000-8000-0000000000af
U=0194f000-0000-7000-8000-0000000000b1; APPROVAL=0194f000-0000-7000-8000-0000000000c1; SUPPORT=0194f000-0000-7000-8000-0000000000d1
psql -v ON_ERROR_STOP=1 -q -d "$DB" <<SQL
-- Clean-up of earlier runs: as superuser with triggers off (the last-owner rule would refuse it; FK order irrelevant).
SET session_replication_role = replica;
DELETE FROM iam.user_pin WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM iam.role_assignment WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM iam.tenant_membership WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM iam.merchant_user WHERE id = '$U' OR (idp_issuer = '$ISSUER' AND idp_subject = '$SUB');
DELETE FROM iam.invitation WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM iam.approval_request WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM iam.support_access_request WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM iam.role_assignment WHERE user_id IN (SELECT id FROM iam.merchant_user WHERE idp_issuer = '$ISSUER' AND idp_subject = '$CASHIER_SUB');
DELETE FROM iam.tenant_membership WHERE user_id IN (SELECT id FROM iam.merchant_user WHERE idp_issuer = '$ISSUER' AND idp_subject = '$CASHIER_SUB');
DELETE FROM iam.merchant_user WHERE idp_issuer = '$ISSUER' AND idp_subject = '$CASHIER_SUB';
DELETE FROM pay.settlement_line WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM pay.settlement_import WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM pay.payment WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM sales.invoice_sequence WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM core.outbox WHERE tenant_id IN ('$T1','$T2','$TF') AND event_type = 'sales.sale-finalized';
DELETE FROM sales.sale_line WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM sales.sale_tender WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM sales.sale WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM sales.cash_movement WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM sales.shift WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM merch.receipt_template_override WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.supplier_payment WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.purchase_return_line WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.purchase_return WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.goods_receipt_line WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.goods_receipt WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.supplier WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM acc.journal_line WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM acc.journal_entry WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM acc.account_role WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM acc.account WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM acc.fiscal_period WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.stock_adjustment WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.count_entry WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.count_line WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.inventory_count WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.stock_transfer WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.reorder_point WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.stock_movement WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.posted_source WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.stock_balance WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM inv.warehouse WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM platform.terminal WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM platform.pairing_code WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM platform.register WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM platform.branch WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM merch.weighted_barcode_profile WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM merch.weighted_barcode_settings WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM merch.discount_rule WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM merch.manual_discount_cap WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM merch.price_list_item WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM merch.price_list WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM merch.tenant_product_barcode WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM merch.tenant_variant WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM merch.tenant_product WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM platform.integration_key WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM platform.tenant_retention WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM platform.subscription WHERE tenant_id IN ('$T1','$T2','$TF');
DELETE FROM platform.tenant WHERE id IN ('$T1','$T2','$TF');
DELETE FROM iam.role_assignment WHERE user_id IN (SELECT id FROM iam.merchant_user WHERE idp_issuer = '$ISSUER' AND idp_subject = '$NEW_SUB');
DELETE FROM iam.tenant_membership WHERE user_id IN (SELECT id FROM iam.merchant_user WHERE idp_issuer = '$ISSUER' AND idp_subject = '$NEW_SUB');
DELETE FROM iam.merchant_user WHERE idp_issuer = '$ISSUER' AND idp_subject = '$NEW_SUB';
SET session_replication_role = origin;
DELETE FROM catalog.catalog_suggestion WHERE gtin14 IN ('06260000000125', '06260000000132');
-- US-043: one moderated global catalog product for the suggestion check (global reference data, kept between runs)
INSERT INTO catalog.catalog_product (id, name, brand) VALUES ('0194f000-0000-7000-8000-0000000000c1', 'چای سیاه آزمایشی', 'برند آزمون') ON CONFLICT DO NOTHING;
INSERT INTO catalog.global_barcode (gtin14, catalog_product_id) VALUES ('06260000000101', '0194f000-0000-7000-8000-0000000000c1') ON CONFLICT DO NOTHING;
INSERT INTO platform.tenant (id, legal_name, industry_code) VALUES
  ('$T1','فروشگاه الف','supermarket'), ('$T2','فروشگاه ب','supermarket'), ('$TF','فروشگاه غریبه','supermarket');
UPDATE platform.tenant SET status = 'Suspended' WHERE id = '$T2';   -- US-015: store B is read-only (the E2E user is only a cashier there)
INSERT INTO platform.branch (tenant_id, id, code, name) VALUES ('$T1', gen_random_uuid(), 'B1', 'مرکزی');
INSERT INTO inv.warehouse (tenant_id, id, branch_id, code) SELECT '$T1', gen_random_uuid(), id, 'B1-MAIN' FROM platform.branch WHERE tenant_id = '$T1';
INSERT INTO platform.register (tenant_id, id, branch_id, code) SELECT '$T1', gen_random_uuid(), id, 'R1' FROM platform.branch WHERE tenant_id = '$T1';
INSERT INTO inv.warehouse (tenant_id, id, branch_id, code, kind) SELECT '$T1', gen_random_uuid(), id, 'B1-RET', 'ReturnsDamaged' FROM platform.branch WHERE tenant_id = '$T1';
INSERT INTO iam.approval_request (tenant_id, id, action, resource_type, resource_id, scope_type, condition, value, limit_value, reason, binding_hash, requested_by, expires_at)
  VALUES ('$T1', '$APPROVAL', 'pos.discount.apply', 'SaleLine', 'sale-e2e/1', 'Tenant', 'amount-limit', '20', '0', 'مشتری ثابت', sha256('e2e'), gen_random_uuid(), now() + interval '30 minutes');
INSERT INTO iam.support_access_request (tenant_id, id, requested_by, reason, duration_minutes)
  VALUES ('$T1', '$SUPPORT', 'https://platform.test|support-e2e', 'بررسی خطای گزارش فروش', 60);
INSERT INTO iam.merchant_user (id, idp_issuer, idp_subject, display_name) VALUES ('$U','$ISSUER','$SUB','مالک آزمایشی');
INSERT INTO iam.tenant_membership (tenant_id, user_id) VALUES ('$T1','$U'), ('$T2','$U');
INSERT INTO iam.role_assignment (tenant_id, id, user_id, role, scope_type) VALUES
  ('$T1', gen_random_uuid(), '$U', 'TenantOwner', 'Tenant'), ('$T2', gen_random_uuid(), '$U', 'Cashier', 'Tenant');
SQL

# 3. API, and the BFF with the Valkey session store. setsid: each server gets its own process group so the whole tree
#    (dotnet run → app, npx → next-server) is stopped. restart-bff.sh lets the browser test restart the BFF mid-session.
export SESSION_ENC_KEY=${SESSION_ENC_KEY:-$(head -c 32 /dev/urandom | base64)}
cat > "$LOGS/start-bff.sh" <<SH
#!/usr/bin/env bash
cd "$APP" && KC_ISSUER="$ISSUER" KC_CLIENT_ID=rc-bff-merchant KC_CLIENT_SECRET=dev-only-secret-change-me \
  APP_URL=http://127.0.0.1:3000 API_URL=http://127.0.0.1:5080 COOKIE_SECURE=false NEXT_TELEMETRY_DISABLED=1 \
  SESSION_STORE=valkey VALKEY_URL="$VALKEY_URL" SESSION_ENC_KEY="$SESSION_ENC_KEY" \
  setsid npx next start -H 127.0.0.1 -p 3000 >>"$LOGS/bff.log" 2>&1 &
echo \$! > "$LOGS/bff.pid"
for i in \$(seq 1 60); do curl -s --max-time 2 -o /dev/null http://127.0.0.1:3000/ && exit 0; sleep 0.5; done; exit 1
SH
cat > "$LOGS/restart-bff.sh" <<SH
#!/usr/bin/env bash
kill -- -\$(cat "$LOGS/bff.pid") 2>/dev/null || true
# next-server can leave its process group: also kill whatever still listens on :3000 and wait until the port is free
if command -v fuser >/dev/null; then fuser -k -n tcp 3000 >/dev/null 2>&1 || true; else pkill -f 'next-server' || true; fi
for i in \$(seq 1 40); do curl -s --max-time 1 -o /dev/null http://127.0.0.1:3000/ || break; sleep 0.25; done
exec "$LOGS/start-bff.sh"
SH
chmod +x "$LOGS/start-bff.sh" "$LOGS/restart-bff.sh"
# US-145: the customer portal (its own Next app, port 3100); needs only the API address, no Keycloak and no Valkey
PORTAL_APP="$(cd "$APP/../customer-portal" && pwd)"
cat > "$LOGS/start-portal.sh" <<SH
#!/usr/bin/env bash
cd "$PORTAL_APP" && APP_URL=http://127.0.0.1:3100 API_URL=http://127.0.0.1:5080 COOKIE_SECURE=false NEXT_TELEMETRY_DISABLED=1 \
  setsid npx next start -H 127.0.0.1 -p 3100 >>"$LOGS/portal.log" 2>&1 &
echo \$! > "$LOGS/portal.pid"
for i in \$(seq 1 60); do curl -s --max-time 2 -o /dev/null http://127.0.0.1:3100/ && exit 0; sleep 0.5; done; exit 1
SH
chmod +x "$LOGS/start-portal.sh"
# customer sign-in keys (US-141): throw-away values for this run only, never a real key
CUSTOMER_DEV_KEY=$(head -c 32 /dev/urandom | base64)
# US-121: one customer who is already a member of store A (the credit-account page finds them by their public code). The phone is
# sealed and indexed with the same throw-away key the API runs with, exactly as the API does (AES-256-GCM nonce||tag||cipher, HMAC blind index).
SEED_CUSTOMER=$(CUSTOMER_DEV_KEY="$CUSTOMER_DEV_KEY" node -e '
  const c = require("node:crypto"); const key = Buffer.from(process.env.CUSTOMER_DEV_KEY, "base64"); const phone = "+989121110001";
  const nonce = c.randomBytes(12); const ci = c.createCipheriv("aes-256-gcm", key, nonce); const enc = Buffer.concat([ci.update(phone, "utf8"), ci.final()]);
  const sealed = Buffer.concat([nonce, ci.getAuthTag(), enc]);
  const hash = c.createHmac("sha256", key).update("phone\0" + phone).digest();
  console.log(sealed.toString("hex") + " " + hash.toString("hex"))')
SEED_CUSTOMER2=$(CUSTOMER_DEV_KEY="$CUSTOMER_DEV_KEY" node -e '
  const c = require("node:crypto"); const key = Buffer.from(process.env.CUSTOMER_DEV_KEY, "base64"); const phone = "+989121110002";
  const nonce = c.randomBytes(12); const ci = c.createCipheriv("aes-256-gcm", key, nonce); const enc = Buffer.concat([ci.update(phone, "utf8"), ci.final()]);
  console.log(Buffer.concat([nonce, ci.getAuthTag(), enc]).toString("hex") + " " + c.createHmac("sha256", key).update("phone\0" + phone).digest().toString("hex"))')
psql -v ON_ERROR_STOP=1 -q -d "$DB" <<SQL
SET session_replication_role = replica;
DELETE FROM cid.verified_contact WHERE lookup_hash = decode(split_part('$SEED_CUSTOMER2', ' ', 2), 'hex');
DELETE FROM ar.credit_policy WHERE tenant_id = '$T1';
DELETE FROM ar.write_off_charge WHERE tenant_id = '$T1';
DELETE FROM ar.write_off WHERE tenant_id = '$T1';
DELETE FROM ar.collection_allocation WHERE tenant_id = '$T1';
DELETE FROM ar.collection WHERE tenant_id = '$T1';
DELETE FROM ar.credit_account_change WHERE tenant_id = '$T1';
DELETE FROM ar.receivable_entry WHERE tenant_id = '$T1';
DELETE FROM ar.credit_account WHERE tenant_id = '$T1';
DELETE FROM cid.tenant_customer_membership WHERE tenant_id = '$T1';
DELETE FROM cid.qr_token WHERE global_customer_id IN ('0194f000-0000-7000-8000-0000000000e1', '0194f000-0000-7000-8000-0000000000e4');
DELETE FROM cid.verified_contact WHERE global_customer_id = '0194f000-0000-7000-8000-0000000000e1';
DELETE FROM cid.global_customer WHERE id = '0194f000-0000-7000-8000-0000000000e1';
DELETE FROM cid.verified_contact WHERE lookup_hash = decode(split_part('$SEED_CUSTOMER', ' ', 2), 'hex');
SET session_replication_role = origin;
INSERT INTO cid.global_customer (id, public_code) VALUES ('0194f000-0000-7000-8000-0000000000e1', 'CU-E2ECRD23');
INSERT INTO cid.verified_contact (id, global_customer_id, contact_type, value_enc, lookup_hash, verified_at)
  VALUES ('0194f000-0000-7000-8000-0000000000e2', '0194f000-0000-7000-8000-0000000000e1', 'Mobile', decode(split_part('$SEED_CUSTOMER', ' ', 1), 'hex'), decode(split_part('$SEED_CUSTOMER', ' ', 2), 'hex'), now());
INSERT INTO cid.tenant_customer_membership (tenant_id, id, global_customer_id, join_source) VALUES ('$T1', '0194f000-0000-7000-8000-0000000000e3', '0194f000-0000-7000-8000-0000000000e1', 'Pos');
-- a second member for the register's credit sale (CR01): CU-E2ECRD24, number +989121110002
DELETE FROM cid.verified_contact WHERE global_customer_id = '0194f000-0000-7000-8000-0000000000e4';
DELETE FROM cid.global_customer WHERE id = '0194f000-0000-7000-8000-0000000000e4';
INSERT INTO cid.global_customer (id, public_code) VALUES ('0194f000-0000-7000-8000-0000000000e4', 'CU-E2ECRD24');
INSERT INTO cid.verified_contact (id, global_customer_id, contact_type, value_enc, lookup_hash, verified_at)
  VALUES ('0194f000-0000-7000-8000-0000000000e5', '0194f000-0000-7000-8000-0000000000e4', 'Mobile', decode(split_part('$SEED_CUSTOMER2', ' ', 1), 'hex'), decode(split_part('$SEED_CUSTOMER2', ' ', 2), 'hex'), now());
INSERT INTO cid.tenant_customer_membership (tenant_id, id, global_customer_id, join_source) VALUES ('$T1', '0194f000-0000-7000-8000-0000000000e6', '0194f000-0000-7000-8000-0000000000e4', 'Pos');
SQL
WORKER_PG=$(printf '%s' "$RC_TEST_PG" | sed 's/Username=rc_app_test;Password=rc_app_test/Username=rc_worker_test;Password=rc_worker_test/')
# next-server can outlive its process group after a restart; free the ports too so the next run starts clean.
free_ports() { for p in 3000 3100 5080 9464; do pid=$( (command -v fuser >/dev/null && fuser -n tcp "$p" 2>/dev/null) || true); [ -n "$pid" ] && kill $pid 2>/dev/null || true; done; }
cleanup() { kill -- -"${API_PID:-0}" 2>/dev/null || true; kill -- -"${WORKERS_PID:-0}" 2>/dev/null || true; free_ports; [ -f "$LOGS/bff.pid" ] && kill -- -"$(cat "$LOGS/bff.pid")" 2>/dev/null || true; [ -f "$LOGS/portal.pid" ] && kill -- -"$(cat "$LOGS/portal.pid")" 2>/dev/null || true; }
trap cleanup EXIT
# Build once, sequentially: two concurrent `dotnet run` builds race on the shared BuildingBlocks outputs
# (CI saw "deps.json is being used by another process" and the Workers never started).
( cd "$BACKEND" && dotnet build Hosts/RetailCloud.Api -v q -nologo >"$LOGS/build.log" 2>&1 && dotnet build Hosts/RetailCloud.Workers -v q -nologo >>"$LOGS/build.log" 2>&1 ) \
  || { echo "backend build failed"; tail -30 "$LOGS/build.log"; exit 1; }
# store A keeps books: receipts and adjustments post their entries in the same transaction (TEN-001.1)
( cd "$BACKEND" && env DOTNET_ENVIRONMENT=Development ConnectionStrings__Main="$WORKER_PG" \
  dotnet run --no-build --no-launch-profile --project Hosts/RetailCloud.Workers -- setup-accounting "$T1" >"$LOGS/setup-accounting.log" 2>&1 ) \
  || { echo "accounting setup failed"; tail -30 "$LOGS/setup-accounting.log"; exit 1; }
( cd "$BACKEND" && exec setsid env ASPNETCORE_URLS=http://127.0.0.1:5080 ASPNETCORE_ENVIRONMENT=Development \
  Auth__Merchant__Authority="$ISSUER" Auth__Merchant__RequireHttpsMetadata=false ConnectionStrings__Main="$RC_TEST_PG" \
  Auth__Customer__Key="$CUSTOMER_DEV_KEY" CustomerIdentity__EncryptionKey="$CUSTOMER_DEV_KEY" CustomerIdentity__IndexKey="$CUSTOMER_DEV_KEY" Receivables__EncryptionKey="$CUSTOMER_DEV_KEY" Receivables__IndexKey="$CUSTOMER_DEV_KEY" \
  dotnet run --no-build --no-launch-profile --project Hosts/RetailCloud.Api >"$LOGS/api.log" 2>&1 ) & API_PID=$!
( cd "$BACKEND" && exec setsid env DOTNET_ENVIRONMENT=Development ConnectionStrings__Main="$WORKER_PG" Observability__MetricsPort=9464 \
  dotnet run --no-build --no-launch-profile --project Hosts/RetailCloud.Workers >"$LOGS/workers.log" 2>&1 ) & WORKERS_PID=$!
"$LOGS/start-bff.sh" || { echo "BFF did not start"; tail -30 "$LOGS/bff.log"; exit 1; }
"$LOGS/start-portal.sh" || { echo "portal did not start"; tail -30 "$LOGS/portal.log"; exit 1; }
for i in $(seq 1 180); do curl -sf http://127.0.0.1:5080/health >/dev/null && break; sleep 1; done
curl -sf http://127.0.0.1:5080/health >/dev/null || { echo "API did not start"; tail -30 "$LOGS/api.log"; exit 1; }

# 4. Browser checks.
CUSTOMER_DEV_KEY="$CUSTOMER_DEV_KEY" T1=$T1 T2=$T2 TF=$TF APPROVAL_ID=$APPROVAL SUPPORT_ID=$SUPPORT APP_DIR="$APP" RESTART_BFF="$LOGS/restart-bff.sh" node "$HERE/bff.e2e.mjs" \
  || { echo "--- api.log"; tail -30 "$LOGS/api.log"; echo "--- workers.log"; tail -30 "$LOGS/workers.log"; echo "--- bff.log"; tail -30 "$LOGS/bff.log"; exit 1; }
