# 项目架构

时光使用 Avalonia 提供桌面和移动界面。平台入口位于 `Shiguang.Desktop`、`Shiguang.Android` 和 `Shiguang.iOS`，共用 `Shiguang.App` 的视图和视图模型。`Shiguang.Core` 定义领域模型及服务接口，`Shiguang.Infrastructure` 提供本地数据访问和服务实现。

## Markdown 编辑器

Vditor 的页面和脚本随应用提供。Windows 桌面版从程序目录的 `Assets/Editor/Vditor/vditor.html` 打开本地文件 URL，由 WebView2 读取同目录下的离线资源，避开 `NavigateToString` 的 2 MiB 上限。构建和发布时需保留该目录结构。

其他平台从程序集资源拼装同一页面，再交给各自的 WebView。页面初始化后发送 `vditor-ready` 消息，宿主收到消息后才传入当前日记内容。

移动端在顶部导航内编辑日记标题，Vditor 占据剩余页面。编辑器保留格式栏，分类、心情、模式切换和插入操作通过顶部的「+」按需打开。键盘弹出前后使用同一布局。

桌面端打开 Markdown 文档时，正文使用铺满工作区的布局，当前文档的标题可直接在顶部编辑。导航和条目列表默认收起，可用「侧栏」打开，搜索也会打开侧栏。分类、心情和天气通过「属性」按需展开。

Markdown 页面跟随应用主题。桌面正文、格式栏和文档标题栏使用同一底色。正文留白位于可编辑区域内，焦点切换时页面底色保持一致。

Windows 桌面编辑区识别语言为 `mermaid` 的 Markdown 代码块，按需从随应用发布的资源加载 Mermaid 11.17.2。渲染使用严格模式。遇到语法错误时，预览保留源码并在提示中显示错误。

打开日记时，桌面编辑区会展开被无语言标记的代码块包住的 Mermaid 流程图，也会将两份完全重复、缺少中间闭合围栏的流程图显示为一张图。打开日记本身不会改写已保存的源码。

粘贴包含 Mermaid 的内容时，Windows 编辑区先识别被代码围栏包住的流程图，再通过 Vditor 的 Markdown 粘贴处理插入。空白代码块可转成图表。将同一份源码粘贴到图表中时，显示已有预览。

## WebDAV 同步

S0–S2 已将同步轮次调度提取为独立类库 `Shiguang.Sync`，并将日记远端路径构造隔离在 `IDiaryRemoteLayout` 边界后。完整设计边界和后续候选见[同步引擎子系统设计](modules/sync-engine.md)。

- `Shiguang.Sync` 仅依赖 .NET 基础库，承载 `SyncRoundScheduler`、轮次/进度/结果契约、`SyncLine`、`UnifiedSyncState`、`IWebDavRequestGate`/`WebDavRequestGate` 以及 `SyncTrigger`/`SyncOutcome`/`SyncDebouncePolicy`/`SyncBackoffPolicy`。独立测试项目 `Shiguang.Sync.Tests` 仅引用 `Shiguang.Sync`。
- 依赖方向为单向：`Shiguang.App` → `Shiguang.Core` → `Shiguang.Sync`（`Shiguang.Infrastructure` → `Shiguang.Core`），无循环引用。
- 同步中心由 `SyncSettingsViewModel` 驱动。加入页和保险库主密码交互在 `SyncSettingsViewModel.Join.cs`。`UnifiedSyncCoordinator` 通过 `SyncRoundScheduler` 统一调度日记、记账、保险库三条业务线适配器，不再保留第二套 `RunLinesAsync` 调度逻辑；换绑、切换数据包和关闭应用时推进绑定代次并取消/排空在途轮次。
- 日记引擎（`SyncEngine`、`CentralManifestTransport`、`ShardedManifestTransport`、`SyncEngineSnapshot`）通过 `IDiaryRemoteLayout`（生产默认 `CurrentDiaryRemoteLayout`，委托 `SyncLayout`）定位远端文件，业务合并逻辑不再直接拼接远端目录名。
- 应用启动时，`AppBootstrapper` 为三个客户端注入同一个请求门。`WebDavClientAdapter` 在实际 HTTP 调用前取得租约，默认同时最多 4 个请求，30 分钟内最多 500 次。引擎内并行及附件下载都要经过这道门。

- 首次加入先完成日记验证、绑定和正式同步，再设置已授权业务线的开关。成功的日记轮次通过 `CompletedLines` 复用，无需重跑。时钟探测与记账清单、保险库目录读取可以重叠。未加入的保险库只做向导所需的发现，用户提交主密码后重新读取和验证。
- 统一手动同步允许记账先读一次清单，已加入且解锁的保险库先列一次目录。预读阶段不生成设备身份、不采用密钥、不写库。记账等日记完成，保险库等前两线完成，再继续下载、合并和发布。配置变化或撤销授权时丢弃本次预读并阻止后续写入。没有跨轮共享的向导快照。
- 日记按依赖顺序应用下载结果。上传在检查点内滚动调度，所有入选对象成功才发布描述符。具体边界和复测方法见[性能记录](sync-performance.md)。
