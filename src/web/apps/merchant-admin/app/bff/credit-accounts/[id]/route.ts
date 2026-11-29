import { NextRequest } from 'next/server';
import { callApi, csrfOk, currentSession, isUuid, problem, relay } from '@/lib/http';

export const dynamic = 'force-dynamic';

type Ctx = { params: Promise<{ id: string }> };

/** getCreditAccount (US-121). */
export async function GET(req: NextRequest, { params }: Ctx) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  const { id } = await params;
  if (!isUuid(id)) return problem(404, 'not-found', 'Not found');
  return relay(await callApi(session, 'GET', `/api/v1/credit-accounts/${id}`));
}

/** updateCreditAccount (US-121, BR-081, CRD-008): limit, term, block flag or status; a raise past the threshold retries with X-Approval-Id. */
export async function PATCH(req: NextRequest, { params }: Ctx) {
  const session = await currentSession(req);
  if (!session) return problem(401, 'invalid-token', 'Not signed in');
  if (!csrfOk(req, session)) return problem(403, 'csrf', 'CSRF check failed');
  const { id } = await params;
  if (!isUuid(id)) return problem(404, 'not-found', 'Not found');
  const approval = req.headers.get('x-approval-id');
  if (approval && !isUuid(approval)) return problem(400, 'validation', 'X-Approval-Id must be a UUID');
  const body = (await req.json().catch(() => null)) as Record<string, unknown> | null;
  if (!body) return problem(400, 'validation', 'JSON body required');
  const { expectedVersion, creditLimit, paymentTermDays, status, blockOnOverdue, reason } = body; // allow-list
  const headers: Record<string, string> = {};
  if (approval) headers['x-approval-id'] = approval;
  return relay(await callApi(session, 'PATCH', `/api/v1/credit-accounts/${id}`, { expectedVersion, creditLimit, paymentTermDays, status, blockOnOverdue, reason }, headers));
}
