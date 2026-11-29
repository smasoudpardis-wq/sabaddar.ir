import { NextRequest } from 'next/server';
import { callApi, csrfOk, currentSession, isIdempotencyKey, problem, relay } from '@/lib/http';

export const dynamic = 'force-dynamic';

/** recordCollection (US-123, CRD-004): idempotent; oldest invoice first unless the invoices are named. Cash goes into the signed-in cashier's open shift. */
export async function POST(req: NextRequest) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  if (!csrfOk(req, session)) return problem(403, 'csrf', 'CSRF check failed');
  const key = req.headers.get('idempotency-key');
  if (!isIdempotencyKey(key)) return problem(400, 'idempotency-key-required', 'Idempotency-Key is required');
  const body = (await req.json().catch(() => null)) as Record<string, unknown> | null;
  if (!body) return problem(400, 'validation', 'JSON body required');
  const { creditAccountId, amount, method, referenceNo, shiftId, allocations } = body; // allow-list
  return relay(await callApi(session, 'POST', '/api/v1/receivables/collections',
    { creditAccountId, amount, method, referenceNo, shiftId, allocations }, { 'idempotency-key': key! }));
}
