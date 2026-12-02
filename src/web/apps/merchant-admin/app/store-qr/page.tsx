'use client';
import { useEffect, useState } from 'react';
import { codeOf, deleteWithCsrf, postJson } from '@/lib/client';
import { QrImage } from '../qr-image';

type Branch = { id: string; code: string; name: string };
type Invite = { id: string; url: string; expiresAt: string };

const ERRORS: Record<string, string> = {
  validation: 'شعبه و مدت اعتبار (۱ تا ۳۶۵ روز) را درست انتخاب کنید.',
  forbidden: 'نقش شما اجازه‌ی صدور QR پیشخوان را نمی‌دهد.',
  'customer-auth-not-configured': 'ورود مشتری در این محیط هنوز راه‌اندازی نشده است.',
};
const fa = (d: string) => new Date(d).toLocaleDateString('fa-IR');

/** US-142 / CUS-005: the counter QR of a branch. The customer scans it, signs in with a phone code and joins with separate consents. */
export default function StoreQrPage() {
  const [branches, setBranches] = useState<Branch[] | null>(null);
  const [branchId, setBranchId] = useState('');
  const [days, setDays] = useState('90');
  const [invite, setInvite] = useState<Invite | null>(null);
  const [error, setError] = useState('');

  useEffect(() => {
    void (async () => {
      const r = await fetch('/bff/branches', { cache: 'no-store' });
      if (!r.ok) { setError(await codeOf(r)); setBranches([]); return; }
      const list: Branch[] = await r.json();
      setBranches(list);
      setBranchId(list[0]?.id ?? '');
    })();
  }, []);

  async function create(e: React.FormEvent) {
    e.preventDefault();
    setError(''); setInvite(null);
    const r = await postJson('/bff/store-invites', { branchId, expiresInDays: Number(days) });
    if (r.status !== 201) return setError(await codeOf(r));
    setInvite(await r.json());
  }

  async function revoke() {
    if (!invite || !window.confirm('این QR باطل شود؟ برچسب‌های چاپ‌شده دیگر کار نمی‌کنند.')) return;
    const r = await deleteWithCsrf(`/bff/store-invites/${invite.id}`);
    if (r.status !== 204) return setError(await codeOf(r));
    setInvite(null);
  }

  if (!branches) return <p>در حال بارگذاری…</p>;
  return (
    <section>
      <h1>QR پیشخوان برای عضویت مشتری</h1>
      <p>این QR را چاپ و کنار صندوق نصب کنید. مشتری با اسکن آن، با کد پیامکی وارد می‌شود و با رضایت‌های جدا عضو فروشگاه می‌شود. هر QR تا زمان انقضا معتبر است و می‌توانید آن را باطل کنید.</p>
      <form onSubmit={(e) => void create(e)} data-testid="invite-form">
        <label>شعبه
          <select name="branch" value={branchId} onChange={(e) => setBranchId(e.target.value)}>
            {branches.map((b) => <option key={b.id} value={b.id}>{b.name}</option>)}
          </select>
        </label>
        <label>اعتبار
          <select name="days" value={days} onChange={(e) => setDays(e.target.value)}>
            <option value="30">۳۰ روز</option><option value="90">۹۰ روز</option><option value="365">یک سال</option>
          </select>
        </label>
        <button type="submit" data-testid="create-invite" disabled={!branchId}>ساخت QR</button>
      </form>
      {error && <p role="alert" data-testid="invite-error">{ERRORS[error] ?? error}</p>}
      {invite && (
        <div role="status" data-testid="invite" style={{ textAlign: 'center' }}>
          <QrImage text={invite.url} size={220} label="QR پیشخوان برای عضویت مشتری" testId="invite-qr" />
          <p dir="ltr" data-testid="invite-url" style={{ wordBreak: 'break-all', fontSize: 12 }}>{invite.url}</p>
          <p>اعتبار تا {fa(invite.expiresAt)}</p>
          <button type="button" onClick={() => window.print()}>چاپ</button>{' '}
          <button type="button" onClick={() => void revoke()} data-testid="revoke-invite">ابطال</button>
        </div>
      )}
    </section>
  );
}
