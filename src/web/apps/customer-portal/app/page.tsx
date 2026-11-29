'use client';
// US-145 / CUS-007, CUS-010, CRD-009: the customer's own page — their stores and what each may send them, their invoices, what they
// owe each store, and the QR the cashier scans. Everything shown is read from the API under their token; nothing is kept here.
import { useCallback, useEffect, useState } from 'react';
import { QrImage } from './qr-image';

type Consent = { purpose: string; channel: string; granted: boolean; policyVersion?: string };
type Membership = { membershipId: string; storeName: string; joinedAt: string; consents: Consent[] };
type Credit = { outstanding: string; overdue: string; nextDueDate: string | null; advance: string; openCharges: { chargeId: string; invoiceNo: string; open: string; dueDate: string }[] };
type Receipt = { saleId: string; membershipId: string; storeName: string; invoiceNo: string; total: string; finalizedAt: string };

const rial = (v: string) => Number(v).toLocaleString('fa-IR');
const CHANNELS: Record<string, string> = { Sms: 'پیامک', Bale: 'بله', Email: 'ایمیل', Push: 'اعلان' };
const PURPOSES: Record<string, string> = { Operational: 'اطلاع‌رسانی خدمات (فاکتور، سررسید)', Marketing: 'پیشنهاد و تبلیغ' };

async function api(path: string, method = 'GET', body?: unknown) {
  return fetch(`/bff${path}`, { method, cache: 'no-store', headers: body === undefined ? undefined : { 'content-type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
}

function Login({ onDone }: { onDone: () => void }) {
  const [phone, setPhone] = useState('');
  const [challenge, setChallenge] = useState<string | null>(null);
  const [code, setCode] = useState('');
  const [error, setError] = useState('');

  async function start(e: React.FormEvent) {
    e.preventDefault(); setError('');
    const r = await api('/auth/otp', 'POST', { phone: phone.trim() });
    if (r.ok) setChallenge(((await r.json()) as { challengeId: string }).challengeId);
    else setError(r.status === 429 ? 'تعداد درخواست‌ها زیاد است؛ کمی بعد دوباره تلاش کنید.' : 'شماره موبایل معتبر نیست.');
  }

  async function verify(e: React.FormEvent) {
    e.preventDefault(); setError('');
    const r = await api('/auth/verify', 'POST', { challengeId: challenge, code: code.trim() });
    if (r.ok) onDone(); else setError('کد اشتباه است یا منقضی شده.');
  }

  return (
    <section aria-labelledby="login-h">
      <h1 id="login-h">ورود به حساب من</h1>
      {!challenge ? (
        <form onSubmit={start}>
          <label htmlFor="phone">شماره موبایل</label><br />
          <input id="phone" data-testid="portal-phone" dir="ltr" inputMode="tel" autoComplete="tel" value={phone} onChange={(e) => setPhone(e.target.value)} />
          <button data-testid="portal-send-code" type="submit" disabled={!phone.trim()}>ارسال کد</button>
        </form>
      ) : (
        <form onSubmit={verify}>
          <label htmlFor="code">کد ارسال‌شده</label><br />
          <input id="code" data-testid="portal-code" dir="ltr" inputMode="numeric" autoComplete="one-time-code" maxLength={6} value={code} onChange={(e) => setCode(e.target.value)} />
          <button data-testid="portal-verify" type="submit" disabled={code.trim().length !== 6}>ورود</button>
        </form>
      )}
      {error && <p role="alert" data-testid="portal-error">{error}</p>}
    </section>
  );
}

function CreditBox({ membershipId }: { membershipId: string }) {
  const [credit, setCredit] = useState<Credit | null>(null);
  useEffect(() => {
    void (async () => {
      const r = await api(`/memberships/${membershipId}/credit`);
      if (r.ok) setCredit(await r.json());
    })();
  }, [membershipId]);
  if (!credit) return null;
  return (
    <div data-testid="portal-credit" data-store-credit={membershipId}>
      <h3>حساب نسیه</h3>
      <p>مانده بدهی: <strong data-testid="portal-outstanding">{rial(credit.outstanding)}</strong> ریال</p>
      {Number(credit.overdue) > 0 && <p role="status" data-testid="portal-overdue">سررسیدگذشته: {rial(credit.overdue)} ریال</p>}
      {credit.nextDueDate && <p>سررسید بعدی: {new Date(credit.nextDueDate).toLocaleDateString('fa-IR')}</p>}
      {Number(credit.advance) > 0 && <p>پیش‌دریافت: {rial(credit.advance)} ریال</p>}
      {credit.openCharges.length > 0 && (
        <table><caption>فاکتورهای باز</caption>
          <thead><tr><th>فاکتور</th><th>مانده</th><th>سررسید</th></tr></thead>
          <tbody>{credit.openCharges.map((c) => (
            <tr key={c.chargeId}><td dir="ltr">{c.invoiceNo}</td><td>{rial(c.open)}</td><td>{new Date(c.dueDate).toLocaleDateString('fa-IR')}</td></tr>
          ))}</tbody>
        </table>
      )}
    </div>
  );
}

function Store({ m, reload }: { m: Membership; reload: () => void }) {
  const [msg, setMsg] = useState('');
  async function toggle(c: Consent) {
    setMsg('');
    const r = await api(`/memberships/${m.membershipId}/consents`, 'PUT', {
      consents: [{ purpose: c.purpose, channel: c.channel, granted: !c.granted }], policyVersion: c.policyVersion ?? '1',
    });
    if (r.ok) { setMsg('ذخیره شد.'); reload(); } else setMsg('ذخیره نشد؛ دوباره تلاش کنید.');
  }
  async function leave() {
    if (!window.confirm(`عضویت در «${m.storeName}» لغو شود؟`)) return;
    const r = await api(`/memberships/${m.membershipId}`, 'DELETE');
    if (r.ok) reload(); else setMsg('لغو نشد؛ دوباره تلاش کنید.');
  }
  return (
    <section data-testid="portal-store" data-membership={m.membershipId} aria-label={m.storeName} style={{ background: '#fff', padding: 12, margin: '12px 0', borderRadius: 8 }}>
      <h2>{m.storeName}</h2>
      <p>عضو از {new Date(m.joinedAt).toLocaleDateString('fa-IR')}</p>
      <h3>اجازهٔ ارسال پیام</h3>
      {m.consents.length === 0 && <p>هنوز موردی ثبت نشده است.</p>}
      {m.consents.map((c) => (
        <div key={`${c.purpose}-${c.channel}`}>
          <label>
            <input type="checkbox" data-testid={`consent-${c.purpose}-${c.channel}`} checked={c.granted} disabled={c.purpose === 'Operational'} onChange={() => void toggle(c)} />
            {' '}{PURPOSES[c.purpose] ?? c.purpose} — {CHANNELS[c.channel] ?? c.channel}
          </label>
        </div>
      ))}
      {msg && <p role="status" data-testid="portal-msg">{msg}</p>}
      <CreditBox membershipId={m.membershipId} />
      <button data-testid="portal-leave" type="button" onClick={() => void leave()}>لغو عضویت</button>
    </section>
  );
}

function MyQr() {
  const [token, setToken] = useState('');
  const [error, setError] = useState('');
  async function show() {
    setError('');
    const r = await api('/me/qr', 'POST');
    if (r.ok) setToken(((await r.json()) as { token: string }).token); else setError('QR ساخته نشد؛ کمی بعد دوباره تلاش کنید.');
  }
  return (
    <section aria-labelledby="qr-h">
      <h2 id="qr-h">QR من</h2>
      <p>صندوق‌دار با اسکن این QR شما را می‌شناسد. هر QR فقط چند دقیقه معتبر است.</p>
      <button data-testid="portal-qr" type="button" onClick={() => void show()}>نمایش QR</button>
      {token && <div><QrImage text={token} size={200} label="QR شناسایی من" testId="portal-qr-image" /></div>}
      {error && <p role="alert">{error}</p>}
    </section>
  );
}

function Privacy() {
  const [deletion, setDeletion] = useState<{ executeAfter: string } | null>(null);
  const [msg, setMsg] = useState('');
  const load = useCallback(async () => {
    const r = await api('/account/deletion');
    setDeletion(r.ok ? await r.json() : null);
  }, []);
  useEffect(() => { void load(); }, [load]);

  async function download() {
    setMsg('');
    const r = await api('/data-export', 'POST');
    if (!r.ok) { setMsg('دریافت داده‌ها ممکن نشد؛ دوباره تلاش کنید.'); return; }
    const url = URL.createObjectURL(new Blob([await r.text()], { type: 'application/json' }));
    const a = document.createElement('a');
    a.href = url; a.download = 'my-data.json'; a.click();
    URL.revokeObjectURL(url);
    setMsg('فایل داده‌های شما دریافت شد.');
  }
  async function requestDeletion() {
    if (!window.confirm('حساب شما پس از ۳۰ روز حذف (ناشناس) می‌شود. ادامه می‌دهید؟')) return;
    setMsg('');
    const r = await api('/account/deletion', 'POST');
    if (r.ok) { await load(); return; }
    const p = (await r.json().catch(() => null)) as { code?: string } | null;
    setMsg(p?.code === 'outstanding-credit' ? 'تا وقتی به فروشگاهی بدهکار هستید، حساب حذف نمی‌شود؛ ابتدا تسویه کنید.' : 'درخواست ثبت نشد؛ دوباره تلاش کنید.');
  }
  async function cancel() {
    const r = await api('/account/deletion', 'DELETE');
    if (r.ok) await load(); else setMsg('لغو نشد؛ دوباره تلاش کنید.');
  }
  return (
    <section aria-labelledby="pv-h">
      <h2 id="pv-h">حریم خصوصی من</h2>
      <button data-testid="portal-export" type="button" onClick={() => void download()}>دریافت داده‌های من</button>
      {deletion ? (
        <div data-testid="portal-deletion-pending" role="status">
          <p>حذف حساب شما برای {new Date(deletion.executeAfter).toLocaleDateString('fa-IR')} ثبت شده است. تا آن روز می‌توانید لغو کنید.</p>
          <button data-testid="portal-deletion-cancel" type="button" onClick={() => void cancel()}>لغو حذف حساب</button>
        </div>
      ) : (
        <button data-testid="portal-deletion-request" type="button" onClick={() => void requestDeletion()}>درخواست حذف حساب</button>
      )}
      {msg && <p role="status" data-testid="portal-privacy-msg">{msg}</p>}
      <p>فاکتورهای فروشگاه‌ها طبق الزام نگهداری اسناد باقی می‌ماند، اما دیگر به هویت شما وصل نیست.</p>
    </section>
  );
}

export default function PortalPage() {
  const [state, setState] = useState<'loading' | 'out' | 'in'>('loading');
  const [me, setMe] = useState<{ publicCode: string; maskedPhone: string } | null>(null);
  const [stores, setStores] = useState<Membership[]>([]);
  const [receipts, setReceipts] = useState<Receipt[]>([]);

  const load = useCallback(async () => {
    const m = await api('/me');
    if (m.status === 401) { setState('out'); return; }
    if (m.ok) setMe(await m.json());
    const [s, r] = await Promise.all([api('/memberships'), api('/receipts')]);
    if (s.status === 401 || r.status === 401) { setState('out'); return; }
    if (s.ok) setStores(((await s.json()) as { items: Membership[] }).items);
    if (r.ok) setReceipts(((await r.json()) as { items: Receipt[] }).items);
    setState('in');
  }, []);
  useEffect(() => { void load(); }, [load]);

  async function logout() { await api('/auth/logout', 'POST'); setMe(null); setStores([]); setReceipts([]); setState('out'); }

  if (state === 'loading') return <p>در حال بارگذاری…</p>;
  if (state === 'out') return <Login onDone={() => void load()} />;
  return (
    <>
      <header>
        <h1>حساب من</h1>
        {me && <p>شمارهٔ ثبت‌شده: <span dir="ltr" data-testid="portal-phone-masked">{me.maskedPhone}</span> · کد من: <span dir="ltr" data-testid="portal-public-code">{me.publicCode}</span></p>}
        <button data-testid="portal-logout" type="button" onClick={() => void logout()}>خروج</button>
      </header>
      <MyQr />
      <h2>فروشگاه‌های من</h2>
      {stores.length === 0 && <p data-testid="portal-no-stores">هنوز عضو هیچ فروشگاهی نیستید. با اسکن QR فروشگاه عضو شوید.</p>}
      {stores.map((m) => <Store key={m.membershipId} m={m} reload={() => void load()} />)}
      <Privacy />
      <section aria-labelledby="rc-h">
        <h2 id="rc-h">فاکتورهای من</h2>
        {receipts.length === 0 ? <p data-testid="portal-no-receipts">فاکتوری برای نمایش نیست.</p> : (
          <table data-testid="portal-receipts">
            <thead><tr><th>فروشگاه</th><th>فاکتور</th><th>تاریخ</th><th>مبلغ</th></tr></thead>
            <tbody>{receipts.map((r) => (
              <tr key={r.saleId}>
                <td>{r.storeName}</td>
                <td><a data-testid="portal-receipt-link" href={`/receipts/${r.membershipId}/${r.saleId}`} dir="ltr">{r.invoiceNo}</a></td>
                <td>{new Date(r.finalizedAt).toLocaleDateString('fa-IR')}</td>
                <td>{rial(r.total)}</td>
              </tr>
            ))}</tbody>
          </table>
        )}
      </section>
    </>
  );
}
