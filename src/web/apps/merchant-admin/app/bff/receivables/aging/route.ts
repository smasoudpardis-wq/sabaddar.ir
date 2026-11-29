import { NextRequest } from 'next/server';
import { callApi, currentSession, problem, relay } from '@/lib/http';

export const dynamic = 'force-dynamic';

/** getAging (US-124, CRD-006): what each customer owes by how late it is. */
export async function GET(req: NextRequest) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  const q = new URLSearchParams();
  for (const k of ['cursor', 'limit']) {
    const v = req.nextUrl.searchParams.get(k);
    if (v) q.set(k, v);
  }
  return relay(await callApi(session, 'GET', `/api/v1/receivables/aging${q.size ? `?${q}` : ''}`));
}
