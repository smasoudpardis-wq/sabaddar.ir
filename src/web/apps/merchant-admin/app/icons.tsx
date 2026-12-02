// A small stroke icon set (24×24, currentColor). Icons are decorative: the label next to them carries the meaning (aria-hidden).
const P: Record<string, string> = {
  home: 'M3 11l9-8 9 8M5 10v10h5v-6h4v6h5V10',
  pos: 'M4 3h16v6H4zM6 12h12v9H6zM9 15h2M13 15h2M9 18h2M13 18h2',
  tag: 'M3 12V4h8l10 10-8 8L3 12zM7.5 8.5h.01',
  file: 'M6 2h8l4 4v16H6zM14 2v4h4M9 12h6M9 16h6',
  card: 'M2 6h20v12H2zM2 10h20M6 15h4',
  box: 'M3 7l9-4 9 4v10l-9 4-9-4zM3 7l9 4 9-4M12 11v10',
  scale: 'M12 3v18M5 21h14M5 8l-3 7a4 4 0 0 0 6 0L5 8zm14 0l-3 7a4 4 0 0 0 6 0l-3-7zM5 8h14',
  inbox: 'M3 13l3-9h12l3 9v7H3zM3 13h5l1 3h6l1-3h5',
  swap: 'M7 4L3 8l4 4M3 8h14M17 12l4 4-4 4M21 16H7',
  edit: 'M4 20h4l11-11-4-4L4 16zM13 7l4 4',
  check: 'M4 12l5 5L20 6',
  truck: 'M2 6h11v10H2zM13 9h5l3 3v4h-8zM6 19a2 2 0 1 0 0-.01M17 19a2 2 0 1 0 0-.01',
  alert: 'M12 3l10 18H2zM12 10v5M12 18h.01',
  users: 'M9 11a3.5 3.5 0 1 0 0-7 3.5 3.5 0 0 0 0 7zM2 21v-1a6 6 0 0 1 12 0v1M16 4.5a3.5 3.5 0 0 1 0 6.5M18 14a6 6 0 0 1 4 6v1',
  bell: 'M6 16V11a6 6 0 0 1 12 0v5l2 2H4zM10 21h4',
  qr: 'M3 3h7v7H3zM14 3h7v7h-7zM3 14h7v7H3zM14 14h3v3h-3zM20 14v3M14 20h3M20 20h1',
  chat: 'M4 4h16v12H9l-5 4z',
  book: 'M5 3h12a2 2 0 0 1 2 2v16H7a2 2 0 0 1-2-2zM5 19a2 2 0 0 1 2-2h12',
  chart: 'M4 20V4M4 20h16M8 16v-5M13 16V8M18 16v-3',
  bars: 'M5 20V10M12 20V4M19 20v-7',
  user: 'M12 12a4 4 0 1 0 0-8 4 4 0 0 0 0 8zM4 21a8 8 0 0 1 16 0',
  store: 'M3 9l2-5h14l2 5M3 9v11h18V9M3 9a3 3 0 0 0 6 0 3 3 0 0 0 6 0 3 3 0 0 0 6 0M10 20v-6h4v6',
  device: 'M7 2h10v20H7zM11 18h2',
  shield: 'M12 2l8 3v6c0 5-3.5 8.5-8 11-4.5-2.5-8-6-8-11V5zM9 12l2 2 4-4',
  list: 'M8 6h13M8 12h13M8 18h13M3 6h.01M3 12h.01M3 18h.01',
  lock: 'M6 11h12v10H6zM8 11V7a4 4 0 0 1 8 0v4',
  help: 'M12 22a10 10 0 1 0 0-20 10 10 0 0 0 0 20zM9.5 9a2.5 2.5 0 1 1 3.5 2.3c-.7.4-1 .9-1 1.7M12 17h.01',
  plug: 'M9 2v6M15 2v6M6 8h12v4a6 6 0 0 1-12 0zM12 18v4',
  clock: 'M12 22a10 10 0 1 0 0-20 10 10 0 0 0 0 20zM12 6v6l4 2',
  download: 'M12 3v12M7 10l5 5 5-5M4 21h16',
  menu: 'M3 6h18M3 12h18M3 18h18',
  close: 'M6 6l12 12M18 6L6 18',
  logout: 'M9 3H4v18h5M16 8l5 4-5 4M21 12H9',
};

export function Icon({ name, size = 20 }: { name: string; size?: number }) {
  return (
    <svg width={size} height={size} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true" focusable="false">
      <path d={P[name] ?? P.list} />
    </svg>
  );
}
