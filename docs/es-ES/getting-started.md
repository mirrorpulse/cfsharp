# Ejecutar el ejemplo de CfSharp desde el código fuente

[English](../getting-started.md) · [中文](../zh-CN/getting-started.md) · [Français](../fr-FR/getting-started.md) · [Español](../es-ES/getting-started.md) · [Русский](../ru-RU/getting-started.md) · [العربية](../ar-SA/getting-started.md)

Usa una cuenta de prueba limpia en Windows x64 o ARM64. La API básica requiere Windows 10 1709 (16299) o posterior. El registro del ejemplo en el Shell de Windows requiere la versión 2004 (19041) o posterior. Las otras funciones dependen de la versión y el número de integración. Instala el SDK de .NET 10 fijado por global.json. Evita tus carpetas personales sincronizadas.

## 1. Clonar y comprobar las herramientas

```powershell
git clone https://github.com/mirrorpulse/cfsharp.git
cd CfSharp
dotnet --info
```

## 2. Compilar y probar

```powershell
dotnet restore CfSharp.sln
dotnet build CfSharp.sln --configuration Release --no-restore
dotnet test CfSharp.sln --configuration Release --no-build
```

La prueba ABI nativa x64 requiere Microsoft Visual C++ Build Tools y se ejecuta por separado. Usa CfSharp para la API de alto nivel, CfSharp.Native para llamadas directas y CfSharp.Storage.Sqlite para el almacén SQLite oficial. Mantén la misma versión.

## 3. Separar origen, raíz y estado

Comprueba que las tres rutas estén libres. Se escribirá hello.txt. Registra la raíz de sincronización antes de iniciar el proveedor. Guarda solo metadatos de coordinación en la base. Excluye contenido, credenciales y datos de negocio.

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

## 4. Inspeccionar los marcadores

El registro persiste tras la ejecución única. Para leer contenido, quita la línea --once y el acento grave final de la línea anterior. Reinicia con las mismas rutas. Abre hello.txt en el Explorador durante la ejecución, compara el contenido y pulsa Ctrl+C. El ejemplo carece de autenticación, servicio remoto y política de conflictos.

## 5. Cuenta y recuperación

Este fragmento C# requiere identidad y directorio existentes. Registra la raíz una vez por cuenta. CloudFileSystem.StartAsync abre el almacén, verifica el registro y conecta el proveedor. Durante la parada espera a que termine el trabajo admitido sin iniciar nuevas solicitudes.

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

Tras un fallo abre la misma raíz y base. Un token en memoria no prueba el éxito. Libera CloudFileSystem al salir normalmente. Antes de CloudSyncRoot.Unregister() al quitar la cuenta, guarda una copia local completa porque podrían eliminarse archivos incompletos.

## 6. Ejercicios

Lee cambios locales por páginas. Guarda de forma duradera el resultado remoto antes de confirmar y comprueba los registros pendientes al reiniciar. Verifica identidad y revisión antes de un lote remoto y conserva los conflictos locales. Distingue ecos y ediciones, revisa permisos. Antes de migrar cierra el almacén y respalda juntos la base, los archivos auxiliares y el estado de sincronización.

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
