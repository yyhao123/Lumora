# 时光 V4 内容同步引擎 S5-A 交付报告

- **交付日期**：2026-12-25
- **基线提交**：`2fa8b78`（保留全部 S4-D 实现与原始产物，已将 `artifacts/s4d-50k/` 备份至 `artifacts/s5a/s4d-50k-baseline/`）
- **本轮产物目录**：`artifacts/s5a/`（含 `s4d-10k-10kib.json`、`s4d-50k-daily.json`、`s4d-512-and-100day.json`、`progress.jsonl`）
- **状态**：**S5-A 全部核心目标达成，具备进入 S5-B 隔离真机测试的条件（未连接真实坚果云、未读取真实凭据、未修改正式库、未启用 V4 默认同步、未自动进入 S5-B）**

---

## 一、实际完成的生产代码修改

1. **首次远端写入前的持久化提交意图（`SyncV4LocalStore.cs`、`SqliteSyncV4Store.cs`、`ContentSyncEngineV4.cs`）**
   - 新增 `SyncV4IntentStatus.Preparing`（首次附件/正文 PUT 前落盘）与 `SyncV4IntentStatus.BodiesUploaded`（正文回读确认后、生成清单前）。
   - `SyncCommitIntents` 表幂等增加 `PhaseJson` 列（兼容已有 V4 测试库，不影响默认旧库），`SaveCommitIntentAsync` 支持同一 `IntentId` 从 `Preparing → BodiesUploaded → Prepared → DeltaUploaded → RootPublished → Acked` 连续推进。
   - 在首次附件/正文 PUT 前通过原子 `.tmp + Move` 落盘暂存密文文件，**绝不**虚构 `loc` 或根哈希。
   - 重启对账区分预清单阶段（不误清 `Dirty`、安全清理暂存并重新规划未完成项）与已发布根阶段（回读确认零重传补记）。
   - 阶段元数据使用 `Utf8JsonWriter` 序列化，**零反射、零 AOT/裁剪警告**。

2. **修复附件缺失与未完成任务误报同步成功（`ContentSyncEngineV4.cs`）**
   - 新增 `ContentSyncV4Outcome.PartialCompleted`、`ContentSyncV4Result.IsFullSuccess`、`ContentSyncV4Metrics.MissingAttachmentFileCount` / `RemainingDirtyCount` / `PendingApplyCount` / `BytesUploaded` / `BytesDownloaded`。
   - 仅当 `SkippedMissingAttachmentObjects == 0`、`SkippedOversizedObjects == 0`、`RemainingDirtyCount == 0`、`PendingApplyCount == 0` 时才判定 `IsFullSuccess = true`。
   - 缺失附件的条目被安全隔离（保持 `Dirty=1`），同批健康条目继续正常上传；多批次冷恢复中间轮次如实返回 `PartialCompleted`。

3. **WebDAV 重复目录创建消除与 404/409 自愈（`ContentPackV4Codec.cs`、`ManifestDeltaV4.cs`、`ContentSyncEngineV4.cs`）**
   - 新增线程安全的 `WebDavCollectionCache`（按绑定键隔离，合并并发首建 `MKCOL`，支持按前缀失效）。
   - 在 `ContentPackStoreV4`、`ManifestDeltaTransportV4` 与附件上传间共享同一个缓存实例；`PUT` 遇 `404`/`409` 时自动失效前缀并有限重ensure一次后重试，**不吞** `401`/`403`/`429`/网络错误，**保留**全部回读校验与验签。

4. **应用设置页接入与严格数据隔离（新增 `Shiguang.App/Services/V4TestSyncService.cs`、`Shiguang.App/ViewModels/SyncSettingsViewModel.V4Test.cs`，微调 `Shiguang.App/Views/SyncSettingsView.axaml`）**
   - 新增 `ScopedV4TestWebDavClient` 路径沙箱，强制拦截 `..`、绝对 URI 及 `shiguang-sync`/`accounting`/`vault` 等正式目录，所有请求（含 `library.json`、附件、包、清单、快照）均限定在独立测试根内。
   - **默认关闭**（`IsTestModeEnabled = false`）；打开设置页或切换开关**不会**自动建库、探测或上传。
   - 接入真实 `ContentSyncEngineV4.ProgressCallback`，合并高频通知，展示阶段、已处理/剩余项、上下行流量、重试等待、上次全部成功时间、缺失附件提示（如「还有 1 个附件未上传，补回文件后可重试」），总量未知时不编造百分比或 ETA。
   - 支持手动开始、取消、继续/重试，单飞防重复点击，锁定/换绑/离页后忽略旧回调；关闭测试模式保留可恢复状态且不影响正式同步。
   - 拒绝陌生非空测试目录或旧库标记，保护现有云端数据。

---

## 二、性能优化前后对比（实测数据）

| 典型场景 | S4-D 历史基线 | S5-A 最终实测 | 优化目标 | 达标情况 |
| --- | ---: | ---: | ---: | --- |
| **1 万篇首次上传** | 502 次，虚拟等待 30 分钟 | **190 次**（`PUT=80, GET=101, LIST=1, MKCOL=8, HEAD=0`），**0 分钟等待** | ≤300 次 | **达标（-62.2%）** |
| **1 万篇新设备冷恢复** | 143 次 | **143 次**（`GET=102, LIST=41, PUT=0`），**0 分钟等待** | ≤200 次 | **达标** |
| **5 万篇库热/冷重开空转** | 3 次 | **3 次**，587 B，`0` 反序列化 | ≤3 次 | **达标** |
| **5 万篇库热会话单篇修改 / 软删** | 22 次 | **10 次**（首轮冷缓存 `add_1` 为 19 次） | ≤12 次 | **达标（-54.5%）** |
| **5 万篇库批量新增/编辑 100 篇** | 22 次 | **11 次 / 10 次** | — | **远超预期** |
| **对端接收 1 篇** | 6 次 | **6 次**，4,158 B，`Deser=1` | ≤6 次 | **达标** |

### 1 万篇换机性能明细（`artifacts/s5a/s4d-10k-10kib.json`）
- 样本：10,000 篇混合长短中文/Markdown，平均 UTF-8 正文 **10,251.7 B**（总计 **102,516,622 B**），真实 AES-256-GCM 加密。
- 上传：本地耗时 `49,523 ms`，40 个正文包 + 20 个 delta 批，上行 `158,386,618 B`，工作集 `179.4 MB`。
- 冷恢复：本地耗时 `85,223 ms`（21 轮），下行 `158,456,337 B`，工作集 `149.8 MB`，**10,000 篇逐 ID 标题与解密正文 SHA-256 全部一致**。
- 网络传输估算（仅作参考，非真机速度）：10 Mbps / 80 ms RTT 约 `129.63 s`；50 Mbps / 30 ms RTT 约 `26.43 s`。

### 5 万篇日常增量性能与真正编辑 100 篇旧记录（`artifacts/s5a/s4d-50k-daily.json`）
- 50,000 篇真实加密夹具仅用于日常增量基准，不计作 5 万篇全量上传/冷恢复。
- `1k` 与 `50k` 的请求数与 V4 SQL 查询数**完全一致**（真正的 `O(1)` 增量成本）。
- `edit_100_existing`（真正修改已同步的 100 篇旧记录）：仅 **10 次请求**、`566 ms`、本地总行数前后一致（**无额外新增**），对端拉取后 **100/100 标题与解密正文全部匹配**。

### 512 轮自然增长 & 100 天三端模拟（`artifacts/s5a/s4d-512-and-100day.json`）
- 512 轮自然增长：`39,363 ms`，发布 **4 次快照**（128/256/384/512），冷恢复 **512/512（100%）快照命中**，149 次请求，1.45 MB。
- 100 天三端模拟：`11,527 ms`，101 条记录、10 次同篇并发冲突、4 次软删除，**三端最终 100% 收敛一致**。

---

## 三、断点恢复、附件安全与界面隔离验证

- `ContentSyncV4S5ATests`：**5/5 通过**
  - `PreUploadIntent_PersistedBeforeFirstDataPut_AndRecoversAcrossStages`：验证首次附件/正文 PUT 前即持久化 `Preparing` 意图（`RootSha256 == ""`），在 `before_first_data_put`、`after_attachment_uploaded`、`after_body_readback_before_delta` 中断并重开 SQLite 后均可恢复收敛，对端解密一致。
  - `ChildProcessCrash_ReconcilesPersistedIntentAndConverges`：拉起独立子进程在 `after_root_published_before_ack` 触发 `Environment.Exit(42)`，父进程重开同一 SQLite 文件与磁盘 WebDAV 后成功对账并清除全部待办与 `Dirty`。
  - `MixedHealthyAndMissingAttachment_ReportsPartialCompleted_NotSuccess`：健康与缺失混合时，健康条目正常同步到对端，缺失条目保持 `Dirty=1`，返回 `PartialCompleted` 且 `IsFullSuccess == false`；补回文件后重试转为 `Completed` 且对端完整拉取。
  - `WebDavCollectionCache_ReusesDirectories_AndRecoversOn404`：重复目录零新增 `MKCOL`；模拟 `404` 后自动失效前缀、重建并完成上传回读。
  - `V4TestSyncService_Isolation_PathJail_And_SettingsViewModel_EndToEnd`：验证路径沙箱拦截越界与正式目录，验证默认关闭、开启零请求、通过 `SyncSettingsViewModel.StartV4TestSyncCommand` 驱动完整同步、拒绝陌生非空目录、退出测试模式保留可恢复状态。
- `ContentSyncV4S4DFaultAndBudgetTests`：**4/4 通过**（含虚拟时钟滚动 500/30m 跨窗续传、429 退避重试、64 小包压实、128 delta 硬上限）。

---

## 四、回归测试与构建结果

- `Shiguang.Sync.Tests`：**11 通过 / 0 失败 / 0 跳过**
- `Shiguang.Tests`（V4 全集，含 1k/10k/50k/512/S5-A 全部用例）：**68 通过 / 0 失败 / 0 跳过**（65 回归 + 3 规模）
- `Shiguang.Tests`（旧协议、记账、保险库、WebDAV 回归）：**177 通过 / 2 失败 / 0 跳过**
  - 2 个失败用例经独立复跑确认为既有基线问题（本轮未修改任何 V1–V3 引擎或准备逻辑）：
    1. `SyncEngineB2ExtraTests.Baseline_ProgressAndCancelResume`（期望 6 个对象，实际 7 个，系既有默认目录对象加入基线所致）
    2. `SyncEngineB2Tests.WritePaths_EntryCategoryTagAttachmentTemplateSettingBookPointer_SyncToOtherDevice`（二次同步回声抑制期望 `NoChange`，实际 `Completed`）
- `Shiguang.Desktop` Release 构建：**0 警告 / 0 错误**
- Android 工具链检查：`dotnet workload list` 确认已安装 `android 36.1.118/10.0.100`（未执行真机安装或联网测试）。
- `git diff --check`：**无格式问题**。

---

## 五、入口说明、风险与 S5-B 准入结论

- **如何开启/关闭 V4 测试模式**：测试构建下进入 **设置 → 同步设置**，底部可见 **「V4 测试同步（独立隔离）」** 卡片，默认关闭；手动拨开开关后点击「开始测试同步」才会连接独立空测试目录；拨回关闭即恢复原有 UI 并保留可恢复测试状态。
- **未验证与保留待验证项**：坚果云真机双/三端并发、真实弱网/限流、Android 真机安装包运行、旧客户端拦截实测、V3→V4 正式迁移与上线。
- **S5-B 准入判断**：**可以进入 S5-B 隔离真机测试。** 本轮未发现数据丢失、误报成功、无法恢复或测试目录越界漏洞。请严格按照 [sync-content-v4-s5b-checklist.md](sync-content-v4-s5b-checklist.md) 使用全新空测试目录和合成日记进行验证。**本轮在此停止，未连接真实坚果云，未进入 S5-B。**
