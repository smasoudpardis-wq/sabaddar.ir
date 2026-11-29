import { NextRequest } from 'next/server';
import { callApi, csrfOk, currentSession, problem, relay } from '@/lib/http';

export const dynamic = 'force-dynamic';

/** getCreditPolicy (US-125, CRD-007/008). */
export async function GET(req: NextRequest) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  return relay(await callApi(session, 'GET', '/api/v1/settings/credit-policy'));
}

/** updateCreditPolicy: only the three day counts are passed on; an absent one is off. */
export async function PUT(req: NextRequest) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  if (!csrfOk(req, session)) return problem(403, 'csrf', 'CSRF check failed');
  const body = (await req.json().catch(() => null)) as Record<string, unknown> | null;
  if (!body) return problem(400, 'validation', 'JSON body required');
  const { autoBlockDays, remindBeforeDays, remindAfterDays } = body;
  return relay(await callApi(session, 'PUT', '/api/v1/settings/credit-policy', { autoBlockDays, remindBeforeDays, remindAfterDays }));
}
