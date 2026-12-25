# 时光 S4-C 一次性交付任务（C1 + C2 + C3）

请直接在当前仓库实现可运行的 ContentSyncEngineV4，完成增量清单、SQLite 持久化、提交与恢复状态机、S4-B 组件接入和联合验收。三个部分属于同一任务。允许内部拆步，禁止在完成接口、建表、编解码或某一组测试后停下等待评审。发现范围内的问题，自己复现、修复、补回归、重跑，直到下文验收完成。无需等我回复“继续”。如遇真实外部阻塞，先完成其余可做项，再一次说明阻塞与缺失证据。

## 1. 先对齐接口，一次贯通

阅读仓库适用的 AGENTS.md、docs/modules/content-sync-protocol.md（重点 §3、§6、§8–11、§14）、docs/modules/content-sync-acceptance.md、docs/modules/sync-engine.md 和 docs/sync-prompts/S4-B-final.md。核查现有 SyncEngine、SyncMergeCore、SqliteSyncStore、业务仓储、加密会话、WebDavRequestGate、ContentPackV4Codec、ContentSnapshotV4 和测试辅助类。S3 原型只作参考。先记下 git status，保留已有修改及未跟踪文件。

先在本地列出一次同步的输入输出、事务边界、持久化字段、故障点与对应测试。先写贯穿真实引擎的双端验收，再按需实现内部组件。先让一篇正文通过设备 A 的真实 SQLite 发布、设备 B 的真实 SQLite 恢复，再扩展批量、并发、重启和边界场景。不要为每个阶段另建一套 DTO、模拟引擎或数据库。已有接口不足时在本任务内统一修正所有 V4 调用点和测试。模块职责清晰，避免将所有逻辑堆进引擎入口。

生产实现放入现有 Core 与 Infrastructure 相应层。提供明确、可由测试调用的 V4 组合入口，使用生产仓储、加密、传输和业务落库路径。仅远端 WebDAV、时间及故障点可模拟。不得用内存字典替代 SQLite 验收，不得只写设计文档、空接口、TODO、永远成功的占位分支或复制原型冒充集成。

## 2. 同一轮完成以下实现

### 增量清单

- 实现 IManifestDeltaTransport 及按设备发布的基础清单、不可变增量批次、小型根索引。按规范复用确定性序列化、签名、加密、路径校验、解压限制和请求门控。区分 publishSeq、rootRevision、deltaSeq、baseGeneration、snapGeneration。验证库、设备、根、引用、批次连续性及内容摘要，拒绝回滚、同修订分叉、越界和缺口。未知设备列表不完整或已知设备暂时消失时不得推断删除或误报同步完成。
- 按规范处理 64 批或 4 MiB 软阈值、128 批或 8 MiB 硬上限、单批 4 MiB 和根 256 KiB。测试 64、65、127、128、129 批及字节先达上限。软阈值可延期，达到硬上限保留本地编辑和 Dirty，明确返回整理状态，刷新成功后继续发布，不允许静默丢弃或永久卡住。
- 基础清单完整下载校验后再用短事务替换，重算新增、变化及消失候选涉及的 ID。消失不等于删除。日常增量只加载相关 ID 和必要依赖，避免全表归并。保留已有逐 ID 仲裁、墓碑及分类规则，不另设一套冲突算法，不声称按设备时钟实现绝对最后提交获胜。

### SQLite 与断点恢复

- 实现 ISyncV4LocalStore 及 SQLite 适配器。按规范复用 SyncState、SyncTombstones、SyncMeta，落实 SyncRemoteDevices、SyncRemoteCandidates、SyncPendingApplies、SyncCommitIntents、SyncSnapshotState 五张表、索引和幂等初始化。仅在隔离 V4 路径启用，旧库和默认启动行为保持原样。适配 IContentSnapshotV4StateStore，跨重启保留可信覆盖和压实进度。
- 所有状态按 ContextKey 隔离，复用表和暂存路径也不能串库。异步返回后及业务写入前核对绑定代次、会话解锁、取消和设备身份。网络调用期间不持有 SQLite 写事务。候选、待办和已接收进度原子提交，业务更新、待办完成和连续应用水位保持崩溃一致。进程重启后恢复遗留 downloading 状态。
- 明确区分目标根进度、已验证且持久入队的 Observed 进度、连续落库的 Applied 进度。不得只靠根摘要相等提前返回。墓碑、内联对象、同版本、被替代项、空批次均能完成确认。未完成前序批次不得被后序完成越过。
- SQLite 分批读取并接入 ReadObjectsStreamingAsync，按包去重、限制在途任务和保留字节，显式处理并发回调与 SQLite 写入顺序。不能把十万条任务一次性塞入队列，不能用并发数代替内存上限。

### 完整同步与上传对账

- 实现 ContentSyncEngineV4 一次真实同步，串起未决意图对账、发现设备、接收清单、逐 ID 归并、正文及附件恢复、事务落库、本地脏项发布、回读确认、按需快照维护。区分完成、无变化、可恢复等待、取消和完整性停止，不能有待办却返回 NoChange。接入共享请求预算、限流与取消，避免无限重试。
- 复用 S4-B 的批量正文包、独立密文和快照。快照失败只影响加速，按权威 loc 恢复受影响条目。增量输入必须显式传 winnersAreComplete: false，只有掌握完整胜者集合才能清除历史覆盖。快照错误不得误推进业务水位或令已经完成的权威提交重复发布。
- 首次远端写入前持久化可重放意图和必要的确切密文字节，按上下文存入 no-backup/sync-staging/。核对独立正文的对象类型、ID、语义版本、长度和摘要绑定。暂存缺失或损坏不能猜测成功，不得以重新随机加密替换已引用字节。确认前保留恢复证据。
- 正文及依赖先上传并验证，增量或新基线随后验证，最后复核前驱、发布根并回读确认。按规范 §10 覆盖前驱、目标、更新根已包含目标、更新根无法证明包含目标、同修订不同摘要，以及首次创建、根消失、响应丢失。无法证明时停止覆盖，保留待处理数据。不得把无条件 WebDAV 的 GET + PUT 当作原子锁。
- 条件确认必须与本地业务版本一致。提交 v1 期间用户写入 v2 时，仅记录 v1 已同步并保留 v2 和 Dirty。下载期间用户修改也须重读本地版本并重新仲裁，不能被迟到的网络回调直接覆盖。对同一上下文的引擎调用串行化，避免内外层锁重入死锁。

## 3. 交付前必须自行验证

在临时目录创建独立设备数据库、暂存目录和模拟 WebDAV。使用固定种子与独立预期结果，逐 ID 校验正文、版本、附件、墓碑、分类及关键水位。重启测试必须销毁旧实例并重新打开文件数据库，不得复用原内存状态。记录故障注入是否真正命中。按验收文档逐项映射 F-01、F-05～10、F-15～20、F-27 及以下场景，已有等价测试可复用。

1. 手机写 3 篇，电脑恢复后改 3 篇，手机同步获得全部修改。两端离线各新增一篇，交换顺序后都保留。两端同时改同一篇按现行规则收敛。第三台空设备冷恢复，连续空转不重复上传。覆盖日记、模板、内联对象、附件、删除和至少一次长正文独立文件路径。
2. 根修订 10 指向 101–103，仅接收 101 后中断，重启时根不变仍补收 102、103。批次 101 含 A/B/C，仅 A 落库后中断，重启补 B/C。102 先完成也不得跳过 101。验证非下载项、空批次和同 ID 连续更新不阻塞水位。
3. 基线替换中断、软硬阈值、上传各阶段中断、根写成功响应丢失、读回不同或失败、意图文件损坏、提交中再次编辑、换绑、锁定、取消、网络失败、429 后重启续传。逐项断言无误确认、不丢脏项、不盲目覆盖、不重复产生版本。
4. 补齐 S4-B 并发证据。用可控异步屏障使实例 A 确实持锁，证明 B 等待、取消后能重试，另一上下文可独立推进。模拟压实期间外部替换 head 和丢失响应后的回读不符。不能只用 Task.WhenAll 或 Sleep 推断锁竞争。
5. 真实 SQLite 十万条元数据热空转及关闭重开后空转，统计描述符反序列化次数和全量归并次数，均须为 0。单项修改记录处理 ID 数、SQL 查询计划或计数，排除隐藏全表扫描。另做至少一次千条真实加密内容多设备同步与重启恢复，记录请求、字节、耗时和内存口径。大样本准备可批量播种并标明，不能绕过被测同步路径。此次不要求 S4-D 全规模矩阵。

## 4. 自检、修复和一次性交付

完成后用一次独立的代码复查追踪从编辑到对端落库的全过程，重点查错误早退、事务与文件写入间隙、旧回调、遗留意图、空转扫描和锁竞争。发现问题先留下能失败的回归，再修复并重跑。禁止通过弱化断言、删除测试、放宽协议限制或屏蔽异常获得通过。长测试按阶段输出已完成数、耗时和结果文件，避免长时间无进度。测试写入 artifacts/s4c/，不覆盖历史结果，不记录密钥或用户内容。

新增测试类名包含 ContentSyncV4，确保下列过滤器实际发现全部新增测试，其他测试项目或规模开关单独补跑。用本次改动后的二进制执行，核对跳过数量。

```powershell
dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --filter "FullyQualifiedName~ContentSyncV4|FullyQualifiedName~ContentPackV4|FullyQualifiedName~ContentSnapshotV4"
dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --filter "FullyQualifiedName~DiaryRemoteLayoutTests|FullyQualifiedName~DiarySnapshotTests|FullyQualifiedName~SyncPublishOrderTests|FullyQualifiedName~SyncShardedTests|FullyQualifiedName~SyncB4GateTests|FullyQualifiedName~WebDav|FullyQualifiedName~SyncManifestAndMergeCoreTests"
dotnet test Shiguang.Sync.Tests/Shiguang.Sync.Tests.csproj -c Release
dotnet build Shiguang.Core/Shiguang.Core.csproj -c Release
dotnet build Shiguang.Desktop/Shiguang.Desktop.csproj -c Release
git diff --check
git status --short
```

更新 docs/modules/sync-engine.md 并生成 docs/sync-content-v4-s4c-report.md。汇报生产入口、修改文件、每项验收对应的真实测试名和结果、故障命中证据、修复与复测、性能数据、未验证边界及是否可进入 S4-D。未跑或失败的项目如实标记，不能以测试总数代替场景证据。只有完整引擎和上述验收均完成才宣告 S4-C 完成。

全程不启用 V4 默认同步，不迁移现有库，不修改真实 library.json，不接触真实云端或用户数据库，不删除权威对象，不改记账和保险库协议。保留 S4-D 的 10k/100k、平均 10/30/50 KiB 混合内容矩阵与 S5 真机迁移验收。仅在完成整个 S4-C 后停止，不自动上线。
