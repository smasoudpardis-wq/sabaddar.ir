import { NextRequest } from 'next/server';
import { callApi, originOk, problem, relay } from '@/lib/portal';

export const dynamic = 'force-dynamic';

/** startPortalOtp (CUS-001): the code goes by SMS to the number; the API limits tries. */
export async function POST(req: NextRequest) {
  if (!originOk(req)) return problem(403, 'csrf', 'Cross-origin request refused');
  const body = (await req.json().catch(() => null)) as { phone?: unknown } | null;
  if (!body || typeof body.phone !== 'string' || !/^(\+98|0)?9\d{9}$/.test(body.phone)) return problem(400, 'validation', 'phone: a mobile number');
  return relay(await callApi('/api/v1/c/auth/otp', { method: 'POST', body: { phone: body.phone }, token: null }));
}
