import { NextRequest } from 'next/server';
import { callApi, csrfOk, currentSession, isUuid, problem, relay } from '@/lib/http';

export const dynamic = 'force-dynamic';

/** attachCustomer (US-094, CUS-006): exactly one of the member's id, public code or one-use QR; only these fields are passed on. */
export async function POST(req: NextRequest, { params }: { params: Promise<{ id: string }> }) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  if (!csrfOk(req, session)) return problem(403, 'csrf', 'CSRF check failed');
  const { id } = await params;
  if (!isUuid(id)) return problem(404, 'not-found', 'Not found');
  const body = (await req.json().catch(() => null)) as Record<string, unknown> | null;
  if (!body) return problem(400, 'validation', 'JSON body required');
  const { expectedVersion, tenantCustomerId, publicCode, qrToken } = body; // allow-list
  return relay(await callApi(session, 'POST', `/api/v1/pos/sales/${id}/customer`, { expectedVersion, tenantCustomerId, publicCode, qrToken }));
}
