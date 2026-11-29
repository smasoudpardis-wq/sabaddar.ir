import { callApi, problem, relay, signedIn } from '@/lib/portal';

export const dynamic = 'force-dynamic';

export async function GET() {
  if (!(await signedIn())) return problem(401, 'invalid-token', 'Not signed in');
  return relay(await callApi('/api/v1/c/memberships'));
}
