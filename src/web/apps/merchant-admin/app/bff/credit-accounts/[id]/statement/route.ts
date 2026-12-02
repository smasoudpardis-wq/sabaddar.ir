import { NextRequest } from 'next/server';
import { callApi, currentSession, isUuid, problem, relay } from '@/lib/http';

export const dynamic = 'force-dynamic';

/** getStatement (US-124, CRD-006): the customer's movements with a running balance. */
export async function GET(req: NextRequest, { params }: { params: Promise<{ id: string }> }) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  const { id } = await params;
  if (!isUuid(id)) return problem(404, 'not-found', 'Not found');
  const q = new URLSearchParams();
  for (const k of ['from', 'to']) {
    const v = req.nextUrl.searchParams.get(k);
    if (v) q.set(k, v);
  }
  return relay(await callApi(session, 'GET', `/api/v1/credit-accounts/${id}/statement${q.size ? `?${q}` : ''}`));
}
