import { NextRequest } from 'next/server';
import { callApi, csrfOk, currentSession, isIdempotencyKey, problem, relay } from '@/lib/http';

export const dynamic = 'force-dynamic';

/** writeOff (US-124, CRD-010): idempotent; always with a manager's approval for exactly these invoices (the browser retries with approvalId). */
export async function POST(req: NextRequest) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  if (!csrfOk(req, session)) return problem(403, 'csrf', 'CSRF check failed');
  const key = req.headers.get('idempotency-key');
  if (!isIdempotencyKey(key)) return problem(400, 'idempotency-key-required', 'Idempotency-Key is required');
  const body = (await req.json().catch(() => null)) as Record<string, unknown> | null;
  if (!body) return problem(400, 'validation', 'JSON body required');
  const { chargeIds, reason, approvalId } = body; // allow-list
  return relay(await callApi(session, 'POST', '/api/v1/receivables/write-offs', { chargeIds, reason, approvalId }, { 'idempotency-key': key! }));
}
