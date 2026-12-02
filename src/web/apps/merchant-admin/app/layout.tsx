import type { ReactNode } from 'react';
import { cookies, headers } from 'next/headers';
import { cookieNames } from '@/lib/config';
import { Shell } from './shell';
import './globals.css';

export const metadata = { title: 'RetailCloud — مدیریت فروشگاه' };
export const dynamic = 'force-dynamic';

export default async function RootLayout({ children }: { children: ReactNode }) {
  await headers(); // dynamic rendering so Next applies the CSP nonce to its scripts
  const signedIn = !!(await cookies()).get(cookieNames().session)?.value;
  return (
    <html lang="fa" dir="rtl">
      <body>
        <Shell signedIn={signedIn}>{children}</Shell>
      </body>
    </html>
  );
}
