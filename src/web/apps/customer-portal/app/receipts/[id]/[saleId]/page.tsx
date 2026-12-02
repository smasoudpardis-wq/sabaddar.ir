'use client';
import { use, useEffect, useState } from 'react';
import { ReceiptData, ReceiptView } from '../../../receipt-view';

/** US-145 / CUS-010: one of the customer's own invoices, as the store issued it. */
export default function MyReceiptPage({ params }: { params: Promise<{ id: string; saleId: string }> }) {
  const { id, saleId } = use(params);
  const [receipt, setReceipt] = useState<ReceiptData | null>(null);
  const [missing, setMissing] = useState(false);
  useEffect(() => {
    void (async () => {
      const r = await fetch(`/bff/memberships/${id}/receipts/${saleId}`, { cache: 'no-store' });
      if (r.ok) setReceipt(await r.json()); else setMissing(true);
    })();
  }, [id, saleId]);
  return (
    <>
      <p><a href="/">← بازگشت به حساب من</a></p>
      {missing ? <p role="alert" data-testid="portal-receipt-missing">این فاکتور پیدا نشد یا برای شما نیست.</p>
        : !receipt ? <p>در حال بارگذاری…</p> : <ReceiptView r={receipt} wide />}
    </>
  );
}
