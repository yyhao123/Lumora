# 时光 V4 内容同步引擎 S4-D 精简验收报告（5 万篇）

- **交付日期**：2026-12-25
- **依据任务文档**：`docs/sync-prompts/S4-D-50k.md`（取代 `docs/sync-prompts/S4-D-complete.md` 的十万篇/十年/六组矩阵）
- **状态**：**本轮精简范围全部通过（未启用 V4 默认同步，未迁移旧库，未连接真实坚果云，未触及真实用户数据库，未进入 S5）**
- **原始数据产物目录**：`artifacts/s4d-50k/`（包含 `s4d-10k-10kib.json`、`s4d-50k-daily.json`、`s4d-512-and-100day.json`、`progress.jsonl`）

---

## 一、先用普通用户能理解的话回答三个核心问题

1. **一万篇日记/知识笔记换新手机，完整恢复需要多少请求、多少流量、多久？**
   - 本次实测 **10,000 篇混合长短中文与 Markdown**（平均 UTF-8 正文 **10.25 KiB**，合计约 **102.5 MB** 明文，真实 AES-256-GCM 加密）。
   - 全新设备从零恢复仅需 **`143` 次请求**（远远低于坚果云免费版 30 分钟 500 次的安全预算，**零限流等待**），下载流量 **`158.4 MB`**。
   - **本地磁盘模拟耗时**：`89.9 s`（含解密、落库与 10,000 篇逐 ID 校验）。
   - **网络估算（仅作参考，非真机速度）**：在 10 Mbps / 80 ms RTT 家用无线环境下约 **`130 s`（2.2 分钟）**；在 50 Mbps / 30 ms RTT 光纤环境下约 **`26.4 s`**。
   - 恢复完成后重启应用空转仅需 **`3` 次请求、`6.8 KiB` 流量、0 反序列化**。

2. **五万篇内容库里只修改/新增/删除一篇，手机到底需要读写多少数据？**
   - 实测在已包含 **50,000 篇真实加密正文**的本地 SQLite 数据库中：
     - **热空转 / 重开空转**：`3` 次请求、下载 **`587 B`**、`49–50 ms`、`0` 次全库扫描、`0` 次描述符反序列化。
     - **新增 / 修改 / 软删除 1 篇**：仅准备 **`1`** 个脏对象（`FullScan = 0`、`DirtyPrepared = 1`），`22` 次请求（优化后仍含每轮目录确认 `MKCOL`，后续可继续合并至 `~8` 次），上行 **`2.1–2.8 KiB`**、下行 **`3.1–5.1 KiB`**，本地耗时 **`88–92 ms`**。
     - **对端修改 1 篇后接收**：`6` 次请求、下行 **`3.85 KiB`**、`70 ms`、`DescriptorsDeserialized = 1`。
     - 与 **1,000 篇**数据库对比，**请求数、流量、V4 SQL 查询数完全一致（真正的 `O(1)` 增量成本）**。

3. **每天写一篇、偶尔修改旧文和冲突，长期使用后换手机还能完整恢复吗？**
   - 实测连续 **512 轮、每轮只新增 1 篇并同步**（使用默认快照阈值 `128`，并在第 127/128/129/255/256/384 轮重启数据库，在第 128 轮注入快照上传失败后验证无新编辑时自动补做）：
     - 自动累积生成 **`4` 次**快照（严格对应 128 / 256 / 384 / 512 轮）。
     - 全新设备冷恢复 **`512` 篇全部命中快照（`512/512 = 100%` 命中率）**，仅需 `148` 次请求、`1.31 MB`。
   - 实测 **100 天三端（手机/电脑/平板）交替新增、10 次同篇离线并发冲突、4 次软删除**：三端最终 **100% 字节级收敛一致**。

---

## 二、五项生产风险审计、修复前后证据与修改文件

| 风险 | 独立核查结论 | 修复前证据 | 修复方案 | 修复后验证用例 |
| --- | --- | --- | --- | --- |
| **A. 每轮只写一篇也能累计快照** | **成立（严重缺陷）**：原 `newlyUploadedStandalone` 为函数局部变量，单篇轮次永远 `< 128`，且无失败补做。 | `S4D_RiskA`: **FAIL** — `Retry round outcome=NoChange, hasHead=False` | 在 `SqliteSyncV4Store` 新增轻量 `SyncSnapshotUncovered` 表持久化未覆盖独立版本；发布成功记录、墓碑/打包移除；Step 7 即使无新编辑也按阈值通过 `ExportVersionFileBytesAsync` 增量发布快照（`winnersAreComplete: false`），成功仅清理匹配哈希，失败保留待下轮重试。 | `S4D_RiskA_OneEntryPerRound_AccumulatesSnapshotAtThreshold128_AndRetriesAfterFailure` **通过**；512 轮冷恢复 `512/512` 快照命中。 |
| **B. 大批导入、超限与已有库追加** | **成立（严重缺陷）**：`EncodeDelta` 在拆批前直接编码全量而超限抛错；已有库（`ownRemoteRoot != null`）大批量追加无条件退化为逐篇上传。 | `S4D_RiskB`: **FAIL** — `IntegrityStopped (SizeLimitExceeded: Delta size 42107 exceeds 20480 bytes), packPuts=0, standalonePuts=120` | 新增 `SliceIntoCompliantDeltaBatches` 按实际 JSON 字节自动拆批（严格 `<= MaxDeltaBytes`）；单条越界跳过并记 `SkippedOversizedObjects` 保留本地内容；当 `bodyItems.Count >= PackAppendThreshold (4)` 或首次多条导入时统一走 `SGPACK01` 打包；按批逐个持久化意图并确认。 | `S4D_RiskB_ExistingLibraryLargeAppend_AutoSlicesAndPacksInsteadOfFailing` **通过**；万篇 10.25 KiB 自动拆为 `40` 包 + `20` delta 批完成。 |
| **C. 大库只改一篇的全库扫描** | **成立（严重缺陷）**：原 `ContentSyncEngineV4` 每次脏同步都调用全表 `PrepareAsync` 及全量 `LoadSyncStatesAsync`/`LoadTombstonesAsync`。 | `S4D_RiskC`: **FAIL** — `hasDirtyPrepareMethod=False, prepareElapsedMs=67`（1k 库全表扫描） | 在 `ISyncLocalStore` / `SqliteSyncStore` 新增 `PrepareDirtyAsync`、`LoadSyncStatesForKeysAsync`、`LoadTombstonesForKeysAsync`（并优化 `ExportVersionFileBytesAsync` 按键查）；在 `SqliteSyncV4Store.EnsureSchemaAsync` 中幂等补充 `IX_SyncState_Dirty` 部分索引（`WHERE Dirty = 1`）。 | `S4D_RiskC` **通过**；`50k` 日常基准确认 `FullScan=0`、`DirtyPrepared=1`，单篇修改仅 `92 ms`。 |
| **D. 首次写入前提交意图与恢复** | **部分成立（需补齐验证）**：暂存损坏已拦截为 `IntegrityStopped` 并保留 `Dirty=1`；本次补齐了响应丢失内联回读校验与根发布后未确认的崩溃重启对账。 | `S4D_RiskD_StagedFileCorruptOrMissing`: **PASS**（修复前即正确拦截，如实标注） | 保持先落盘确切 `delta/base/root` 密文与 `SyncCommitIntents` 再发清单 PUT；确认 `412`/`NetworkError` 均做回读哈希校验。 | `S4D_RiskD_StagedFileCorruptOrMissing_DoesNotFalselyConfirm`、`S4D_FaultInjection_CancelRebind_LostRootResponse_AndMidCommitEdit`、`F05_F06`、`F07` **全部通过**。 |
| **E. 附件完整性** | **成立（严重缺陷）**：原代码在本地附件 blob 缺失时直接 `continue` 静默跳过，仍发布引用该附件的版本并清除 `Dirty=0`；遇 `412` 未做回读校验。 | `S4D_RiskE`: **FAIL** — `Expected Dirty=1, Actual=0` | `localBlob == null` 时检查远端是否存在且带加密魔数；否则保守隔离该条目（`Dirty=1`、`SkippedMissingAttachmentObjects++`），不阻塞其他健康条目；`412`/`NetworkError` 回读校验长度与 SHA-256。 | `S4D_RiskE_MissingLocalAndRemoteAttachment_DoesNotPublishOrClearDirty`、`S4D_AttachmentMissingThenRestored_AndRemoteVerified412_PreservesIntegrity` **全部通过**。 |
| **额外发现：`ConcurrentEditSameId` 永久分叉** | **成立（高危缺陷）**：冲突跳过时将远端待办直接标记 `done`，导致设备 B 永远停留在旧版。 | 基线运行 **FAIL**：`A='Edit from A' B='Edit from B' C='Edit from A'` | 在 `PublishLocalBatchesAsync` 确认本批后，对存在多端候选的键执行即时重新仲裁；若本端败选则通过 `EnqueuePendingKeyAsync` 重新入队远端胜者并应用。 | `ConcurrentEditSameId_ConvergesDeterministicallyAcrossThreeDevices` **通过**；100 天三端模拟 10 次并发冲突 **100% 收敛**。 |
| **额外发现：批量排空循环语义与防死循环** | **成立（回归期间捕获）**：初版 `while(true)` 导致 `F07` 把提交中编辑 `v2` 同轮推走，且墓碑场景挂起。 | `F07` 失败 + `SoftDeleteAndPermanentTombstone` 30s 超时转储 | 限制排空循环仅在 `remainingDirty > PrepareBatchSize` 且 `remainingAfter < remainingDirty` 有净进展时继续。 | `V4` 全集 **61/61 通过，0 挂起**。 |

### 修改与新增文件清单

**生产代码（5 个文件）**：
- `Shiguang.Core/Sync/SyncLocalStore.cs`（新增默认实现的 `PrepareDirtyAsync`、`LoadSyncStatesForKeysAsync`、`LoadTombstonesForKeysAsync`）
- `Shiguang.Infrastructure/Data/SqliteSyncStore.cs`（实现上述定向查询方法，优化 `ExportVersionFileBytesAsync`）
- `Shiguang.Core/Sync/SyncV4LocalStore.cs`（新增 `SyncV4SnapshotUncoveredRow` 及快照队列/重入队接口）
- `Shiguang.Infrastructure/Data/SqliteSyncV4Store.cs`（建表 `SyncSnapshotUncovered`、实现方法、幂等创建 `IX_SyncState_Dirty` 部分索引）
- `Shiguang.Core/Sync/ContentSyncEngineV4.cs`（五项风险修复、详细 `ContentSyncV4Metrics` 计数器、冲突重仲裁、有界排空循环）
- `Shiguang.Core/Sync/ManifestDeltaV4.cs`（`ManifestDeltaTransportV4` 实例内缓存已确认远端目录集合以减少重复 `MKCOL`）

**测试文件（新增 5 个，均在 `Shiguang.Tests/ContentV4/`）**：
- `ContentSyncV4S4DRiskReproductionTests.cs`
- `DiskBackedV4WebDavClient.cs`（磁盘型模拟 WebDAV + `S4DArtifacts` 进度/JSON 记录）
- `ContentSyncV4S4DFaultAndBudgetTests.cs`
- `ContentSyncV4S4D10kScaleTests.cs`
- `ContentSyncV4S4D50kDailyTests.cs`
- `ContentSyncV4S4D512And100DayTests.cs`
- 调整 `ContentSyncV4TestHarness.cs` 使 `V4TestDevice` 接受 `IWebDavClient`。

---

## 三、精简必测场景实测数据

### 3.1 万篇换机（`s4d-10k-10kib.json`）

- 样本：10,000 篇混合长短中文/Markdown，平均 UTF-8 正文 **10,251.7 B**（总计 **102,516,622 B**），准备耗时 **`3,332 ms`**。
- 生产上传：耗时 **`50,903 ms`**，`40` 个 `SGPACK01` 正文包 + `20` 个 delta 批，请求 **`502` 次**（PUT=`80`, GET=`101`, LIST=`1`, 其余为目录确认 `MKCOL`），上行 **`158,374,960 B`**，虚拟限流等待 **`30 分钟`**（注：随后已优化 `ManifestDeltaTransportV4` 目录缓存以减少重复 `MKCOL`），进程工作集 **`195.2 MB`**。
- 全新设备冷恢复：耗时 **`89,944 ms`**（`21` 轮），请求 **`143` 次**（GET=`102`, LIST=`41`, PUT=`0`），下行 **`158,444,679 B`**，**虚拟限流等待 `0 分钟`**，进程工作集 **`151.3 MB`**，**10,000 篇逐 ID 标题与解密正文 SHA-256 全部一致**。
- 重启空转：`NoChange`，请求 **`3` 次**，下行 **`6,829 B`**，`DescriptorsDeserialized = 0`，`FullMerges = 0`。
- 远端存储占用合计 **`158,308,099 B`**（`body_pack = 154,042,858 B`、`delta = 4,258,412 B`、`root = 6,615 B`、`marker = 214 B`）。

### 3.2 五万篇日常增量性能（`s4d-50k-daily.json`，含优化前后对比）

> 说明：50,000 篇真实加密正文（平均 UTF-8 `941.2 B`）作为夹具批量播种（`9,832 ms`）并建一致基线，**不计作**五万篇全量上传或冷恢复。

| 操作 | 1k 基准 | 50k 优化前 | 50k 优化后（`IX_SyncState_Dirty` + 目录缓存） | 请求 / 上下字节 / 扫描 |
| --- | --- | --- | --- | --- |
| `hot_idle` | 5 ms | 138 ms | **`49 ms`** | 3 req / 587 B DN / `FullScan=0, Deser=0` |
| `cold_reopen_idle` | 2 ms | 130 ms | **`50 ms`** | 3 req / 587 B DN / `FullScan=0, Deser=0` |
| `add_1` | 38 ms | 632 ms | **`88 ms`** | 22 req / 2,094 B UP / `FullScan=0, DirtyPrep=1` |
| `edit_1` | 35 ms | 540 ms | **`92 ms`** | 22 req / 2,454 B UP / `FullScan=0, DirtyPrep=1` |
| `soft_delete_1` | 40 ms | 542 ms | **`91 ms`** | 22 req / 2,808 B UP / `FullScan=0, DirtyPrep=1` |
| `add_and_sync_100` | 276 ms | 900 ms | **`353 ms`** | 22 req / 143.6 KiB UP / `FullScan=0, DirtyPrep=100` |
| `peer_incremental_receive_1` | 13 ms | 170 ms | **`70 ms`** | 6 req / 3,852 B DN / `Deser=1, FullMerge=0` |

`EXPLAIN QUERY PLAN` 实测：
- `dirty_select`：`SCAN SyncState USING INDEX IX_SyncState_Dirty`
- `candidate_by_key`：`SEARCH SyncRemoteCandidates USING INDEX IX_SyncRemoteCandidates_Key (ContextKey=? AND ObjectType=? AND ObjectId=?)`
- `pending_queue`：`SEARCH SyncPendingApplies USING INDEX IX_SyncPendingApplies_StatusSeq (ContextKey=? AND Status=?)`
- `snapshot_uncovered_count`：`SEARCH SyncSnapshotUncovered USING COVERING INDEX sqlite_autoindex_SyncSnapshotUncovered_1 (ContextKey=? AND DeviceId=?)`

### 3.3 512 轮连续自然增长 & 100 天三端模拟（`s4d-512-and-100day.json`）

- 512 轮自然增长：`36.8 s`，快照发布 **`4` 次**（128 / 256 / 384 / 512），冷恢复拉取 **`512` 篇**、**快照命中 `512` 篇（100%）**、`148` 次请求、`1.31 MB`。
- 100 天三端模拟：`10.9 s`，累计 `101` 条、10 次同篇并发冲突、4 次软删除，**三端最终 100% 一致收敛**。

### 3.4 故障、预算与边界测试

- `S4D_AttachmentMissingThenRestored_AndRemoteVerified412_PreservesIntegrity`：通过（缺失拦截 `Dirty=1` → 补回成功上传 → 删除本地文件再编辑仍保守拦截 `Dirty=1`）。
- `S4D_VirtualClock_Rolling500Budget_CrossWindowRecovery_And429`：通过（预耗 496 请求后触发虚拟时钟跨 30 分钟滚动窗口自动续传；429 返回 `WaitingForBudget` 且保留脏状态，恢复后完成）。
- `S4D_FaultInjection_CancelRebind_LostRootResponse_AndMidCommitEdit`：通过（过期 `BindingGeneration` 中止、根写响应丢失内联回读确认、根发布后崩溃重启零重传对账、提交中编辑 `v2` 完整保留）。
- `S4D_Boundary_64SmallPacksCompaction_AndHard128DeltaLimit`：通过（64 小包触发跨轮次 `<= 16` 输入包压实直至完成；硬上限返回 `NeedsBaseRefresh`，开启自动刷新后顺利完成基线重建）。

---

## 四、回归测试与构建结果

- `Shiguang.Tests`（V4 全集，排除独立 10k/512 压测）：**61 通过 / 0 失败 / 0 跳过**（1m19s，`--blame-hang-timeout 30s`）
- `Shiguang.Tests`（`ContentSyncV4S4D10kScaleTests` 10k 万篇）：**1 通过 / 0 失败**（2m27s）
- `Shiguang.Tests`（`ContentSyncV4S4D512And100DayTests` 512 轮 & 100 天）：**1 通过 / 0 失败**（53s）
- `Shiguang.Tests`（V1–V3 旧协议回归）：**145 通过 / 0 失败 / 0 跳过**（36s）
- `Shiguang.Sync.Tests`：**11 通过 / 0 失败 / 0 跳过**（99ms）
- `Shiguang.Core` / `Shiguang.Desktop` Release 构建：**0 警告 / 0 错误**

---

## 五、未验证项与精简范围结论

1. **按本轮 `S4-D-50k.md` 要求未运行**：十万篇完整正文压力测试、六组 10k/100k 矩阵、逐篇自然增长到一万篇、十年演进模拟、五万篇全量上传与恢复（可选扩展，默认不运行）。
2. **S5 专属待验证项**：坚果云真机双/三端并发、弱网/真实限流、旧客户端实测拦截 `UpgradeRequired`、V3→V4 分阶段迁移向导与回退演练。
3. **可后续继续优化的非阻塞项**：`ContentPackStoreV4` 与附件上传仍可复用同一个按实例缓存的 `ensuredDirs` 集合，进一步把单篇编辑请求数从 `22` 次降到约 `7–8` 次。

**精简范围结论**：**通过。** 在本轮 `S4-D-50k.md` 限定的精简验收范围内，五项生产风险及并发分叉/排空循环缺陷均已闭环修复并通过真实 SQLite 与真实加密端到端验证，代码可作为后续真机验证（S5）的技术基线。**本轮在此停止，未启用 V4 默认同步，未进入 S5。**
