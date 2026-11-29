// Server-only helpers of the customer portal BFF (US-145). The customer token (10 minutes, HS256) is held in an HttpOnly cookie and
// never reaches browser scripts; when it expires the customer proves their number again (CUS-001). State-changing calls are
// same-origin only (Origin check on top of SameSite=Strict), as the portal has no other cross-site entry.
import { cookies, headers as requestHeaders } from 'next/headers';
import { NextRequest, NextResponse } from 'next/server';

const required = (name: string) => {
  const v = process.env[name];
  if (!v) throw new Error(`${name} is required`);
  return v;
};

export const config = {
  appUrl: () => required('APP_URL'),
  apiUrl: () => required('API_URL'),
  secureCookies: () => (process.env.COOKIE_SECURE ?? 'true') === 'true',
};

export const cookieName = () => (config.secureCookies() ? '__Host-rc_cust' : 'rc_cust');
export const TOKEN_SECONDS = 10 * 60;

export function problem(status: number, code: string, title: string) {
  return NextResponse.json({ type: `https://errors.retailcloud.example/${code}`, title, status, code },
    { status, headers: { 'content-type': 'application/problem+json', 'cache-control': 'no-store' } });
}

export const originOk = (req: NextRequest) => req.headers.get('origin') === new URL(config.appUrl()).origin;

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
export const isUuid = (v: unknown): v is string => typeof v === 'string' && UUID.test(v);

export async function callApi(path: string, init: { method?: string; body?: unknown; token?: string | null } = {}): Promise<Response> {
  const token = init.token === undefined ? (await cookies()).get(cookieName())?.value : init.token;
  const headers: Record<string, string> = {};
  if (token) headers.authorization = `Bearer ${token}`;
  if (init.body !== undefined) headers['content-type'] = 'application/json';
  const incoming = await requestHeaders();
  const ip = incoming.get('x-forwarded-for')?.split(',')[0]?.trim() || incoming.get('x-real-ip') || undefined;
  if (ip) headers['x-forwarded-for'] = ip;
  try {
    return await fetch(new URL(path, config.apiUrl()), {
      method: init.method ?? 'GET', headers, body: init.body === undefined ? undefined : JSON.stringify(init.body), cache: 'no-store',
    });
  } catch {
    return new Response(JSON.stringify({ type: 'https://errors.retailcloud.example/upstream-unavailable', title: 'Service temporarily unavailable', status: 502, code: 'upstream-unavailable' }),
      { status: 502, headers: { 'content-type': 'application/problem+json' } });
  }
}

export async function relay(r: Response): Promise<NextResponse> {
  const text = r.status === 204 ? null : await r.text();
  return new NextResponse(text, { status: r.status, headers: { 'content-type': r.headers.get('content-type') ?? 'application/json', 'cache-control': 'no-store' } });
}

/** Signed-in only: a missing cookie is answered here, an expired token by the API (401). */
export async function signedIn(): Promise<boolean> {
  return !!(await cookies()).get(cookieName())?.value;
}
