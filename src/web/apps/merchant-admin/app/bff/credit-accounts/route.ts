import { NextRequest } from 'next/server';
import { callApi, csrfOk, currentSession, isIdempotencyKey, isUuid, problem, relay } from '@/lib/http';

export const dynamic = 'force-dynamic';

/** listCreditAccounts (US-121, CRD-001). */
export async function GET(req: NextRequest) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  const q = new URLSearchParams();
  for (const k of ['status', 'cursor', 'limit']) {
    const v = req.nextUrl.searchParams.get(k);
    if (v) q.set(k, v);
  }
  return relay(await callApi(session, 'GET', `/api/v1/credit-accounts${q.size ? `?${q}` : ''}`));
}

/** createCreditAccount (US-121, BR-080/081): idempotent; above the threshold the browser retries with X-Approval-Id. Only the identity fields are passed on. */
export async function POST(req: NextRequest) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  if (!csrfOk(req, session)) return problem(403, 'csrf', 'CSRF check failed');
  const key = req.headers.get('idempotency-key');
  if (!isIdempotencyKey(key)) return problem(400, 'idempotency-key-required', 'Idempotency-Key is required');
  const approval = req.headers.get('x-approval-id');
  if (approval && !isUuid(approval)) return problem(400, 'validation', 'X-Approval-Id must be a UUID');
  const body = (await req.json().catch(() => null)) as Record<string, unknown> | null;
  if (!body) return problem(400, 'validation', 'JSON body required');
  const { tenantCustomerId, creditIdentity, creditLimit, paymentTermDays, blockOnOverdue } = body; // allow-list
  const headers: Record<string, string> = { 'idempotency-key': key! };
  if (approval) headers['x-approval-id'] = approval;
  return relay(await callApi(session, 'POST', '/api/v1/credit-accounts', { tenantCustomerId, creditIdentity, creditLimit, paymentTermDays, blockOnOverdue }, headers));
}
