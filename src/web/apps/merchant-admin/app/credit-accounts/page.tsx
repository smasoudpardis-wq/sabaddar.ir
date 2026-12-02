'use client';
import { useEffect, useState } from 'react';
import { codeOf, csrf } from '@/lib/client';

type Account = {
  id: string; tenantCustomerId: string; maskedName: string; creditLimit: string; outstanding: string; available: string;
  paymentTermDays: number; blockOnOverdue: boolean; status: string; oldestOverdueDueDate: string | null; version: number;
};
type AgingRow = { creditAccountId: string; maskedName: string; bucket0to30: string; bucket31to60: string; bucket61to90: string; bucketOver90: string; total: string };
type Line = { date: string; type: string; reference: string; debit: string; credit: string; balance: string; dueDate: string | null; chargeId: string | null; openAmount: string | null };
type Found = { result: string; tenantCustomerId?: string; maskedName?: string };

const rial = (v: string) => Number(v).toLocaleString('fa-IR');
const LINE: Record<string, string> = { Charge: 'فروش نسیه', Collection: 'دریافت', CreditNote: 'برگشت', WriteOff: 'سوخت مطالبات', Adjustment: 'اصلاح' };
const STATUS: Record<string, string> = { Active: 'فعال', Suspended: 'مسدود', Closed: 'بسته' };
const ERRORS: Record<string, string> = {
  validation: 'اطلاعات واردشده معتبر نیست؛ شماره‌ها و سقف را بررسی کنید.',
  forbidden: 'ساخت و تغییر حساب اعتباری فقط با نقش حسابدار یا مالک است.',
  'not-a-member': 'این مشتری هنوز عضو فروشگاه شما نیست.',
  'credit-account-exists': 'این مشتری قبلاً حساب اعتباری دارد.',
  'credit-identity-used': 'برای این کد ملی یا شناسه قبلاً حساب اعتباری باز شده است.',
  'credit-account-has-balance': 'حسابی که مانده دارد بسته نمی‌شود.',
  'credit-account-closed': 'حساب بسته‌شده تغییر نمی‌کند.',
  'version-conflict': 'این حساب هم‌زمان تغییر کرده است؛ دوباره بارگذاری کنید.',
  'credit-not-configured': 'نسیه هنوز برای این محیط راه‌اندازی نشده است.',
  'approval-not-yet': 'هنوز مدیر دیگری این درخواست را تأیید نکرده است.',
  'no-open-shift': 'برای دریافت نقد ابتدا شیفت خود را باز کنید؛ پول در کشوی همان شیفت ثبت می‌شود.',
  'duplicate-reference': 'این شماره‌ی رسید کارتخوان امروز قبلاً ثبت شده است.',
  'shift-not-open': 'شیفت باز نیست.',
  'sod-violation': 'مدیری که این حساب را ساخته یا سقفش را داده نمی‌تواند سوخت مطالباتش را تأیید کند.',
  'nothing-owed': 'این فاکتورها قبلاً تسویه شده‌اند.',
  'balance-changed': 'مانده‌ی این فاکتورها عوض شده است؛ دوباره درخواست دهید.',
};

/**
 * US-121 / CRD-001 / BR-080 / BR-081: credit accounts. The accountant finds a member by the customer's public code, completes the identity
 * the law asks for (it is stored encrypted and only a masked name is ever shown) and sets the limit and term. A limit raised past the
 * store's threshold waits for another manager's approval and is then sent again, unchanged, with it.
 */
export default function CreditAccountsPage() {
  const [items, setItems] = useState<Account[] | null>(null);
  const [error, setError] = useState('');
  const [code, setCode] = useState('');
  const [found, setFound] = useState<Found | null>(null);
  const [form, setForm] = useState({ type: 'Individual', fullName: '', nationalId: '', economicCode: '', limit: '', term: '30' });
  const [pending, setPending] = useState<{ approvalId: string; key: string; body: string; value: string } | null>(null);
  const [edit, setEdit] = useState<Record<string, { limit: string; term: string }>>({});
  const [pay, setPay] = useState<Record<string, { amount: string; method: string; reference: string }>>({});
  const [aging, setAging] = useState<AgingRow[] | null>(null);
  const [statement, setStatement] = useState<{ id: string; lines: Line[] } | null>(null);
  const [writeOff, setWriteOff] = useState<{ chosen: string[]; reason: string; ask: { approvalId: string; key: string; body: string; total: string } | null; done: string | null }>({ chosen: [], reason: '', ask: null, done: null });
  const [received, setReceived] = useState<{ id: string; advance: string; invoices: number } | null>(null);
  const [raise, setRaise] = useState<{ id: string; approvalId: string; body: Record<string, unknown>; value: string } | null>(null);

  async function load() {
    const r = await fetch('/bff/credit-accounts?limit=200', { cache: 'no-store' });
    if (!r.ok) { setError(await codeOf(r)); setItems([]); return; }
    setItems((await r.json()).items);
  }
  async function loadAging() {
    const r = await fetch('/bff/receivables/aging?limit=200', { cache: 'no-store' });
    setAging(r.ok ? (await r.json()).items : null);   // accounting.read
  }
  useEffect(() => { void load(); void loadAging(); }, []);

  async function sendWriteOff(body: string, key: string, approvalId?: string) {
    setError('');
    const headers: Record<string, string> = { 'content-type': 'application/json', 'x-csrf-token': csrf(), 'idempotency-key': key };
    const r = await fetch('/bff/receivables/write-offs', { method: 'POST', headers, body: JSON.stringify({ ...JSON.parse(body), approvalId }) });
    const p = await r.clone().json().catch(() => null) as { code?: string; approvalRequestId?: string; amount?: string; context?: { value?: string } } | null;
    if (r.status === 201) {
      setWriteOff({ chosen: [], reason: '', ask: null, done: p?.amount ?? '0' });
      void load(); void loadAging();
      if (statement) { const a = items?.find((x) => x.id === statement.id); if (a) void openStatement(a); }
      return;
    }
    if (p?.code === 'approval-required' && p.approvalRequestId) {
      setWriteOff((w) => ({ ...w, ask: { approvalId: p.approvalRequestId!, key, body, total: p.context?.value ?? '0' }, done: null }));
      if (approvalId) setError('approval-not-yet');
      return;
    }
    setError(await codeOf(r));
  }

  function requestWriteOff(e: React.FormEvent) {
    e.preventDefault();
    if (writeOff.chosen.length === 0) return;
    void sendWriteOff(JSON.stringify({ chargeIds: writeOff.chosen, reason: writeOff.reason.trim() }), crypto.randomUUID().replace(/-/g, ''));
  }

  async function openStatement(a: Account) {
    setError('');
    setWriteOff((w) => ({ ...w, chosen: [], ask: null }));
    const r = await fetch(`/bff/credit-accounts/${a.id}/statement`, { cache: 'no-store' });
    if (!r.ok) return setError(await codeOf(r));
    setStatement({ id: a.id, lines: (await r.json()).items });
  }

  async function find(e: React.FormEvent) {
    e.preventDefault();
    setError(''); setFound(null);
    const r = await fetch('/bff/customers/identify', {
      method: 'POST', headers: { 'content-type': 'application/json', 'x-csrf-token': csrf() }, body: JSON.stringify({ publicCode: code.trim() }),
    });
    if (!r.ok) return setError(await codeOf(r));
    setFound(await r.json());
  }

  async function send(body: string, key: string, approvalId?: string) {
    setError('');
    const headers: Record<string, string> = { 'content-type': 'application/json', 'x-csrf-token': csrf(), 'idempotency-key': key };
    if (approvalId) headers['x-approval-id'] = approvalId;
    const r = await fetch('/bff/credit-accounts', { method: 'POST', headers, body });
    if (r.status === 201) {
      setPending(null); setFound(null); setCode('');
      setForm({ type: 'Individual', fullName: '', nationalId: '', economicCode: '', limit: '', term: '30' });
      void load();
      return;
    }
    const p = await r.clone().json().catch(() => null) as { code?: string; approvalRequestId?: string; context?: { value?: string } } | null;
    if (p?.code === 'approval-required' && p.approvalRequestId) {
      setPending({ approvalId: p.approvalRequestId, key, body, value: p.context?.value ?? '' });
      if (approvalId) setError('approval-not-yet');
      return;
    }
    setError(await codeOf(r));
  }

  function create(e: React.FormEvent) {
    e.preventDefault();
    if (!found?.tenantCustomerId) return;
    const legal = form.type === 'Legal';
    const body = JSON.stringify({
      tenantCustomerId: found.tenantCustomerId, creditLimit: form.limit.replace(/\D/g, ''), paymentTermDays: Number(form.term),
      creditIdentity: { type: form.type, fullName: form.fullName, nationalId: form.nationalId, ...(legal ? { economicCode: form.economicCode } : {}) },
    });
    void send(body, crypto.randomUUID().replace(/-/g, ''));
  }

  async function change(a: Account, patch: Record<string, unknown>, approvalId?: string) {
    setError('');
    const body = { expectedVersion: a.version, ...patch };
    const headers: Record<string, string> = { 'content-type': 'application/json', 'x-csrf-token': csrf() };
    if (approvalId) headers['x-approval-id'] = approvalId;
    const r = await fetch(`/bff/credit-accounts/${a.id}`, { method: 'PATCH', headers, body: JSON.stringify(body) });
    if (r.ok) { setRaise(null); setEdit((d) => ({ ...d, [a.id]: { limit: '', term: '' } })); void load(); return; }
    const p = await r.clone().json().catch(() => null) as { code?: string; approvalRequestId?: string; context?: { value?: string } } | null;
    if (p?.code === 'approval-required' && p.approvalRequestId) {
      setRaise({ id: a.id, approvalId: p.approvalRequestId, body, value: p.context?.value ?? '' });
      if (approvalId) setError('approval-not-yet');
      return;
    }
    setError(await codeOf(r));
  }

  async function collect(a: Account) {
    setError(''); setReceived(null);
    const p = pay[a.id] ?? { amount: '', method: 'Cash', reference: '' };
    const body = { creditAccountId: a.id, amount: p.amount.replace(/\D/g, ''), method: p.method, ...(p.method === 'ExternalCardTerminal' ? { referenceNo: p.reference.trim() } : {}) };
    const r = await fetch('/bff/receivables/collections', {
      method: 'POST', headers: { 'content-type': 'application/json', 'x-csrf-token': csrf(), 'idempotency-key': crypto.randomUUID().replace(/-/g, '') }, body: JSON.stringify(body),
    });
    if (r.status !== 201) return setError(await codeOf(r));
    const c = await r.json() as { id: string; advanceCreated: string; allocations: unknown[] };
    setReceived({ id: c.id, advance: c.advanceCreated, invoices: c.allocations.length });
    setPay((d) => ({ ...d, [a.id]: { amount: '', method: p.method, reference: '' } }));
    void load(); void loadAging();
  }

  if (!items) return <p>در حال بارگذاری…</p>;
  return (
    <section>
      <h1>حساب‌های اعتباری (نسیه)</h1>
      <p>فروش نسیه فقط به مشتری عضو فروشگاه با حساب اعتباری فعال ممکن است. کد ملی یا شناسه‌ی ملی رمزنگاری ذخیره می‌شود و هرگز نمایش داده نمی‌شود؛ فقط حرف اول نام دیده می‌شود.</p>
      {error && <p role="alert" data-testid="credit-error">{ERRORS[error] ?? error}</p>}

      <h2>حساب جدید</h2>
      <form onSubmit={find}>
        <label>کد عمومی مشتری (CU-…) <input data-testid="credit-code" value={code} onChange={(e) => setCode(e.target.value)} dir="ltr" required /></label>{' '}
        <button type="submit" style={{ minHeight: 44 }} data-testid="credit-find">پیدا کردن عضو</button>
      </form>
      {found?.result === 'not_member' && <p data-testid="credit-not-member">این مشتری عضو فروشگاه شما نیست؛ ابتدا باید عضو شود.</p>}
      {found?.result === 'not_found' && <p role="alert" data-testid="credit-not-found">مشتری‌ای با این کد پیدا نشد.</p>}
      {found?.tenantCustomerId && (
        <form onSubmit={create} data-testid="credit-form">
          <p>عضو پیدا شد: <strong data-testid="credit-found">{found.maskedName}</strong></p>
          <label>نوع <select data-testid="credit-type" value={form.type} onChange={(e) => setForm({ ...form, type: e.target.value })}>
            <option value="Individual">شخص حقیقی</option><option value="Legal">شخص حقوقی</option></select></label>{' '}
          <label>{form.type === 'Legal' ? 'نام شرکت' : 'نام و نام خانوادگی'} <input data-testid="credit-name" value={form.fullName} onChange={(e) => setForm({ ...form, fullName: e.target.value })} required /></label>{' '}
          <label>{form.type === 'Legal' ? 'شناسه ملی (۱۱ رقم)' : 'کد ملی (۱۰ رقم)'} <input data-testid="credit-national" value={form.nationalId} onChange={(e) => setForm({ ...form, nationalId: e.target.value })} dir="ltr" inputMode="numeric" required /></label>{' '}
          {form.type === 'Legal' && <label>کد اقتصادی <input data-testid="credit-economic" value={form.economicCode} onChange={(e) => setForm({ ...form, economicCode: e.target.value })} dir="ltr" inputMode="numeric" required /></label>}{' '}
          <label>سقف اعتبار (ریال) <input data-testid="credit-limit" value={form.limit} onChange={(e) => setForm({ ...form, limit: e.target.value })} dir="ltr" inputMode="numeric" required /></label>{' '}
          <label>مهلت پرداخت (روز) <input data-testid="credit-term" value={form.term} onChange={(e) => setForm({ ...form, term: e.target.value })} dir="ltr" inputMode="numeric" required /></label>{' '}
          <button type="submit" style={{ minHeight: 44 }} data-testid="credit-create">ساخت حساب</button>
        </form>
      )}
      {pending && (
        <p role="status" data-testid="credit-pending">
          سقف بالاتر از حد مجاز است (افزایش {rial(pending.value)} ریال) و تأیید مدیر دیگری لازم دارد (<a href="/approvals">تأییدها</a>).{' '}
          <button type="button" style={{ minHeight: 44 }} data-testid="credit-retry" onClick={() => void send(pending.body, pending.key, pending.approvalId)}>تأیید شد؛ ارسال دوباره</button>
        </p>
      )}

      {received && <p role="status" data-testid="credit-received">دریافت ثبت شد؛ {received.invoices.toLocaleString('fa-IR')} فاکتور تسویه یا کم شد{Number(received.advance) > 0 ? ` و ${rial(received.advance)} ریال پیش‌دریافت مشتری شد` : ''}.</p>}
      <h2>حساب‌ها</h2>
      {items.length === 0 ? <p data-testid="credit-empty">هنوز حسابی ساخته نشده است.</p> : (
        <table data-testid="credit-accounts">
          <thead><tr><th>مشتری</th><th>سقف</th><th>مانده</th><th>قابل استفاده</th><th>مهلت (روز)</th><th>وضعیت</th><th>دریافت</th><th>تغییر</th></tr></thead>
          <tbody>
            {items.map((a) => (
              <tr key={a.id} data-testid={`credit-${a.id}`}>
                <td>{a.maskedName}</td><td>{rial(a.creditLimit)}</td><td>{rial(a.outstanding)}</td><td>{rial(a.available)}</td>
                <td>{a.paymentTermDays.toLocaleString('fa-IR')}</td>
                <td>{STATUS[a.status] ?? a.status}{a.oldestOverdueDueDate ? ` · سررسید گذشته از ${new Date(a.oldestOverdueDueDate).toLocaleDateString('fa-IR')}` : ''}</td>
                <td>
                  <button type="button" style={{ minHeight: 44 }} data-testid={`credit-statement-${a.id}`} onClick={() => void openStatement(a)}>صورت‌حساب</button>{' '}
                  {a.status !== 'Closed' && (
                    <>
                      <input aria-label="مبلغ دریافتی" data-testid={`credit-payamount-${a.id}`} dir="ltr" inputMode="numeric" value={pay[a.id]?.amount ?? ''}
                        onChange={(e) => setPay({ ...pay, [a.id]: { amount: e.target.value, method: pay[a.id]?.method ?? 'Cash', reference: pay[a.id]?.reference ?? '' } })} />{' '}
                      <select aria-label="روش دریافت" value={pay[a.id]?.method ?? 'Cash'}
                        onChange={(e) => setPay({ ...pay, [a.id]: { amount: pay[a.id]?.amount ?? '', method: e.target.value, reference: pay[a.id]?.reference ?? '' } })}>
                        <option value="Cash">نقد</option><option value="ExternalCardTerminal">کارتخوان</option></select>{' '}
                      {(pay[a.id]?.method ?? 'Cash') === 'ExternalCardTerminal' && (
                        <input aria-label="شماره‌ی رسید کارتخوان" dir="ltr" value={pay[a.id]?.reference ?? ''}
                          onChange={(e) => setPay({ ...pay, [a.id]: { amount: pay[a.id]?.amount ?? '', method: 'ExternalCardTerminal', reference: e.target.value } })} />
                      )}{' '}
                      <button type="button" style={{ minHeight: 44 }} data-testid={`credit-collect-${a.id}`} disabled={!pay[a.id]?.amount} onClick={() => void collect(a)}>ثبت دریافت</button>
                    </>
                  )}
                </td>
                <td>
                  {a.status !== 'Closed' && (
                    <>
                      <input aria-label="سقف جدید" data-testid={`credit-newlimit-${a.id}`} dir="ltr" inputMode="numeric" value={edit[a.id]?.limit ?? ''}
                        onChange={(e) => setEdit({ ...edit, [a.id]: { limit: e.target.value, term: edit[a.id]?.term ?? '' } })} />{' '}
                      <button type="button" style={{ minHeight: 44 }} data-testid={`credit-setlimit-${a.id}`} disabled={!edit[a.id]?.limit}
                        onClick={() => void change(a, { creditLimit: (edit[a.id]?.limit ?? '').replace(/\D/g, '') })}>تغییر سقف</button>{' '}
                      {a.status === 'Active'
                        ? <button type="button" style={{ minHeight: 44 }} data-testid={`credit-suspend-${a.id}`} onClick={() => void change(a, { status: 'Suspended', reason: 'مسدودسازی دستی' })}>مسدود کردن</button>
                        : <button type="button" style={{ minHeight: 44 }} data-testid={`credit-activate-${a.id}`} onClick={() => void change(a, { status: 'Active' })}>رفع مسدودی</button>}{' '}
                      <button type="button" style={{ minHeight: 44 }} data-testid={`credit-close-${a.id}`} onClick={() => void change(a, { status: 'Closed' })}>بستن حساب</button>
                    </>
                  )}
                  {raise?.id === a.id && (
                    <p role="status" data-testid="credit-raise-pending">
                      افزایش {rial(raise.value)} ریال تأیید مدیر دیگری می‌خواهد (<a href="/approvals">تأییدها</a>).{' '}
                      <button type="button" style={{ minHeight: 44 }} data-testid="credit-raise-retry"
                        onClick={() => { const { expectedVersion: _v, ...rest } = raise.body; void change(a, rest, raise.approvalId); }}>تأیید شد؛ ارسال دوباره</button>
                    </p>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {statement && (
        <>
          <h2>صورت‌حساب (۳۰ روز اخیر)</h2>
          {statement.lines.length === 0 ? <p data-testid="statement-empty">حرکتی در این بازه نیست.</p> : (
            <table data-testid="statement">
              <thead><tr><th>سوخت</th><th>تاریخ</th><th>شرح</th><th>مرجع</th><th>بدهکار</th><th>بستانکار</th><th>مانده</th><th>سررسید</th><th>باز</th></tr></thead>
              <tbody>
                {statement.lines.map((l, i) => (
                  <tr key={i}>
                    <td>{l.chargeId && l.openAmount && l.openAmount !== '0' ? (
                      <input type="checkbox" aria-label="انتخاب برای سوخت" data-testid={`wo-pick-${l.chargeId}`} checked={writeOff.chosen.includes(l.chargeId)}
                        onChange={(e) => setWriteOff((w) => ({ ...w, chosen: e.target.checked ? [...w.chosen, l.chargeId!] : w.chosen.filter((x) => x !== l.chargeId) }))} />
                    ) : null}</td>
                    <td>{new Date(l.date).toLocaleDateString('fa-IR')}</td><td>{LINE[l.type] ?? l.type}</td><td>{l.reference}</td>
                    <td>{rial(l.debit)}</td><td>{rial(l.credit)}</td><td>{rial(l.balance)}</td><td>{l.dueDate ? new Date(l.dueDate).toLocaleDateString('fa-IR') : ''}</td>
                    <td>{l.openAmount ? rial(l.openAmount) : ''}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
          {statement.lines.some((l) => l.chargeId && l.openAmount && l.openAmount !== '0') && (
            <form onSubmit={requestWriteOff} data-testid="wo-form">
              <h3>سوخت مطالبات</h3>
              <p>فاکتورهای انتخاب‌شده با تأیید مدیر دیگری (که حساب را نساخته و سقف نداده باشد) از بدهی مشتری حذف و هزینه‌ی مطالبات مشکوک‌الوصول می‌شود.</p>
              <label>دلیل <input required minLength={3} maxLength={500} value={writeOff.reason} onChange={(e) => setWriteOff({ ...writeOff, reason: e.target.value })} data-testid="wo-reason" /></label>{' '}
              <button type="submit" style={{ minHeight: 44 }} disabled={writeOff.chosen.length === 0} data-testid="wo-submit">درخواست سوخت ({writeOff.chosen.length.toLocaleString('fa-IR')} فاکتور)</button>
            </form>
          )}
          {writeOff.ask && (
            <p role="status" data-testid="wo-pending">
              سوخت {rial(writeOff.ask.total)} ریال تأیید مدیر دیگری می‌خواهد (<a href="/approvals">تأییدها</a>).{' '}
              <button type="button" style={{ minHeight: 44 }} data-testid="wo-retry" onClick={() => void sendWriteOff(writeOff.ask!.body, writeOff.ask!.key, writeOff.ask!.approvalId)}>تأیید شد؛ ثبت سوخت</button>
            </p>
          )}
          {writeOff.done && <p role="status" data-testid="wo-done">سوخت {rial(writeOff.done)} ریال ثبت شد.</p>}
        </>
      )}
      {aging && (
        <>
          <h2>سنی مطالبات</h2>
          <p>بر اساس روزهای گذشته از سررسید؛ فاکتور هنوز سررسیدنشده در ستون اول است.</p>
          {aging.length === 0 ? <p data-testid="aging-empty">مطالبه‌ای باز نیست.</p> : (
            <table data-testid="aging">
              <thead><tr><th>مشتری</th><th>۰ تا ۳۰</th><th>۳۱ تا ۶۰</th><th>۶۱ تا ۹۰</th><th>بیش از ۹۰</th><th>جمع</th></tr></thead>
              <tbody>
                {aging.map((r) => (
                  <tr key={r.creditAccountId} data-testid={`aging-${r.creditAccountId}`}>
                    <td>{r.maskedName}</td><td>{rial(r.bucket0to30)}</td><td>{rial(r.bucket31to60)}</td><td>{rial(r.bucket61to90)}</td><td>{rial(r.bucketOver90)}</td><td>{rial(r.total)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        </>
      )}
    </section>
  );
}
