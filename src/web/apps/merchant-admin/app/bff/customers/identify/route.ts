import { NextRequest } from 'next/server';
import { callApi, csrfOk, currentSession, problem, relay } from '@/lib/http';

export const dynamic = 'force-dynamic';

/** identifyCustomer (US-143, CUS-004/005): by the customer's public code or QR; answers only this store's member, masked. */
export async function POST(req: NextRequest) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  if (!csrfOk(req, session)) return problem(403, 'csrf', 'CSRF check failed');
  const body = (await req.json().catch(() => null)) as { publicCode?: unknown; qrToken?: unknown } | null;
  if (!body || (typeof body.publicCode !== 'string' && typeof body.qrToken !== 'string')) return problem(400, 'validation', 'publicCode or qrToken required');
  return relay(await callApi(session, 'POST', '/api/v1/customers/identify',
    typeof body.publicCode === 'string' ? { publicCode: body.publicCode } : { qrToken: body.qrToken }));
}
