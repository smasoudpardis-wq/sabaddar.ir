'use client';
// The panel's frame: top bar, grouped sidebar menu and content area. It is shown only to a signed-in user on the panel's own pages; public
// pages (the invoice link, printable receipts, invitations, sign-in) and the register screen keep a bare or compact frame.
import { ReactNode, useEffect, useState } from 'react';
import { usePathname } from 'next/navigation';
import { NAV } from '@/lib/nav';
import { Icon } from './icons';

type Me = { displayName: string; memberships: { tenantId: string; tenantName: string }[]; activeTenantId: string | null; locked?: boolean };

const BARE = ['/r/', '/receipt', '/invite', '/auth'];
const csrf = () => document.cookie.split('; ').find((c) => c.startsWith('rc_csrf=') || c.startsWith('__Host-rc_csrf='))?.split('=')[1] ?? '';

export function Shell({ signedIn, children }: { signedIn: boolean; children: ReactNode }) {
  const path = usePathname() ?? '/';
  const [me, setMe] = useState<Me | null>(null);
  const [open, setOpen] = useState(false);
  const bare = !signedIn || BARE.some((p) => path === p.replace(/\/$/, '') || path.startsWith(p));
  const compact = path === '/pos' || path.startsWith('/pos/');   // the register keeps the screen for the sale; the menu is one tap away

  useEffect(() => {
    if (bare) return;
    void (async () => {
      const r = await fetch('/bff/me', { cache: 'no-store' });
      setMe(r.ok ? ((await r.json()) as Me) : null);
    })();
  }, [bare, path]);
  useEffect(() => setOpen(false), [path]);

  if (bare || (me?.locked ?? false)) {
    return (
      <>
        <a className="skip-link" href="#main">رفتن به محتوای صفحه</a>
        <main id="main" tabIndex={-1} className="bare">{children}</main>
      </>
    );
  }

  const store = me?.memberships.find((m) => m.tenantId === me.activeTenantId)?.tenantName;
  const showMenu = me !== null;

  async function logout() {
    await fetch('/auth/logout', { method: 'POST', headers: { 'x-csrf-token': csrf() } });
    window.location.assign('/');
  }

  return (
    <div className={`shell${compact ? ' compact' : ''}${open ? ' menu-open' : ''}`}>
      <a className="skip-link" href="#main">رفتن به محتوای صفحه</a>
      <header className="topbar">
        {showMenu && (
          <button type="button" className="icon-btn menu-btn" aria-label="منو" aria-expanded={open} aria-controls="sidebar" onClick={() => setOpen(!open)}>
            <Icon name={open ? 'close' : 'menu'} size={22} />
          </button>
        )}
        <a className="brand" href="/"><span className="brand-mark" aria-hidden="true">R</span><span>RetailCloud</span></a>
        {store && <span className="topbar-store" data-testid="shell-store">{store}</span>}
        <span className="grow" />
        {me && <span className="topbar-user">{me.displayName}</span>}
        {me && (
          <button type="button" className="icon-btn" aria-label="خروج از حساب" data-testid="shell-logout" onClick={() => void logout()}>
            <Icon name="logout" size={20} />
          </button>
        )}
      </header>
      {showMenu && (
        <>
          <nav id="sidebar" className="sidebar" aria-label="منوی اصلی">
            <a className={`nav-link${path === '/' ? ' active' : ''}`} href="/" aria-current={path === '/' ? 'page' : undefined}>
              <Icon name="home" /><span>داشبورد</span>
            </a>
            {NAV.map((g, i) => (
              <div className="nav-group" key={g.title}>
                <p className="nav-title" id={`ng${i}`}>{g.title}</p>
                <ul aria-labelledby={`ng${i}`}>
                  {g.items.map((it) => {
                    const here = path === it.href || path.startsWith(it.href + '/');
                    return (
                      <li key={it.href}>
                        <a className={`nav-link${here ? ' active' : ''}`} href={it.href} aria-current={here ? 'page' : undefined}>
                          <Icon name={it.icon} /><span>{it.label}</span>
                        </a>
                      </li>
                    );
                  })}
                </ul>
              </div>
            ))}
          </nav>
          <button type="button" className="scrim" aria-label="بستن منو" tabIndex={-1} onClick={() => setOpen(false)} />
        </>
      )}
      <main id="main" tabIndex={-1} className="content">{children}</main>
    </div>
  );
}
