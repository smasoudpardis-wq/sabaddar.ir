'use client';
// US-092 / US-142: draws a QR picture of a link in the browser (the library runs on the device; the link goes nowhere else).
import { useEffect, useState } from 'react';
import QRCode from 'qrcode';

export function QrImage({ text, size = 140, label, testId = 'qr-image' }: { text: string; size?: number; label: string; testId?: string }) {
  const [src, setSrc] = useState('');
  useEffect(() => {
    let alive = true;
    void QRCode.toDataURL(text, { errorCorrectionLevel: 'M', margin: 1, width: size }).then((url) => { if (alive) setSrc(url); }, () => { if (alive) setSrc(''); });
    return () => { alive = false; };
  }, [text, size]);
  // eslint-disable-next-line @next/next/no-img-element
  return src ? <img data-testid={testId} src={src} width={size} height={size} alt={label} style={{ imageRendering: 'pixelated' }} /> : null;
}
