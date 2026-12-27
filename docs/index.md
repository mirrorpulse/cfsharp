# CfSharp documentation

[English](getting-started.md) · [中文](zh-CN/getting-started.md) · [Français](fr-FR/getting-started.md) · [Español](es-ES/getting-started.md) · [Русский](ru-RU/getting-started.md) · [العربية](ar-SA/getting-started.md)

CfSharp is a Windows-only .NET library for building Cloud Files sync providers. These guides
explain the ownership, lifecycle, state, and platform boundaries that are easy to get wrong when
working directly with `cfapi.h` and `CldApi.dll`.

## Choose a path

| If you want to… | Start here |
| --- | --- |
| Install packages or upgrade from a preview | [Installation and prerequisites](installation.md) |
| Build the repository and run the sample | [Getting started](getting-started.md) |
| Understand the package boundaries | [Architecture](architecture.md) |
| Register and operate a sync root | [Sync-root lifecycle](sync-root-lifecycle.md) |
| Create placeholders or hydrate content | [Placeholders and hydration](placeholders.md) |
| Upload local changes | [Local change feed](local-change-feed.md) |
| Apply remote metadata changes | [Remote change application](remote-change-application.md) |
| Choose and protect durable state | [SQLite state](state-store-sqlite.md) |
| Initialize one local object's identity and permissions | [Protected local operations](protected-local-operations.md) |
| Check OS and architecture support | [Platform support](platform-support.md) |
| Diagnose a failed operation | [Troubleshooting](troubleshooting.md) |
| Understand branches and releases | [Release and branch model](releasing.md) |

## API reference

The API reference is generated from the Release assemblies and XML documentation comments for the
three distributable packages. It is kept separate from these hand-written guides and will appear
under `api/` in the published documentation site.

## Scope and status

The guides and generated API reference describe the source revision recorded in the documentation
manifest. Consult the [published releases](https://github.com/mirrorpulse/cfsharp/releases) for the
source of a specific package version. The application hosting CfSharp owns remote transport,
authentication, and business conflict policy.
