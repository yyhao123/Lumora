# 项目架构

时光使用 Avalonia 提供桌面和移动界面。平台入口位于 `Shiguang.Desktop`、`Shiguang.Android` 和 `Shiguang.iOS`，共用 `Shiguang.App` 的视图和视图模型。`Shiguang.Core` 定义领域模型及服务接口，`Shiguang.Infrastructure` 提供本地数据访问和服务实现。

## Markdown 编辑器

Vditor 的页面和脚本随应用提供。Windows 桌面版从程序目录的 `Assets/Editor/Vditor/vditor.html` 打开本地文件 URL，由 WebView2 读取同目录下的离线资源，避开 `NavigateToString` 的 2 MiB 上限。构建和发布时需保留该目录结构。

其他平台从程序集资源拼装同一页面，再交给各自的 WebView。页面初始化后发送 `vditor-ready` 消息，宿主收到消息后才传入当前日记内容。

移动端在顶部导航内编辑日记标题，Vditor 占据剩余页面。编辑器保留格式栏，分类、心情、模式切换和插入操作通过顶部的「+」按需打开。键盘弹出前后使用同一布局。
