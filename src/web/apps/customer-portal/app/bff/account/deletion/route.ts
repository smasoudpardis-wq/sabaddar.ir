import { NextRequest } from 'next/server';
import { callApi, originOk, problem, relay, signedIn } from '@/lib/portal';

export const dynamic = 'force-dynamic';

/** portalGetDeletion: the open request (404 when none). */
export async function GET() {
  if (!(await signedIn())) return problem(401, 'invalid-token', 'Not signed in');
  return relay(await callApi('/api/v1/c/account/deletion'));
}

/** portalRequestDeletion (NFR-PRIV-003): erased after 30 days unless cancelled; refused while a store is owed. */
export async function POST(req: NextRequest) {
  if (!(await signedIn())) return problem(401, 'invalid-token', 'Not signed in');
  if (!originOk(req)) return problem(403, 'csrf', 'Cross-origin request refused');
  return relay(await callApi('/api/v1/c/account/deletion', { method: 'POST' }));
}

/** portalCancelDeletion */
export async function DELETE(req: NextRequest) {
  if (!(await signedIn())) return problem(401, 'invalid-token', 'Not signed in');
  if (!originOk(req)) return problem(403, 'csrf', 'Cross-origin request refused');
  return relay(await callApi('/api/v1/c/account/deletion', { method: 'DELETE' }));
}
