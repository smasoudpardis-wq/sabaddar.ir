'use client';
import { useEffect, useState } from 'react';
import { codeOf, putJson } from '@/lib/client';

type Policy = { autoBlockDays: number | null; remindBeforeDays: number | null; remindAfterDays: number | null };
const ERRORS: Record<string, string> = {
  validation: 'مقدارها باید در بازه‌ی مجاز باشند: مسدودی ۱ تا ۳۶۵ روز، یادآوری پیش از سررسید ۱ تا ۳۰ و پس از سررسید ۱ تا ۹۰ روز.',
  forbidden: 'تنظیم نسیه فقط با نقش حسابدار یا مالک است.',
};
const num = (v: string) => (v.trim() === '' ? null : Number(v.replace(/\D/g, '')));

/**
 * US-125 / CRD-007 / CRD-008: when to remind customers about an invoice and when to suspend an account that is too late. Both are off until
 * the store sets days. Reminders go only to a member who allows operational messages; a suspended account is lifted again from the credit page.
 */
export default function CreditPolicyPage() {
  const [form, setForm] = useState({ block: '', before: '', after: '' });
  const [loaded, setLoaded] = useState(false);
  const [saved, setSaved] = useState(false);
  const [error, setError] = useState('');

  useEffect(() => {
    void (async () => {
      const r = await fetch('/bff/credit-policy', { cache: 'no-store' });
      if (!r.ok) { setError(await codeOf(r)); setLoaded(true); return; }
      const p: Policy = await r.json();
      setForm({ block: p.autoBlockDays?.toString() ?? '', before: p.remindBeforeDays?.toString() ?? '', after: p.remindAfterDays?.toString() ?? '' });
      setLoaded(true);
    })();
  }, []);

  async function save(e: React.FormEvent) {
    e.preventDefault();
    setError(''); setSaved(false);
    const r = await putJson('/bff/credit-policy', { autoBlockDays: num(form.block), remindBeforeDays: num(form.before), remindAfterDays: num(form.after) });
    if (!r.ok) return setError(await codeOf(r));
    setSaved(true);
  }

  if (!loaded) return <p>در حال بارگذاری…</p>;
  return (
    <section>
      <h1>یادآوری سررسید و مسدودی خودکار نسیه</h1>
      <p>هر دو تا وقتی روز تعیین نکنید خاموش‌اند. یادآوری فقط پیامک عملیاتی است و فقط برای مشتری‌ای فرستاده می‌شود که اجازه‌ی پیام عملیاتی داده؛ برای هر فاکتور و هر نوع یک بار.</p>
      {error && <p role="alert" data-testid="policy-error">{ERRORS[error] ?? error}</p>}
      <form onSubmit={save}>
        <p><label>یادآوری چند روز پیش از سررسید (۱ تا ۳۰؛ خالی = خاموش) <input data-testid="policy-before" dir="ltr" inputMode="numeric" value={form.before} onChange={(e) => setForm({ ...form, before: e.target.value })} /></label></p>
        <p><label>یادآوری چند روز پس از سررسید (۱ تا ۹۰؛ خالی = خاموش) <input data-testid="policy-after" dir="ltr" inputMode="numeric" value={form.after} onChange={(e) => setForm({ ...form, after: e.target.value })} /></label></p>
        <p><label>مسدودسازی خودکار حساب وقتی فاکتوری چند روز از سررسیدش گذشت (۱ تا ۳۶۵؛ خالی = خاموش) <input data-testid="policy-block" dir="ltr" inputMode="numeric" value={form.block} onChange={(e) => setForm({ ...form, block: e.target.value })} /></label></p>
        <button type="submit" style={{ minHeight: 44 }} data-testid="policy-save">ذخیره</button>
      </form>
      {saved && <p role="status" data-testid="policy-saved">ذخیره شد. از شب بعد اعمال می‌شود. حساب مسدودشده را مدیر از صفحه‌ی حساب‌های اعتباری باز می‌کند و همان فاکتور قدیمی دوباره مسدودش نمی‌کند.</p>}
    </section>
  );
}
