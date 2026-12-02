import { NextRequest } from 'next/server';
import { callApi, isUuid, originOk, problem, relay, signedIn } from '@/lib/portal';

export const dynamic = 'force-dynamic';

/** portalLeaveStore (CUS-010): the customer leaves this store. */
export async function DELETE(req: NextRequest, { params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  if (!(await signedIn())) return problem(401, 'invalid-token', 'Not signed in');
  if (!originOk(req)) return problem(403, 'csrf', 'Cross-origin request refused');
  if (!isUuid(id)) return problem(404, 'not-found', 'Not found');
  return relay(await callApi(`/api/v1/c/memberships/${id}`, { method: 'DELETE' }));
}
