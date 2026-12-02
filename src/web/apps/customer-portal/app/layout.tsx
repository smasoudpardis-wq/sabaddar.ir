import type { ReactNode } from 'react';
import { headers } from 'next/headers';
import './globals.css';

export const metadata = { title: 'RetailCloud — حساب من' };
export const dynamic = 'force-dynamic';

export default async function RootLayout({ children }: { children: ReactNode }) {
  await headers(); // dynamic rendering so Next applies the CSP nonce to its scripts
  return (
    <html lang="fa" dir="rtl">
      <body>
        <a className="skip-link" href="#main">رفتن به محتوای صفحه</a>
        <header className="portal-top">
          <a className="brand" href="/"><span className="brand-mark" aria-hidden="true">R</span><span>RetailCloud</span></a>
          <span className="topbar-user">حساب مشتری</span>
        </header>
        <main id="main" tabIndex={-1} className="portal">{children}</main>
      </body>
    </html>
  );
}
