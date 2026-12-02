import { NextRequest } from 'next/server';
import { callApi, isUuid, problem, relay, signedIn } from '@/lib/portal';

export const dynamic = 'force-dynamic';

export async function GET(_req: NextRequest, { params }: { params: Promise<{ id: string }> }) {
  const { id } = await params;
  if (!(await signedIn())) return problem(401, 'invalid-token', 'Not signed in');
  if (!isUuid(id)) return problem(404, 'not-found', 'Not found');
  return relay(await callApi(`/api/v1/c/memberships/${id}/credit`));
}
