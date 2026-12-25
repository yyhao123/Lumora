# 时光下一代 V4 内容同步引擎 S4-C 交付报告（C1 + C2 + C3）

- **交付日期**：2026-12-25
- **状态**：**已完成并验证（未启用 V4 默认同步，未迁移旧库，未触及真实用户数据库与云端）**
- **依据任务文档**：`docs/sync-prompts/S4-C-complete.md`
- **对应规范**：`docs/modules/content-sync-protocol.md`、`docs/modules/content-sync-acceptance.md`

---

## 1. 完整同步引擎架构及实际运行流程

本次将 S4-C1（增量清单）、S4-C2（SQLite 持久化与断点恢复）和 S4-C3（`ContentSyncEngineV4` 完整状态机与 S4-B 接入）合并为一个连续交付，形成可独立运行的完整 V4 内容同步子系统：

1. **前置校验与上下文串行化**：检查 `IDiaryEncryptionSession.IsUnlocked`、`BindingGeneration`、明文行门控（`CountPlaintextRowsAsync == 0`）、远端 `library.json`（`format = "shiguang-content-sync"`, `schemaVersion = 4`）及密钥指纹。按 `ContextKey = SHA256(ServerBindingFingerprint | LibraryId | KeyFingerprint)` 获取进程内 `SemaphoreSlim` 串行锁。
2. **崩溃恢复与未决意图对账**：将遗留 `downloading` 待办重置为 `pending`；读取本机未确认 `SyncCommitIntents` 并按规范 §10.1 执行远端根对账（前驱重放、目标补记、更新根证明包含、分叉/消失/篡改停止）。
3. **设备发现与零反序列化空转快路径**：列举 `content/v4/manifests/roots/`，验证已知设备完整性、根回滚及同修订分叉，同时统计跨设备 `maxObservedPublishSeq`。当无变更设备、无待办、无本地脏项且无未决意图时，直接返回 `NoChange`（`DescriptorsDeserialized == 0`, `FullMergesExecuted == 0`）。
4. **增量清单接收（网络期间不持 SQLite 写事务）**：
   - 新 `baseGeneration` 完整下载校验后再用短事务替换并计算消失候选差集（消失 ≠ 删除）。
   - 增量批次严格连续校验（拒绝缺口），逐批原子写入候选、待办及 `ObservedDeltaSeq`（含空批次哨兵）。
5. **待办队列落库与连续水位推进**：按有界批次读取 `SyncPendingApplies`，按 `(ObjectType, ObjectId)` 定向索引查询候选，复用 `SyncMergeCore.ReduceCandidates` 与墓碑终态规则；拉取量达到阈值（16 条）时探测可丢弃分桶快照，其余经 `ContentPackStoreV4.ReadObjectsStreamingAsync` 按包去重流式读取；写入前复核本地版本（避免迟到回调覆盖本地新编辑）与绑定代次；完成每项后仅沿连续已完成 `deltaSeq` 推进 `AppliedDeltaSeq`。
6. **本地脏项发布与条件确认**：
   - 软阈值（64 批 / 4 MiB）标记 `NeedsDeferredBaseRefresh` 并继续允许发布。
   - 硬上限（128 批 / 8 MiB）在禁止自动刷新时保留本地编辑与 `Dirty=1` 并返回 `NeedsBaseRefresh`；允许自动刷新时构建新代次基础清单。
   - 首次多对象上传走 `SGPACK01` 批量正文包，日常编辑走 `e-{sha}.bin` 独立文件。
   - 将确切加密/序列化字节写入 `no-backup/sync-staging/{contextKey}/` 并持久化 `SyncCommitIntents` 后再发清单请求；最后复核前驱根、上传根并回读校验；通过 `MarkSyncedAsync` 执行条件确认（提交期间再次编辑则保留新版本与 `Dirty=1`）。
7. **可跳过快照维护**：增量提交后以 `winnersAreComplete: false` 调用 `ContentSnapshotV4Store.PublishSnapshotAsync`，快照失败不影响权威提交或业务水位。

---

## 2. 新增与修改的生产代码文件

| 文件 | 层级 | 职责 |
| --- | --- | --- |
| `Shiguang.Core/Sync/ManifestDeltaV4.cs` | Core（新增） | V4 路径校验、`library.json`/根/基础/增量 DTO、确定性序列化、HMAC 域分离签名与验签、`IManifestDeltaTransport` / `ManifestDeltaTransportV4` |
| `Shiguang.Core/Sync/SyncV4LocalStore.cs` | Core（新增） | `SyncV4ContextKey`、`ISyncV4LocalStore` 及相关持久化记录模型 |
| `Shiguang.Core/Sync/ContentSyncEngineV4.cs` | Core（新增） | 完整 `ContentSyncEngineV4` 状态机、提交意图对账、读写分离水位、流式拉取、条件确认与快照维护接入 |
| `Shiguang.Infrastructure/Data/SqliteSyncV4Store.cs` | Infrastructure（新增） | 5 张 V4 表与索引幂等建表、短事务替换/入队/水位推进、`SqliteContentSnapshotV4StateStore` 适配器 |
| `Shiguang.Core/Sync/SyncJsonContext.cs` | Core（修改） | 注册 V4 清单与意图 DTO 的源生成 JSON 元数据（保持零反射/零裁剪警告） |

新增测试文件（全部位于 `Shiguang.Tests/ContentV4/`，类名均包含 `ContentSyncV4`）：
- `ContentSyncV4TestHarness.cs`
- `ContentSyncV4EndToEndTests.cs`
- `ContentSyncV4RecoveryAndFaultTests.cs`
- `ContentSyncV4ConcurrencyAndScaleTests.cs`

---

## 3. SQLite 数据结构及持久化机制

仅在隔离 V4 路径调用 `EnsureSchemaAsync` 时幂等创建以下 5 张表，全部以 `ContextKey` 隔离；复用既有 `SyncState`、`SyncTombstones`、`SyncMeta`：

1. `SyncRemoteDevices`：PK `(ContextKey, DeviceId)`，分离保存 `ObservedRootRev / ObservedRootSha256 / ObservedDeltaSeq` 与 `AppliedRootRev / AppliedBaseGen / AppliedDeltaSeq`。
2. `SyncRemoteCandidates`：PK `(ContextKey, DeviceId, ObjectType, ObjectId)`，建有 `(ContextKey, ObjectType, ObjectId)` 与 `(ContextKey, DeviceId, BaseGen)` 索引，支持单 ID 定向查询与基线差集替换。
3. `SyncPendingApplies`：PK `(ContextKey, DeviceId, ObjectType, ObjectId, SourceDeltaSeq)`，建有 `(ContextKey, Status, SourceDeltaSeq)` 与 `(ContextKey, DeviceId, SourceDeltaSeq, Status)` 索引，支持空批次哨兵（`__batch__/__empty__`）、崩溃重启恢复（`downloading → pending`）及连续水位推进。
4. `SyncCommitIntents`：PK `(ContextKey, IntentId)`，记录前驱/目标修订与摘要、确切提交版本列表及 `no-backup/sync-staging/{contextKey}/` 暂存文件路径。
5. `SyncSnapshotState`：PK `(ContextKey, DeviceId)`，持久化分桶快照根与跨轮次压实状态。

---

## 4. 增量同步、断点续传及提交对账实现

- **五类序号严格区分**：`publishSeq`（全局内容仲裁序，取跨设备 `maxObservedPublishSeq + 1`）、`rootRevision`（每设备根防回滚/分叉）、`deltaSeq`（每设备连续增量链）、`baseGeneration`（基础清单代次）、`snapGeneration`（可丢弃快照代次）。
- **部分接收续传（F-15）**：每收到一批 delta 即原子推进 `ObservedDeltaSeq`；仅当收到该根最后一批 delta 时才更新 `ObservedRootRev/Sha`。只要 `remote.LastDeltaSeq > local.ObservedDeltaSeq`，即使远端根完全不变也会在重启后补收剩余批次。
- **不跳批应用水位（F-16）**：`CompletePendingAndAdvanceWatermarkAsync` 在同一 SQLite 事务内标 `done` 并查询 `MIN(SourceDeltaSeq)`（限定 `pending`/`downloading`），保证后序批次先完成时绝不跳过前序未完成批次。
- **可重放提交对账（F-05/F-06）**：首次清单 PUT 前写暂存文件并持久化意图。重启时若远端等于目标摘要直接补记确认；若等于前驱则原字节重放；若更新根包含目标 delta/base 则补记；若更新根无法证明包含或同修订不同摘要则 `IntegrityStopped`。

---

## 5. 多设备同步与故障注入测试结果

所有测试在独立临时目录、真实 SQLite 文件数据库、真实 `DiaryEncryptionSession` 与模拟 WebDAV 上执行，重启测试均销毁旧实例并从磁盘重新打开数据库：

- `Shiguang.Tests`（V4 全集：`ContentSyncV4|ContentPackV4|ContentSnapshotV4`）：**51 通过 / 0 失败 / 0 跳过**（57 s）
- `Shiguang.Tests`（V1–V3 回归）：**145 通过 / 0 失败 / 0 跳过**（42 s）
- `Shiguang.Sync.Tests`：**11 通过 / 0 失败 / 0 跳过**（106 ms）
- `Shiguang.Core` / `Shiguang.Infrastructure` / `Shiguang.App` / `Shiguang.Desktop` Release 构建：**0 警告 / 0 错误**

---

## 6. 验收要求与真实测试证据映射

| 验收项 | 测试用例 | 结果 |
| --- | --- | --- |
| 三端收发/修改/冷恢复/空转零重传 | `ContentSyncV4EndToEndTests.PhoneWritesThree_PcRestoresAndEdits_PhoneGetsAllEdits_AndThirdDeviceColdRestores` | 通过 |
| 离线并发新增均保留 | `ContentSyncV4EndToEndTests.OfflineConcurrentAdds_BothPreservedRegardlessOfOrder` | 通过 |
| 同 ID 并发修改三端收敛 | `ContentSyncV4EndToEndTests.ConcurrentEditSameId_ConvergesDeterministicallyAcrossThreeDevices` | 通过 |
| 软删除与墓碑优先于离线编辑 | `ContentSyncV4EndToEndTests.SoftDeleteAndPermanentTombstone_TombstoneWinsOverOfflineEdit` | 通过 |
| 长正文（>8 MiB）走独立文件 | `ContentSyncV4EndToEndTests.LongBodyEntry_ExceedsPackLimit_UsesStandaloneEntryPath` | 通过 |
| F-01 十万条元数据热/冷空转与索引计划 | `ContentSyncV4ConcurrencyAndScaleTests.F01_HundredThousandRows_HotAndColdIdle_ZeroDeserialization_AndSingleEditIndexPlan` | 通过 |
| F-05 / F-06 意图重放与根写响应丢失 | `ContentSyncV4RecoveryAndFaultTests.F05_F06_IntentReplayAndLostRootResponse_NeverDuplicatesVersion` | 通过 |
| F-07 提交期间再次编辑保留 Dirty 与 v2 | `ContentSyncV4RecoveryAndFaultTests.F07_MidCommitLocalEdit_PreservesDirtyAndNewVersion` | 通过 |
| F-08 / F-09 回滚与同修订分叉拦截 | `ContentSyncV4RecoveryAndFaultTests.F08_F09_RollbackAndForkAndGap_StopWithIntegrityStopped` | 通过 |
| F-15 根不变时部分接收重启续传 | `ContentSyncV4RecoveryAndFaultTests.F15_PartialDeltaReceipt_RootUnchanged_RestartFinishesRemainingDeltas` | 通过 |
| F-15 / F-16 连续水位不跳过未完成批次 | `ContentSyncV4RecoveryAndFaultTests.F15_F16_ContiguousAppliedWatermark_NeverSkipsIncompleteEarlierBatch` | 通过 |
| F-18 锁定/换绑/429 拦截与恢复 | `ContentSyncV4RecoveryAndFaultTests.F18_LockedOrStaleBindingOr429_DoesNotCorruptState_AndResumes` | 通过 |
| F-19 / F-20 64/65/127/128/129 软硬阈值 | `ContentSyncV4RecoveryAndFaultTests.F19_F20_SoftAndHardDeltaThresholds_PreserveEditsAndRefresh` | 通过 |
| S4-B 锁屏障/取消重试/跨上下文独立 | `ContentSyncV4ConcurrencyAndScaleTests.ContentSnapshotV4_ContextLockBarrier_BlocksSameContext_CancelAndRetry_OtherContextIndependent` | 通过 |
| S4-B 外部替换 head 与响应丢失回读不符 | `ContentSyncV4ConcurrencyAndScaleTests.ContentSnapshotV4_ExternalHeadReplacementDuringPublish_AndLostResponseReadBackMismatch` | 通过 |
| 千条真实加密多设备同步与重启恢复 | `ContentSyncV4ConcurrencyAndScaleTests.ThousandEncryptedEntries_MultiDeviceSyncAndRestartRecovery_WritesTelemetry` | 通过 |
| F-10 / F-23～F-26（复用 S4-B） | `ContentPackV4Tests.*`、`ContentSnapshotV4Tests.*`、`ContentPackV4AndSnapshotV4ReviewTests.*`、`ContentSnapshotV4FinalCloseoutTests.*` | 全部通过 |

---

## 7. 开发过程中主动发现并修复的问题

1. **`SqliteContentSnapshotV4StateStore.LoadCoverage` 漏填上下文指纹**：在返回 `ContentSnapshotCoverageStateV4` 时未回填 `BindingFingerprint` 与 `KeyFingerprint`，会导致 `ContentSnapshotV4Store.LoadTrustedCoverage()` 将其判为无效。已修正接口与适配器签名，严格传入并回填这两个字段。
2. **跨设备 `publishSeq` 仅取本机根最大值**：`PublishLocalBatchAsync` 初版只读取 `ownRemoteRoot.MaxPublishSeq`，导致新加入设备在未拉取前可能给并发编辑分配更小或重复的 `publishSeq`。已改为在 Step 2 发现远端根时同步统计跨设备 `maxObservedPublishSeq`，确保新编辑严格取 `maxObservedPublishSeq + 1`。
3. **测试夹具多设备密钥隔离校验生效**：初版 `V4TestDevice.CreateAsync` 对多台设备各自调用 `SetupAsync()` 生成随机 `DiaryKey`，被引擎正确拦截在 `Key fingerprint mismatch`。已增加 `joinFrom:` 复制 `DiaryEncryptionMeta` 并用共享密码解锁，真实模拟多设备加入。
4. **并发编辑收敛测试补齐对称同步轮次**：验证了 `devA` / `devB` 离线并发编辑后均需完成交换同步才能全部收敛到同一胜者。

---

## 8. 十万条空转与千条真实加密同步实测

- **F-01（100,000 条真实 SQLite 元数据，批量播种）**：
  - 热空转：`NoChange`，`DescriptorsDeserialized = 0`，`FullMergesExecuted = 0`。
  - 关闭重开冷空转：`NoChange`，`DescriptorsDeserialized = 0`，`FullMergesExecuted = 0`。
  - 单 ID 查询计划：`SEARCH` 命中索引，无 `SCAN SyncRemoteCandidates`。
- **1,000 条真实加密日记多设备同步**（遥测产物：`artifacts/s4c/s4c-1k-sync-20261225-075053.json`）：
  - 手机首次推送：`pushMs = 4,328 ms`，`PUT = 3`（1 批 `SGPACK01` + 1 delta + 1 root），`GET = 5`，`UP = 1,306,127 B`。
  - 电脑冷恢复（含 4 轮分批拉取）：`pullMs = 10,615 ms`，`GET = 12`，`PUT = 0`，`DOWN = 3,048,319 B`，重启后 `idleOutcome = NoChange`、`idleDescriptorsDeserialized = 0`。
  - 进程托管内存快照：`22,498,416 B`（约 21.5 MiB）。

---

## 9. 现有功能兼容性及回归测试结果

- 未修改任何 V1–V3 同步路径、默认启动流程、数据库默认迁移、`accounting/v2/` 或 `vault/v1/`。
- V1–V3 回归测试套件 `145/145` 通过，`Shiguang.Sync.Tests` `11/11` 通过。
- `git diff --check` 无格式或空白错误。

---

## 10. 剩余风险与尚未验证的技术边界

1. 无条件 WebDAV 的最终 `GET` 与 `PUT` 之间在跨进程/跨设备极端竞态下仍无原子条件锁（受协议最小能力约束，依赖 `rootRevision` 与回读对账拦截分叉）。
2. 本次 100k 测试覆盖的是元数据空转与索引计划，千条测试覆盖的是真实加密端到端同步；完整的 **10k/100k × 平均 10/30/50 KiB 混合内容矩阵**按计划留待 S4-D 执行。
3. 坚果云真机双/三端联调、旧客户端实测拦截与 V3→V4 分阶段迁移向导留待 S5 执行。

---

## 11. 是否满足进入 S4-D 完整规模验收的条件

**满足。** `ContentSyncEngineV4` 已具备完整的增量清单、SQLite 持久化、断点续传、提交对账、并发锁保护、S4-B 组件复用及回归验证证据，可以进入 S4-D 完整规模性能与混合内容矩阵验收阶段。
