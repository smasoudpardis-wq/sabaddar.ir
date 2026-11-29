import { NextRequest, NextResponse } from 'next/server';
import { config, cookieName, originOk, problem } from '@/lib/portal';

export const dynamic = 'force-dynamic';

export async function POST(req: NextRequest) {
  if (!originOk(req)) return problem(403, 'csrf', 'Cross-origin request refused');
  const res = new NextResponse(null, { status: 204, headers: { 'cache-control': 'no-store' } });
  res.cookies.set(cookieName(), '', { httpOnly: true, sameSite: 'strict', secure: config.secureCookies(), path: '/', maxAge: 0 });
  return res;
}
