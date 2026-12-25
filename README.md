# 时光

时光是本地优先的日记、记账和密码保险库应用。桌面、Android 和 iOS 入口共用 Avalonia 界面。同步调度核心位于独立的 `Shiguang.Sync`（仅依赖 .NET 基础库），业务逻辑在 `Shiguang.Core`，SQLite 存储和 WebDAV 适配在 `Shiguang.Infrastructure`，界面与业务适配器在 `Shiguang.App`。

使用符合 `global.json` 的 .NET 10 SDK。在仓库根目录执行以下命令即可构建、运行桌面版和测试。构建移动端还需要对应平台的 .NET 工作负载。

```powershell
dotnet build Shiguang.Desktop/Shiguang.Desktop.csproj
dotnet run --project Shiguang.Desktop/Shiguang.Desktop.csproj
dotnet test Shiguang.Sync.Tests/Shiguang.Sync.Tests.csproj
dotnet test Shiguang.Tests/Shiguang.Tests.csproj
```

开发资料包括[项目架构](docs/architecture.md)、[同步引擎设计](docs/modules/sync-engine.md)、[同步协议](docs/protocol.md)、[同步性能与复测](docs/sync-performance.md)、[技术决策](docs/decisions.md)、[已知限制](docs/known-issues.md)和[发布签名](docs/release-signing.md)。
