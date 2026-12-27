# Exécuter l’exemple CfSharp depuis les sources

[English](../getting-started.md) · [中文](../zh-CN/getting-started.md) · [Français](../fr-FR/getting-started.md) · [Español](../es-ES/getting-started.md) · [Русский](../ru-RU/getting-started.md) · [العربية](../ar-SA/getting-started.md)

Utilisez un compte de test vierge sur Windows x64 ou ARM64. L’API de base exige Windows 10 1709 (16299) ou ultérieur. L’inscription auprès du Shell Windows exige la version 2004 (19041) ou ultérieure pour cet exemple. Les autres fonctions dépendent de la version et du numéro d’intégration. Installez le SDK .NET 10 fixé dans global.json. Évitez vos dossiers personnels synchronisés.

## 1. Cloner et vérifier les outils

```powershell
git clone https://github.com/mirrorpulse/cfsharp.git
cd CfSharp
dotnet --info
```

## 2. Compiler et tester

```powershell
dotnet restore CfSharp.sln
dotnet build CfSharp.sln --configuration Release --no-restore
dotnet test CfSharp.sln --configuration Release --no-build
```

La sonde ABI native x64 requiert aussi Microsoft Visual C++ Build Tools et se lance séparément. Utilisez CfSharp pour l’API de haut niveau, CfSharp.Native pour les appels directs et CfSharp.Storage.Sqlite pour le stockage SQLite officiel. Alignez les versions.

## 3. Séparer source, racine et état

Vérifiez que les trois chemins sont libres. Les commandes écrivent hello.txt. Inscrivez la racine de synchronisation avant de démarrer le fournisseur. La base conserve les métadonnées de coordination. Excluez contenu, secrets et données métier.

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

## 4. Inspecter les fichiers à la demande

L’inscription persiste après le passage unique. Pour lire le contenu, retirez la ligne --once et l’accent grave final de la ligne précédente, puis relancez avec les mêmes chemins. Ouvrez hello.txt dans l’Explorateur pendant l’exécution, comparez son contenu et arrêtez la session avec Ctrl+C. L’exemple ne fournit ni authentification, ni service distant, ni gestion des conflits.

## 5. Compte et reprise

Ce fragment C# suppose une identité et un répertoire existants. Inscrivez la racine une fois par compte. CloudFileSystem.StartAsync ouvre le stockage, vérifie l’inscription et connecte le fournisseur. À l’arrêt, attendez les opérations admises sans en lancer d’autres.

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

Après une panne, rouvrez la même racine et la même base. Un jeton en mémoire ne prouve rien. Libérez CloudFileSystem à l’arrêt normal. Avant CloudSyncRoot.Unregister() lors du retrait du compte, gardez une copie locale complète car les fichiers incomplets peuvent disparaître.

## 6. Exercices

Lisez les changements locaux par pages. Enregistrez durablement le résultat distant avant confirmation et vérifiez les entrées restantes après redémarrage. Vérifiez identité et révision avant un lot distant, préservez les conflits locaux. Distinguez échos et modifications, contrôlez les permissions. Avant migration, fermez le stockage et sauvegardez base, fichiers annexes et état de synchronisation ensemble.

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
