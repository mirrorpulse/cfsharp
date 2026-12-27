# Запуск примера CfSharp из исходного кода

[English](../getting-started.md) · [中文](../zh-CN/getting-started.md) · [Français](../fr-FR/getting-started.md) · [Español](../es-ES/getting-started.md) · [Русский](../ru-RU/getting-started.md) · [العربية](../ar-SA/getting-started.md)

Используйте чистую тестовую учётную запись Windows x64 или ARM64. Базовый API требует Windows 10 1709 (16299) или новее. Для регистрации примера в оболочке Windows нужна версия 2004 (19041) или новее. Возможности зависят от сборки и номера интеграции. Установите .NET 10 SDK из global.json. Не работайте с личными папками синхронизации.

## 1. Клонирование и проверка инструментов

```powershell
git clone https://github.com/mirrorpulse/cfsharp.git
cd CfSharp
dotnet --info
```

## 2. Сборка и тесты

```powershell
dotnet restore CfSharp.sln
dotnet build CfSharp.sln --configuration Release --no-restore
dotnet test CfSharp.sln --configuration Release --no-build
```

Отдельная проверка ABI x64 требует Microsoft Visual C++ Build Tools. Используйте CfSharp для высокоуровневого API, CfSharp.Native для прямых вызовов и CfSharp.Storage.Sqlite для официального хранилища SQLite. Согласуйте версии.

## 3. Разделение источника, корня и состояния

Убедитесь, что все три пути свободны. Команды записывают hello.txt. Зарегистрируйте корень синхронизации перед запуском поставщика. В базе храните только служебные метаданные. Не помещайте туда содержимое файлов, пароли и данные сервиса.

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

## 4. Проверка заполнителей

Регистрация сохраняется после однократного запуска. Для чтения уберите строку --once и обратную кавычку в конце предыдущей строки. Повторите запуск с теми же путями. Пока процесс работает, откройте hello.txt в Проводнике, сравните содержимое и нажмите Ctrl+C. Пример не реализует аутентификацию, облачный сервис и разрешение конфликтов.

## 5. Учётная запись и восстановление

Для фрагмента C# нужны готовый каталог и идентификаторы. Регистрируйте корень один раз на учётную запись. CloudFileSystem.StartAsync открывает хранилище, проверяет регистрацию и подключает поставщика. При остановке дождитесь завершения принятых операций без новых вызовов.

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

После сбоя откройте прежние корень и базу. Маркер в памяти не доказывает успех. При обычном выходе освободите CloudFileSystem. Перед CloudSyncRoot.Unregister() при удалении учётной записи сохраните полную локальную копию. Неполные файлы могут исчезнуть.

## 6. Упражнения

Читайте локальные изменения постранично. Сохраните удалённый результат до подтверждения и проверьте оставшиеся записи после перезапуска. Сверяйте идентификаторы и версии перед удалённым пакетом изменений, сохраняйте локальные конфликты. Отличайте отражённые изменения от правок и проверяйте права. Перед миграцией закройте хранилище и сохраните базу, сопутствующие файлы и состояние синхронизации вместе.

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
