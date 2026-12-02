import { NextRequest } from 'next/server';
import { callApi, isUuid, originOk, problem, relay, signedIn } from '@/lib/portal';

export const dynamic = 'force-dynamic';

/** portalUpdateConsents (CUS-007): a change takes effect at once on what the store may send. */
export async function PUT(req: NextRequest, { params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  if (!(await signedIn())) return problem(401, 'invalid-token', 'Not signed in');
  if (!originOk(req)) return problem(403, 'csrf', 'Cross-origin request refused');
  if (!isUuid(id)) return problem(404, 'not-found', 'Not found');
  const body = (await req.json().catch(() => null)) as { consents?: unknown; policyVersion?: unknown } | null;
  if (!body || !Array.isArray(body.consents) || typeof body.policyVersion !== 'string') return problem(400, 'validation', 'consents and policyVersion');
  return relay(await callApi(`/api/v1/c/memberships/${id}/consents`, { method: 'PUT', body: { consents: body.consents, policyVersion: body.policyVersion } }));
}
