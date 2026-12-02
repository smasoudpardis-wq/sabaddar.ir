# راه‌اندازی Staging روی یک سرور با Docker

این پوشه RetailCloud را روی **یک ماشین** با Docker Compose بالا می‌آورد تا بشود محصول را دید و امتحان کرد. این همان توپولوژی پایلوت (Kubernetes، Postgres با Standby، OpenBao) نیست؛ آن در D11 §2 است.

## پیش‌نیاز
- Ubuntu 24.04، ۸ vCPU، ۳۲ GB RAM، ۲۰۰ GB دیسک (حداقل ۴ vCPU و ۱۶ GB).
- Docker Engine با افزونهٔ Compose v2، و `python3` (برای ساخت Realm).
- دامنه: سه نام `id.<دامنه>`، `admin.<دامنه>` و `app.<دامنه>` باید روی IP این ماشین بروند؛ پورت‌های ۸۰ و ۴۴۳ باز باشد. گواهی TLS را Caddy خودکار از Let's Encrypt می‌گیرد.
- سرور اگر داخل ایران است و به Docker Hub/Quay دسترسی ندارد، تصاویر را از Mirror داخلی بکشید و در `.env` با `IMG_POSTGRES`، `IMG_VALKEY`، `IMG_MINIO`، `IMG_KEYCLOAK`، `IMG_CADDY` جایگزین کنید (تصاویر .NET از `mcr.microsoft.com` و Node از `node:22-bookworm-slim` در Dockerfileها هستند).

## سرور داخل ایران (بدون دسترسی به Docker Hub، GitHub، npm، NuGet)
سرورهای ایران معمولاً این‌ها را نمی‌بینند. راه مطمئن: **تصاویر را جای دیگر بسازید و به سرور ببرید.** روی کامپیوتری که اینترنت آزاد و Docker دارد:
```bash
git clone https://github.com/smasoudpardis-wq/sabaddar.ir.git && cd sabaddar.ir && git checkout claude/beautiful-lovelace-ifbgyt
deploy/docker/bundle.sh              # دو فایل می‌سازد: retailcloud-images.tar.gz و retailcloud-deploy.tar.gz
scp retailcloud-*.tar.gz root@SERVER:/root/
```
روی سرور فقط Docker (با Compose v2) و `python3` لازم است؛ Docker را از مخزن Ubuntu یا Mirror داخلی نصب کنید (`apt install docker.io docker-compose-v2 python3`):
```bash
cd /root && tar xzf retailcloud-deploy.tar.gz && cd deploy/docker
./load-images.sh /root/retailcloud-images.tar.gz
./deploy.sh init example.ir          # دامنه‌تان
./deploy.sh up-offline
```

## شروع (با دسترسی به رجیستری‌ها)
```bash
git clone <repo> && cd <repo>/deploy/docker
./deploy.sh init example.ir          # سه نام: id. admin. app.   (یا --single-host، پایین را ببینید)
./deploy.sh up                       # ساخت تصاویر و اجرا (بار اول چند دقیقه)
./deploy.sh status
```
بعد از بالا آمدن:
- پنل فروشنده: `https://admin.example.ir` → «ثبت‌نام» در صفحهٔ ورود Keycloak، سپس ساخت فروشگاه (راهنمای قدم‌به‌قدم و فعال‌سازی TOTP).
- پورتال مشتری: `https://app.example.ir` → ورود با شماره موبایل. چون هنوز سرویس پیامک وصل نیست، **کد ورود در لاگ API** نوشته می‌شود: `./deploy.sh demo-code`. (فقط برای دمو؛ برای دادهٔ واقعی `RC_DEMO_OTP=false` کنید و `Notifications__Sms__*` را بدهید.)
- مدیریت Keycloak: `https://id.example.ir` با کاربر `admin` و رمزی که `init` چاپ کرد (در `.env`: `KC_ADMIN_PASSWORD`).

### فقط یک دامنه (و `www`): `--single-host`
وقتی گواهی شما فقط برای `example.ir` و `www.example.ir` است (یا فقط همین دو نام را دارید):
```bash
./deploy.sh init example.ir --single-host
```
پنل و Keycloak روی `https://example.ir` (Keycloak زیر `/idp`) و پورتال مشتری روی `https://www.example.ir` می‌آید.

### گواهی خودتان به‌جای گواهی خودکار
```bash
./deploy.sh use-cert /path/fullchain.pem /path/privkey.pem    # بعد از init
docker compose -f compose.staging.yaml --env-file .env restart caddy   # اگر اجرا شده بود
```
گواهی باید همهٔ نام‌های لایه‌ای که انتخاب کرده‌اید را بپوشاند. فایل کلید فقط در `deploy/docker/certs/` روی سرور می‌ماند و در Git و Bundle نمی‌رود.

## امتحان روی کامپیوتر خودتان (بدون دامنه)
نام‌های `*.localhost` در مرورگر خودکار به همین کامپیوتر می‌روند و «Secure Context» حساب می‌شوند (برای بعضی قابلیت‌های مرورگر لازم است؛ روی `http` با نام دیگر پنل خطای صفحه می‌دهد).
```bash
./deploy.sh init rc.localhost --local   # http، بدون MinIO
./deploy.sh up                          # سپس http://admin.rc.localhost
```

## نگهداری
- لاگ: `./deploy.sh logs api` | `workers` | `keycloak`؛ توقف: `./deploy.sh down`؛ **حذف همهٔ داده‌ها:** `./deploy.sh reset`.
- Metricها: API روی شبکهٔ داخلی `GET /metrics` (با `Authorization: Bearer $METRICS_TOKEN`)، Workers روی پورت ۹۴۶۴.
- پشتیبان‌گیری: Volumeهای `pgdata` و `miniodata`. `.env` را جدا و امن نگه دارید؛ **کلیدهای رمزنگاری فقط همان‌جاست** و بدون آن شماره‌های مشتریان قابل خواندن نیست.
- ارتقا: `git pull && ./deploy.sh up` (Migrator پیش از API اجرا می‌شود).

## به‌روزرسانی یک نصب موجود (داده‌ها حفظ می‌شوند)
۱. فایل `retailcloud-bundle` تازه را از آرتیفکت Workflow بگیرید و `retailcloud-images.tar.gz` و `retailcloud-deploy.tar.gz` را به سرور بفرستید.
۲. روی سرور:
```bash
cd /root && mkdir -p new && tar xzf retailcloud-deploy.tar.gz -C new
cp new/deploy/docker/*.sh new/deploy/docker/*.yaml new/deploy/docker/*.py new/deploy/docker/.env.example sabaddar.ir/deploy/docker/
cd sabaddar.ir/deploy/docker
bash load-images.sh /root/retailcloud-images.tar.gz
grep -q ^RC_DEMO_FIXED_OTP .env || echo "RC_DEMO_FIXED_OTP=123456" >> .env    # فقط دمو: کد ورود مشتری همیشه ۱۲۳۴۵۶
bash deploy.sh up-offline
```
`up-offline` فقط سرویس‌هایی را که تصویرشان عوض شده دوباره می‌سازد؛ پایگاه داده و `.env` دست نمی‌خورد.

## دادهٔ نمونه («فروشگاه نمونه»)
برای دیدن همهٔ صفحه‌ها با داده‌ی واقعی (فقط دمو/مرحله‌بندی؛ نه برای داده‌ی واقعی):
```bash
bash deploy.sh seed-demo
```
این دستور API واقعی را در یک کانتینر موقت اجرا می‌کند و از همان قواعد و جدول‌ها استفاده می‌کند: یک فروشگاه با دو شعبه، ۲۲ کالا (با موجودی؛ یکی کم‌موجودی و یکی ناموجود)، صندوق جفت‌شده با شیفت باز، ۱۸ فروش نقد/کارت، ۶ مشتری پورتال (شمارهٔ `09120000001` تا `09120000006`؛ کد ورود طبق `RC_DEMO_FIXED_OTP`)، چهار حساب اعتباری با فروش نسیه، یک دریافت و یک حساب معوق، و سیاست اعتبار. **همهٔ کاربران واردشدهٔ فعلی مالک آن می‌شوند** (فروشگاه خودتان دست نمی‌خورد؛ در انتخاب فروشگاه دو مورد می‌بینید). اگر هنوز وارد نشده‌اید، یک بار وارد شوید و بعد اجرا کنید. تکرار بی‌خطر است (اگر فروشگاه نمونه باشد، کاری نمی‌کند). پاک‌کردن: `bash deploy.sh reset` (کل داده‌ها).

## محدودیت‌های این نسخه
ذخیره‌ساز S3 (MinIO) پیش‌فرض **خاموش** است، چون تصویر MinIO دیگر روی رجیستری‌های رایج منتشر نمی‌شود؛ بدون آن «خروجی داده‌ی فروشگاه» (Export) کار نمی‌کند. اگر تصویر S3 دارید: `COMPOSE_PROFILES=storage`، `IMG_MINIO=...` و `S3_URL=http://minio:9000` را در `.env` بگذارید. یک ماشین و بدون Failover؛ بدون پیامک، درگاه پرداخت و سامانهٔ مؤدیان؛ ثبت‌نام آزاد Keycloak روشن است (`RC_ALLOW_SIGNUP`)؛ OpenBao وجود ندارد (رمزها در `.env`)؛ ایمیل تأیید ارسال نمی‌شود.
