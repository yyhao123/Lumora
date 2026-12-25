# 技术决策

本文档仅记录项目文档机制启用之后的重要技术决策。此前的历史技术决策不主动追溯或补写。

## 2026-12-25　同步子系统先分离职责，再调整远端布局

S0–S2 已落地：建立仅依赖 .NET 基础库的 `Shiguang.Sync` 核心类库与独立 `Shiguang.Sync.Tests` 测试项目，将统一轮次调度（`SyncRoundScheduler`）、`UnifiedSyncState`、`WebDavRequestGate`、`SyncDebouncePolicy`/`SyncBackoffPolicy` 迁入新核心，并由 `UnifiedSyncCoordinator` 通过三条窄适配器直接接入生产；同时以 `IDiaryRemoteLayout` 将日记合并/传输/GC/快照逻辑与具体远端目录解耦（默认 `CurrentDiaryRemoteLayout` 保持现行线上格式不变）。

按月份或容量分包、协议简化及取消设备分片等 S3/S4 候选继续延后，避免将代码重构和用户数据迁移绑在一次发布中，详见[子系统设计](modules/sync-engine.md)。

## 2026-12-22　首次同步的请求调度

保留总并发 4。日记传输按完成顺序补位，按依赖顺序提交。单轮最多预读一份记账清单和一份保险库目录，避免后台预读挤满请求门。用户确认、写入顺序与发布检查点仍由原业务线负责。

向导只复用同一次确认中读取的密钥材料。不同确认之间即使间隔很短，密码代次和分片设备集合也可能变化，需重新读取。成功列目录的结果仅作为本轮目录存在的依据。详见[对照测量](sync-performance.md)。
