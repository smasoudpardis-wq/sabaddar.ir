import { NextRequest } from 'next/server';
import { callApi, originOk, problem, relay, signedIn } from '@/lib/portal';

export const dynamic = 'force-dynamic';

/** issueMyQr (CUS-005): a short-lived QR the cashier scans to find the customer. */
export async function POST(req: NextRequest) {
  if (!(await signedIn())) return problem(401, 'invalid-token', 'Not signed in');
  if (!originOk(req)) return problem(403, 'csrf', 'Cross-origin request refused');
  return relay(await callApi('/api/v1/c/me/qr', { method: 'POST' }));
}
