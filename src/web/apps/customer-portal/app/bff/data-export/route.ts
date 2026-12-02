import { NextRequest } from 'next/server';
import { callApi, originOk, problem, relay, signedIn } from '@/lib/portal';

export const dynamic = 'force-dynamic';

/** portalExportMyData (NFR-PRIV-003): the customer's own data as JSON. */
export async function POST(req: NextRequest) {
  if (!(await signedIn())) return problem(401, 'invalid-token', 'Not signed in');
  if (!originOk(req)) return problem(403, 'csrf', 'Cross-origin request refused');
  return relay(await callApi('/api/v1/c/data-export', { method: 'POST' }));
}
