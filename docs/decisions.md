# 技术决策

本文档仅记录项目文档机制启用之后的重要技术决策。此前的历史技术决策不主动追溯或补写。

## 2026-12-25　拟议下一代内容同步协议采用 D-Hybrid + E-BaseDelta + 分层累积快照（S4-A 设计决策）

基于 S3/S3-B/S3-C/S3-D 实验结果，正式收敛下一代内容同步协议设计方向（**草案，未实施、未启用**）：

- **正文层**：D-Hybrid（初始历史内容不可变加密基础包 `SGPACK01` + 日常新增/修改独立不可变版本文件）。
- **元数据清单层**：E-BaseDelta（每设备小型根索引 + GZip 基础清单 + 不可变增量批次），配合 SQLite 持久化每设备水位与候选索引，消除十万条规模下的空转全量反序列化和单条修改全量清单重写。
- **恢复缓存层**：将 S3-C 单文件累积快照修正为**双层索引（轻量 `head.json` + 不可变 `index-chunk`）+ 周期性压实**，解决十万条规模下的 `20.44 MiB` 索引膨胀与 $O(N^2)$ 维护流量问题。
- **兼容与隔离**：采用 `schemaVersion = 4`、`format = "shiguang-content-sync"` 与独立目录 `content/v4/`，使现有客户端（`SupportsSchema <= 3`）安全拦截为 `UpgradeRequired`；记账（`accounting/v2/`）与保险库（`vault/v1/`）保持完全独立。

详见[协议规范](modules/content-sync-protocol.md)与[验收与迁移方案](modules/content-sync-acceptance.md)。

## 2026-12-25　同步子系统先分离职责，再调整远端布局

S0–S2 已落地：建立仅依赖 .NET 基础库的 `Shiguang.Sync` 核心类库与独立 `Shiguang.Sync.Tests` 测试项目，将统一轮次调度（`SyncRoundScheduler`）、`UnifiedSyncState`、`WebDavRequestGate`、`SyncDebouncePolicy`/`SyncBackoffPolicy` 迁入新核心，并由 `UnifiedSyncCoordinator` 通过三条窄适配器直接接入生产；同时以 `IDiaryRemoteLayout` 将日记合并/传输/GC/快照逻辑与具体远端目录解耦（默认 `CurrentDiaryRemoteLayout` 保持现行线上格式不变）。

按月份或容量分包、协议简化及取消设备分片等 S3/S4 候选继续延后，避免将代码重构和用户数据迁移绑在一次发布中，详见[子系统设计](modules/sync-engine.md)。

## 2026-12-22　首次同步的请求调度

保留总并发 4。日记传输按完成顺序补位，按依赖顺序提交。单轮最多预读一份记账清单和一份保险库目录，避免后台预读挤满请求门。用户确认、写入顺序与发布检查点仍由原业务线负责。

向导只复用同一次确认中读取的密钥材料。不同确认之间即使间隔很短，密码代次和分片设备集合也可能变化，需重新读取。成功列目录的结果仅作为本轮目录存在的依据。详见[对照测量](sync-performance.md)。
