# 从源码运行 CfSharp 示例

[English](../getting-started.md) · [中文](../zh-CN/getting-started.md) · [Français](../fr-FR/getting-started.md) · [Español](../es-ES/getting-started.md) · [Русский](../ru-RU/getting-started.md) · [العربية](../ar-SA/getting-started.md)

准备 Windows x64 或 ARM64 的干净测试账户。核心 API 至少需要 Windows 10 1709（16299），额外功能还受系统版本和集成编号限制。示例的 Shell 注册需要 Windows 10 2004（19041）或更高版本。用 global.json 指定的 .NET 10 SDK。不要在个人同步目录做实验。

## 1. 获取源码并核对工具

```powershell
git clone https://github.com/mirrorpulse/cfsharp.git
cd CfSharp
dotnet --info
```

## 2. 构建并测试

```powershell
dotnet restore CfSharp.sln
dotnet build CfSharp.sln --configuration Release --no-restore
dotnet test CfSharp.sln --configuration Release --no-build
```

x64 的原生 ABI 探针另需 Microsoft Visual C++ Build Tools。普通测试不能替代它。应用中使用 CfSharp 的高级 API，仅在需要时直接引用 CfSharp.Native。选择官方 SQLite 存储时加入 CfSharp.Storage.Sqlite，三包版本保持一致。

## 3. 分离来源、同步根和状态

先确认三个路径都未使用。命令会写入 hello.txt。先注册同步根，再启动提供者。状态库只存协调元数据，不要存文件内容、凭据或后端业务数据。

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

## 4. 检查占位符

单次运行退出后注册仍在。要实际读取内容，去掉最后一行的 --once 及上一行末尾的续行符，使用相同路径重新启动。在进程运行时从资源管理器打开 hello.txt，比对内容，再按 Ctrl+C 关闭会话。示例没有认证、云服务或冲突策略。

## 5. 账户与恢复

以下 C# 片段在已有账户标识和本地目录时使用。每个账户显式注册一次。CloudFileSystem.StartAsync 打开存储、核对注册并连接内容提供者。停止期间等待已接纳的工作完成，不再发起新调用。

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

异常退出后重新打开同一同步根和状态库。不要用内存令牌推断成功。普通退出释放 CloudFileSystem。移除账户时先保留完整本地副本，再考虑 CloudSyncRoot.Unregister()，否则不完整的占位符可能被移除。

## 6. 继续练习

分页读取本地变更，先持久保存远端结果再确认。重启后检查未确认的记录。应用远端批次前核对身份和版本，遇到本地改动保留冲突。对比元数据回显和真正的编辑，检查保护操作的权限结果。升级前关闭存储，将数据库、附属文件和同步状态一起备份。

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
