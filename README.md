# NetBridge — by imonz

اشتراک‌گذاری VPN یا پروکسی (v2rayN / Xray / sing-box / Clash / Hiddify / …) از طریق **هات‌اسپات Wi‑Fi** یا **کابل LAN** برای PS5، Xbox، تلویزیون و گوشی — یک فایل `.exe` پرتابل برای ویندوز ۱۰ و ۱۱.
Share a VPN or a local proxy through a Wi‑Fi hotspot or a LAN cable — one portable `.exe` for Windows 10/11.

## امکانات / Features
- تشخیص خودکار VPN (OpenVPN, WireGuard, Cisco, Proton, Windscribe, Nord, …) و پروکسی‌های بدون آداپتور، با آیکن واقعی برنامه + تست اتصال واقعی (نشان سبز «تأیید شد»)
- پروکسی SOCKS5/HTTP ← `Wintun` + `tun2socks` ← ICS (آداپتور موقت `NetBridge-TUN`)
- هات‌اسپات با SSID/رمز دلخواه + QR Code، یا اشتراک روی پورت LAN
- حالت کنسول (UPnP، MTU، جلوگیری از خاموش شدن هات‌اسپات)، DNS هوشمند (Radar Game, Electro, Shecan, 403, Begzar, Cloudflare, Google, Custom)
- کیل‌سوییچ هر ۱٫۵ ثانیه؛ قطع VPN ⇒ اشتراک فوراً متوقف، با برگشت VPN ⇒ ادامه
- پاک‌سازی ضدکرش: Job Object + پروسه Watchdog جدا + بازیابی هنگام اجرای بعدی + هوک‌های خروج/شات‌داون
- سینی سیستم (سبز/قرمز)، پریست‌ها (رمز با DPAPI رمز می‌شود)، اجرا با ویندوز (Scheduled Task با دسترسی ادمین)، لیست دستگاه‌های متصل + سرعت
- آپدیت خودکار از GitHub Releases (`imonz/NetBridge`)، رابط فارسی/انگلیسی (RTL)

## ساخت / Build
```powershell
./tools/fetch-native.ps1        # دانلود wintun.dll و tun2socks.exe (داخل exe امبد می‌شوند)
dotnet publish src/NetBridge/NetBridge.csproj -c Release -r win-x64 -o publish
# خروجی: publish/NetBridge.exe
```
نیازمند .NET 10 SDK و ویندوز (WPF).

## انتشار روی GitHub
1. ریپو `imonz/NetBridge` بسازید و این پروژه را push کنید.
2. تگ بزنید: `git tag v1.0.0 && git push origin v1.0.0`
3. Workflow ‎`release.yml` فایل `NetBridge.exe` + `.sha256` را در Releases منتشر می‌کند. آپدیتر برنامه از همین‌جا نسخه جدید را می‌گیرد (تگ باید بزرگ‌تر از نسخه فعلی باشد).

## نکات مهم / Notes
- برنامه **Run as Administrator** می‌خواهد (ICS، route، netsh).
- آنتی‌ویروس‌ها ممکن است ابزارهای شبکه‌ای را هشدار دهند؛ کد کامل متن‌باز است.
- حالت پروکسی: برای کار کردن UDP/DNS در کلاینت‌ها، ورودی SOCKS پروکسی باید UDP را فعال داشته باشد. پروتکل‌های مبتنی بر UDP/QUIC (Hysteria/TUIC) را برنامه نمی‌تواند خودکار از حلقه مسیر خارج کند.
- DNSهای 10.202.x.x (Radar/403) فقط روی شبکه‌های ایران کار می‌کنند؛ برنامه برای آن‌ها مسیر مستقیم (bypass) اضافه می‌کند.
- سرعت هر دستگاه با شمارش بسته (raw socket) تخمین زده می‌شود؛ سرعت کل از شمارنده‌های آداپتور دقیق است.
- لاگ‌ها: `%LOCALAPPDATA%\NetBridge_imonz\netbridge.log`

Wintun © WireGuard LLC (Prebuilt Binaries License) · tun2socks (MIT) · QRCoder (MIT) · WPF‑UI (MIT)
