# تشغيل مثال CfSharp من المصدر

[English](../getting-started.md) · [中文](../zh-CN/getting-started.md) · [Français](../fr-FR/getting-started.md) · [Español](../es-ES/getting-started.md) · [Русский](../ru-RU/getting-started.md) · [العربية](../ar-SA/getting-started.md)

استخدم حساب اختبار نظيفًا على Windows بمعمارية x64 أو ARM64. تتطلب الواجهة الأساسية Windows 10 1709 ‏(16299) أو أحدث. تعتمد الميزات الأخرى على الإصدار ورقم التكامل. يتطلب تسجيل المثال في واجهة Windows Shell الإصدار 2004 (19041) أو أحدث. ثبّت ‎.NET 10 SDK المحدد في global.json. تجنب مجلدات المزامنة الشخصية.

## 1. استنساخ المصدر وفحص الأدوات

```powershell
git clone https://github.com/mirrorpulse/cfsharp.git
cd CfSharp
dotnet --info
```

## 2. البناء والاختبار

```powershell
dotnet restore CfSharp.sln
dotnet build CfSharp.sln --configuration Release --no-restore
dotnet test CfSharp.sln --configuration Release --no-build
```

يتطلب فحص ABI المنفصل لمعمارية x64 أدوات Microsoft Visual C++ Build Tools. استخدم CfSharp للواجهة عالية المستوى وCfSharp.Native للاستدعاءات المباشرة وCfSharp.Storage.Sqlite لمخزن SQLite الرسمي. وحّد الإصدارات.

## 3. فصل المصدر والجذر والحالة

تأكد من خلو المسارات الثلاثة. تكتب الأوامر ملف hello.txt. سجّل جذر المزامنة قبل تشغيل الموفر. خزّن بيانات التنسيق الوصفية وحدها في القاعدة وأبقِ المحتوى والأسرار وبيانات الخدمة خارجها.

```powershell
New-Item -ItemType Directory -Force C:\CloudContent, C:\CloudSyncRoot, C:\CloudState | Out-Null
Set-Content -Path C:\CloudContent\hello.txt -Value 'Hello from CfSharp'

dotnet run --project samples/CfSharp.SampleProvider -- register C:\CloudSyncRoot
if ($LASTEXITCODE -ne 0) { throw 'Sample sync-root registration failed.' }

dotnet run --project samples/CfSharp.SampleProvider -- `
  run C:\CloudContent `
  C:\CloudSyncRoot `
  --state-db C:\CloudState\cfsharp.db `
  --once
```

## 4. معاينة العناصر النائبة

يبقى التسجيل بعد التشغيل مرة واحدة. لقراءة المحتوى احذف سطر --once وعلامة الاستمرار في نهاية السطر السابق وشغّل المثال بالمسارات نفسها. افتح hello.txt في المستكشف أثناء التشغيل وقارن المحتوى ثم اضغط Ctrl+C. لا يوفر المثال مصادقة أو خدمة سحابية أو سياسة تعارضات.

## 5. الحساب والاسترداد

يفترض مثال C# وجود مجلد وهوية. سجّل الجذر مرة لكل حساب. يفتح CloudFileSystem.StartAsync المخزن ويتحقق من التسجيل ويربط الموفر. عند الإيقاف انتظر اكتمال العمليات المقبولة ولا تبدأ عمليات جديدة.

```csharp
SyncRootRegistrationOptions registration =
    SyncRootRegistrationOptions.CreateBuilder("Example Cloud", "1.0.0")
        .WithProviderId(providerId)
        .WithSyncRootIdentity(accountIdentity)
        .WithRootMarkedInSync()
        .Build();

CloudSyncRoot root = CloudSyncRoot.Register(localDirectory, registration);
CloudSyncRootInfo info = root.GetInfo();
```

بعد التعطل افتح الجذر والقاعدة نفسيهما. لا يثبت رمز في الذاكرة نجاح العملية. حرّر CloudFileSystem عند الخروج العادي. قبل استدعاء CloudSyncRoot.Unregister() عند إزالة الحساب احتفظ بنسخة محلية كاملة فقد تُحذف الملفات غير المكتملة.

## 6. تمارين

اقرأ التغييرات المحلية على صفحات. احفظ النتيجة البعيدة بشكل دائم قبل الإقرار وافحص السجلات المتبقية بعد إعادة التشغيل. تحقق من الهوية والمراجعة قبل تطبيق الدفعة البعيدة واحتفظ بالتعارضات المحلية. ميّز صدى البيانات عن التعديلات وافحص الأذونات. قبل الترحيل أغلق المخزن وانسخ القاعدة وملفاتها المساعدة وحالة المزامنة معًا.

- [Installation and prerequisites](../installation.md)

- [CfSharp Sample](../sample-provider.md)

- [Sync-root lifecycle](../sync-root-lifecycle.md)

- [SQLite state store](../state-store-sqlite.md)

- [Placeholders and hydration](../placeholders.md)

- [Local change feed](../local-change-feed.md)

- [Remote change application](../remote-change-application.md)

- [Metadata echo coordination](../metadata-echo-coordination.md)

- [Protected local operations](../protected-local-operations.md)

- [Troubleshooting](../troubleshooting.md)
