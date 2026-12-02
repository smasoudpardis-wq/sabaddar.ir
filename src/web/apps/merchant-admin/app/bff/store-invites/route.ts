import { NextRequest } from 'next/server';
import { callApi, csrfOk, currentSession, isUuid, problem, relay } from '@/lib/http';

export const dynamic = 'force-dynamic';

/** createStoreInvite (US-142, CUS-005): a signed link for the counter QR of one branch. */
export async function POST(req: NextRequest) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  if (!csrfOk(req, session)) return problem(403, 'csrf', 'CSRF check failed');
  const body = (await req.json().catch(() => null)) as { branchId?: unknown; expiresInDays?: unknown } | null;
  if (!body || typeof body.branchId !== 'string' || !isUuid(body.branchId)) return problem(400, 'validation', 'branchId required');
  return relay(await callApi(session, 'POST', '/api/v1/store-invites', { branchId: body.branchId, expiresInDays: body.expiresInDays }));
}
