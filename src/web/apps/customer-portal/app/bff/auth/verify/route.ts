import { NextRequest, NextResponse } from 'next/server';
import { callApi, config, cookieName, isUuid, originOk, problem, relay, TOKEN_SECONDS } from '@/lib/portal';

export const dynamic = 'force-dynamic';

/** verifyPortalOtp: on success the token goes into an HttpOnly cookie and only the public code comes back to the page. */
export async function POST(req: NextRequest) {
  if (!originOk(req)) return problem(403, 'csrf', 'Cross-origin request refused');
  const body = (await req.json().catch(() => null)) as { challengeId?: unknown; code?: unknown } | null;
  if (!body || !isUuid(body.challengeId) || typeof body.code !== 'string' || !/^\d{6}$/.test(body.code)) return problem(400, 'validation', 'challengeId and a 6-digit code');
  const r = await callApi('/api/v1/c/auth/otp/verify', { method: 'POST', body: { challengeId: body.challengeId, code: body.code }, token: null });
  if (!r.ok) return relay(r);
  const j = (await r.json()) as { accessToken: string; publicCode: string; isNewCustomer: boolean };
  const res = NextResponse.json({ publicCode: j.publicCode, isNewCustomer: j.isNewCustomer }, { headers: { 'cache-control': 'no-store' } });
  res.cookies.set(cookieName(), j.accessToken, { httpOnly: true, sameSite: 'strict', secure: config.secureCookies(), path: '/', maxAge: TOKEN_SECONDS });
  return res;
}
