// The panel's menu: one list drives the sidebar and the dashboard tiles (US-185: names, order and grouping are the same everywhere).
export type NavItem = { href: string; label: string; icon: string; desc: string; testid: string };
export type NavGroup = { title: string; items: NavItem[] };

export const NAV: NavGroup[] = [
  {
    title: 'فروش',
    items: [
      { href: '/pos', label: 'صندوق فروش', icon: 'pos', desc: 'ثبت فروش، پرداخت و چاپ رسید', testid: 'pos-link' },
      { href: '/discounts', label: 'تخفیف‌ها', icon: 'tag', desc: 'قواعد تخفیف و سقف تخفیف دستی', testid: 'discounts-link' },
      { href: '/receipt-template', label: 'قالب فاکتور', icon: 'file', desc: 'متن و ظاهر رسید فروش', testid: 'receipt-template-link' },
      { href: '/card-settlements', label: 'تسویه کارتخوان', icon: 'card', desc: 'مطابقت پرداخت‌های کارتی با بانک', testid: 'card-settlements-link' },
    ],
  },
  {
    title: 'کالا و انبار',
    items: [
      { href: '/products', label: 'کالاها', icon: 'box', desc: 'فهرست کالا، قیمت و بارکد', testid: 'products-link' },
      { href: '/weighted-barcodes', label: 'بارکد وزنی', icon: 'scale', desc: 'برچسب ترازو و کالاهای وزنی', testid: 'weighted-link' },
      { href: '/receipts', label: 'رسید خرید', icon: 'inbox', desc: 'ورود کالا از تأمین‌کننده', testid: 'receipts-link' },
      { href: '/settlements', label: 'پرداخت و برگشت از خرید', icon: 'swap', desc: 'تسویه با تأمین‌کننده و مرجوعی', testid: 'settlements-link' },
      { href: '/adjustments', label: 'تعدیل موجودی', icon: 'edit', desc: 'اصلاح موجودی با ثبت علت', testid: 'adjustments-link' },
      { href: '/counts', label: 'انبارگردانی', icon: 'check', desc: 'شمارش و تطبیق موجودی', testid: 'counts-link' },
      { href: '/transfers', label: 'انتقال بین انبارها', icon: 'truck', desc: 'انتقال کالا میان شعبه‌ها', testid: 'transfers-link' },
      { href: '/low-stock', label: 'موجودی کم', icon: 'alert', desc: 'کالاهای رو به اتمام', testid: 'low-stock-link' },
    ],
  },
  {
    title: 'مشتریان و نسیه',
    items: [
      { href: '/credit-accounts', label: 'حساب‌های اعتباری', icon: 'users', desc: 'نسیه، دریافت از مشتری و تراز', testid: 'credit-accounts-link' },
      { href: '/credit-policy', label: 'یادآوری و مسدودی نسیه', icon: 'bell', desc: 'یادآوری سررسید و مسدودی خودکار', testid: 'credit-policy-link' },
      { href: '/store-qr', label: 'QR پیشخوان', icon: 'qr', desc: 'عضویت مشتری با اسکن QR', testid: 'store-qr-link' },
      { href: '/sms-templates', label: 'متن پیامک‌ها', icon: 'chat', desc: 'نام و امضای پیامک فروشگاه', testid: 'sms-templates-link' },
    ],
  },
  {
    title: 'حسابداری و گزارش',
    items: [
      { href: '/journals', label: 'اسناد حسابداری', icon: 'book', desc: 'دفتر روزنامه و اسناد خودکار', testid: 'journals-link' },
      { href: '/accounting-reports', label: 'گزارش‌های حسابداری', icon: 'chart', desc: 'تراز آزمایشی و دفتر کل', testid: 'accounting-reports-link' },
      { href: '/reports', label: 'گزارش فروش و موجودی', icon: 'bars', desc: 'فروش روزانه، موجودی و سود ناخالص', testid: 'reports-link' },
    ],
  },
  {
    title: 'مدیریت',
    items: [
      { href: '/users', label: 'کاربران و دعوت همکار', icon: 'user', desc: 'نقش‌ها و دسترسی کارکنان', testid: 'users-link' },
      { href: '/branches', label: 'شعب', icon: 'store', desc: 'شعبه‌ها و صندوق‌ها', testid: 'branches-link' },
      { href: '/terminals', label: 'دستگاه‌ها', icon: 'device', desc: 'صندوق‌های ثبت‌شده', testid: 'terminals-link' },
      { href: '/approvals', label: 'تأییدها', icon: 'shield', desc: 'درخواست‌های منتظر تأیید مدیر', testid: 'approvals-link' },
      { href: '/audit', label: 'سابقه ممیزی', icon: 'list', desc: 'ردپای همهٔ کارهای مهم', testid: 'audit-link' },
      { href: '/sessions', label: 'دستگاه‌های واردشده', icon: 'lock', desc: 'نشست‌های فعال حساب شما', testid: 'sessions-link' },
      { href: '/support-access', label: 'دسترسی پشتیبانی', icon: 'help', desc: 'اجازهٔ موقت به پشتیبان', testid: 'support-link' },
      { href: '/integrations', label: 'کلیدهای اتصال', icon: 'plug', desc: 'کلید API برای شرکا', testid: 'integrations-link' },
      { href: '/retention', label: 'مدت نگهداری داده', icon: 'clock', desc: 'سیاست نگهداری و بایگانی', testid: 'retention-link' },
      { href: '/exports', label: 'خروجی داده‌ها', icon: 'download', desc: 'دریافت فایل داده فروشگاه', testid: 'exports-link' },
    ],
  },
];

export const ALL_ITEMS: NavItem[] = NAV.flatMap((g) => g.items);
