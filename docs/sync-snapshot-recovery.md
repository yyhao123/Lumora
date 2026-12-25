# S3-C D-Hybrid 混合存储累积快照修复与恢复验证报告

日期：2026-12-25  
分支：`feat/directories-ai-mcp`  
测试代码：`Shiguang.Tests/DiaryLayoutValidation/ValidationLayoutEngine.cs`、`Shiguang.Tests/DiaryLayoutValidation/DiarySnapshotRecoveryValidationTests.cs`  
原始数据目录：`artifacts/s3c-snapshot-recovery/`  
范围声明：**仅修复 D-Hybrid 混合存储测试原型的累积快照机制，未修改任何生产代码、正式协议、清单格式或真实数据库。**

---

## 一、核心结论（先回答三个关键问题）

1. **原来 9,829 次请求降到了多少？**
   - 从 50 篇逐篇自然增长至 **10,000 篇**（9,950 = 77 × 128 + 94，原设备完全离线，独立服务器副本 + 全新空客户端冷恢复）：
     - **修复前（S3-B）：`9,829 次`（预算等待 `570.0 分钟`，仅命中最后 128 篇，9,822 篇回退逐篇 GET）**
     - **修复后（S3-C）：`177 次`（`GET 175` + `PROPFIND 2`，预算等待 `0.0 分钟`，降低 `98.2%`）**
     - 实际达成 **`<= 200 次且零预算等待`** 的目标！
   - 实际快照覆盖率：9,950 条增量中 **`9,856` 条命中累积快照（`99.06%`）**，仅剩余未打包尾部 **`94` 条**走独立正文 GET；另有 `50` 篇基础内容打包在 **1 个基础包**内。

2. **快照缺失或损坏时会怎样？**
   - **单包损坏（@10,000，损坏第 39/77 个快照包）**：仅受影响的 128 条回退逐篇 GET，其余 **9,728 条继续命中快照**，总请求 **`305 次`（`0.0 分钟`等待）**，Oracle 全量核对通过。
   - **缺失 10 个包（@10,000，删除前 10 个快照包）**：受影响的 1,280 条回退逐篇 GET，其余 **8,576 条继续命中快照**，总请求 **`1,457 次`（`60.0 分钟`等待，10 个 404 失败计入统计）**，Oracle 全量核对通过。
   - **索引完全损坏/缺失（定向矩阵）**：自动放弃快照，回退至权威独立增量包，全部内容经 `ValidationOracle` 校验一致，**不丢失、不覆盖权威数据**。
   - **认证失败（401/403）、限流（429）与取消**：严格上抛，**禁止降级成海量逐篇 GET 请求风暴**。

3. **修复增加了多少维护流量？**
   - 万篇自然增长（77 次快照发布）的**快照维护总流量为 `240.00 MB`（`251,662,252` 字节）**：
     - 快照包上传 / 回读：`48.84 MB` / `48.84 MB`（`51,211,635` B × 2，与修复前相同，**旧包零重传**）
     - **新增累积索引 head 上传 / 回读**：`71.16 MB` / `71.16 MB`（`74,619,491` B × 2，共 **`142.32 MB`**）
   - 最终 `@10,000` 快照索引 head 单文件体积：**`1.824 MB`（`1,913,125` B）**，相比同期单机全量清单（`3.74 MB` / `3,917,809` B）仍小一半以上。
   - 对比同期全量清单累积上传/下载流量（总上传 **`18.84 GB`** / 总下载 **`37.51 GB`**），新增的累积快照索引维护流量仅占 **~0.38%（上传）/ ~0.19%（下载）**。

---

## 二、问题审查与修复方案

### 2.1 旧实现缺陷确认（复现证据）

在 `Shiguang.Tests/DiaryLayoutValidation/ValidationLayoutEngine.cs` 审查确认以下缺陷：

- `MaybeGenerateSnapshotAsync` 每次仅将当批新生成的 `packRefs` 写入 `SnapshotHeadDto.Packs`，丢弃了之前已封存且仍然有效的历史包引用。
- 覆盖状态完全依赖进程内 `_coveredDeltaHashes`，重启后无法从已验证索引重建；`ForkStateTo` 直接复制了内存集合，掩盖了重启漏洞。
- `VerifySnapshotHead` 仅校验 `Schema == 1`、`LibraryId` 和 `Hmac`，未校验 `DeviceId`、`Generation`、`KeyFingerprint`、字节大小上限、路径越界、重复包/重复条目 ID 及偏移越界。
- 发布后回读仅判断 `VerifySnapshotHead(rb.Content) is null`，未核对回读到的 `Revision`、`Generation` 及确切提交内容 SHA-256（旧 head 回读漏检）。
- `TryLoadFromSnapshotsAsync` 捕获了所有 `WebDavSyncException`（未区分 401/403/429），也未在跨设备 head 之间去重下载同一快照包，且未校验条目作者与 head 所有者一致。

**三批连续发布复现对比**（`artifacts/s3c-snapshot-recovery/repro-before-fix.json` vs `after-fix-3batch.json`，2 base + 3×4=12 deltas）：

| 指标 | 修复前 | 修复后 |
|---|---:|---:|
| 快照生成次数 (`snapGens`) | 3 | 3 |
| 服务端快照包总数 / 上传次数 | 3 / 3 | 3 / **3（零重传）** |
| head 修订 (`headRevision`) | 3 | 3 |
| head 引用包数 (`headPackRefCount`) | **1** | **3** |
| head 覆盖条目数 (`headItemCount`) | **4** | **12** |
| 冷恢复总请求 (`restoreTotalRequests`) | **15** | **9** |
| 快照命中 / 未命中 / 回退 GET | **4 / 8 / 8** | **12 / 0 / 0** |

### 2.2 核心修复措施

1. **每设备累积索引**：扩展 `SnapshotHeadDto` 增加 `generation` 与 `keyFingerprint`。每次发布时从已验证的上一版 head 出发，按当前权威胜出版本与作者设备筛选保留仍有效的历史包引用（**不可变旧包零重传**），再追加本轮新包并去重；部分失效包仅在索引内剔除失效条目，完全失效包退出索引（本轮不物理删除旧包）；基础包永不重复打包。
2. **重启覆盖重建**：移除进程内 `_coveredDeltaHashes`，改为 `ReconcileOwnSnapshotHeadAsync` 在启动/重启后从服务端读取并严格校验自身 head 来重建覆盖集合与修订号。稳态轮次直接复用已验证状态，不产生额外 GET。
3. **严格发布与回读协议**：先写新包并 GET 回读校验长度、SHA-256 与编解码结构；再签名写入 head 并 GET 回读校验 `Revision`、`Generation`、`DeviceId`、`LibraryId`、`KeyFingerprint` 及完整内容 SHA-256；校验通过后才推进本地 `_ownSnapshotRevision` 与 `_verifiedSnapshotHead`。
4. **安全读取与故障隔离**：校验 head/pack 大小上限、路径边界（禁止 `..` 与 `\`）、重复键、偏移/长度越界与作者一致性；跨设备相同包只下载一次；单包损坏仅回退受影响条目；401/403/429 与取消立即上抛。

---

## 三、自然增长实测结果（50 → 10,000 篇）

数据集：`Uniform10k`（种子 `20261225`，摘要 `d645b1fe2b7ef68f`），50 篇初始基础包 + 9,950 次逐篇同步，默认阈值 `128`，每包上限 `500`，强制正文/快照回读校验。  
进度日志：`artifacts/s3c-snapshot-recovery/natural-growth-progress.jsonl`（每 500 篇落盘，总耗时 `922 s` / `15.4 min`）。  
原始检查点：`artifacts/s3c-snapshot-recovery/natural-growth-summary.json`、`natural-growth-10k-checkpoints.json`。

### 3.1 检查点与故障场景对照

| 场景 | 修复前请求 (等待) | 修复后请求 (等待) | GET / PROPFIND | 命中 / 未命中 / 回退 | 下载总流量 | Oracle |
|---|---:|---:|---:|---|---:|---|
| **@1,000 正常冷恢复** | 829 (30.0m) | **67 (0.0m)** | 65 / 2 | 896 / 54 / 54 | 5.49 MB | 通过 |
| **@5,000 正常冷恢复** | 4,829 (270.0m) | **130 (0.0m)** | 128 / 2 | 4,864 / 86 / 86 | 27.55 MB | 通过 |
| **@10,000 正常冷恢复** | **9,829 (570.0m)** | **177 (0.0m)** | 175 / 2 | **9,856 / 94 / 94** | 55.13 MB | 通过 |
| **@10,000 损坏 1 个包** | 未测 | **305 (0.0m)** | 303 / 2 | 9,728 / 222 / 222 | 55.13 MB | 通过 |
| **@10,000 缺失 10 个包** | 未测 | **1,457 (60.0m)** | 1,455 / 2 | 8,576 / 1,374 / 1,374 | 55.13 MB | 通过 |

### 3.2 @10,000 正常冷恢复请求构成拆解（实测 `177 次`）

- `PROPFIND` 目录枚举：**`2 次`**（`manifests/`、`bootstrap/`）
- 根目录标记 `library.json`：**`1 次`**
- 权威清单 `phone.json`：**`1 次`**（`3.74 MB`）
- 快照索引 `phone-head.json`：**`1 次`**（`1.824 MB`）
- 累积快照包下载：**`77 次`**（覆盖 `9,856` 篇增量，`50.66 MB`）
- 初始基础包下载：**`1 次`**（覆盖 `50` 篇基础内容）
- 剩余未打包尾部独立正文 GET：**`94 次`**
- 合计：`2 + 1 + 1 + 1 + 77 + 1 + 94 = 177 次`（零失败、零重试、零预算等待）

### 3.3 @10,000 服务端存储与维护流量统计

| 项目 | 数值 |
|---|---:|
| 服务端文件总数 | `10,031`（1 基础包 + 9,950 增量 + 77 快照包 + 1 head + 1 清单 + 1 marker） |
| 服务端总占用 | `104.03 MB`（`109,083,245` B） |
| 权威正文占用（含基础与增量） | `49.63 MB`（`52,040,558` B） |
| 快照总占用（77 包 + 1.82 MB head） | `50.66 MB`（`53,124,760` B） |
| 全量清单占用 | `3.74 MB`（`3,917,809` B） |
| 累积快照包维护流量（UP + 回读） | `48.84 MB` + `48.84 MB` = `97.68 MB` |
| 累积快照索引维护流量（UP + 回读） | `71.16 MB` + `71.16 MB` = `142.32 MB` |
| 增长期全部请求数（含日常同步与快照） | `69,958` 次 |
| 增长期全部累计上传 / 下载 | `18.40 GB` / `36.63 GB`（绝大部分为每轮全量清单往返） |

---

## 四、定向回归与安全验证汇总

执行命令：
```powershell
dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --filter "FullyQualifiedName~DiarySnapshotRecoveryValidation|FullyQualifiedName~DiarySnapshotTests|FullyQualifiedName~SyncPublishOrderTests"
```
结果：**`36 / 36` 全部通过**（含 S3-B/生产既有 `DiarySnapshotTests` 21 项、`SyncPublishOrderTests` 6 项、新增 `DiarySnapshotRecoveryValidationTests` 9 项，其中重型增长测试未开启环境变量时跳过并在独立运行中单独执行通过）。

| 验证项 | 结果 |
|---|---|
| 三批连续发布累积与旧包零重传 | 通过（3/3 包保留，12/12 命中，9 次请求） |
| 阈值边界（`threshold - 1` / `=` / `+ 1`） | 通过（未满不生成，达到触发，超额累积） |
| 修改旧条目、软删除、永久删除、部分/完全失效包 | 通过（失效项剔除，旧包不重传不误删，完全失效退出索引） |
| 重启覆盖重建与旧版漏历史索引修复 | 通过（无内存状态重启对齐修订与覆盖，漏历史自动补齐重建） |
| 三设备交替使用 + 原作者离线 + 第四设备冷恢复 | 通过（11 命中 / 1 未覆盖尾部，Oracle 与作者归属一致） |
| 快照包上传中断 / head 写入前崩溃 / 响应丢失 / 回读旧 head / 回读后确认前崩溃 | 通过（均不破坏权威数据，不推进未确认修订，重启可对账） |
| head 严格校验（错库/错设备/错密钥指纹/代次 0/重复包/路径穿越/偏移越界/超限大小） | 通过（全部拒绝） |
| 401 认证失败与取消不降级为逐篇风暴 | 通过 |
| 快照缺失、单包损坏、全量损坏矩阵 | 通过（单包故障隔离，其余包继续命中） |

---

## 五、十万篇扩展性评估（实测编解码 + 算术估算）

数据来源：`artifacts/s3c-snapshot-recovery/scale-100k-index-codec.json`（明确区分**实测**与**估算**）：

| 指标 | 数值 | 数据来源 |
|---|---:|---|
| 规模 / 默认阈值 / 每包条数 | `100,000` 篇 / `128` / `128` | 设定 |
| 累积快照包数 / 覆盖条数 / 尾部 | **`781` 包** / `99,968` / `32` | 算术 |
| **head 索引体积** | **`20.44 MB`（`21,430,842` B）** | **真实编解码实测** |
| **序列化 + HMAC 签名耗时** | **`200.8 ms`** | **真实编解码实测** |
| **反序列化 + 完整校验耗时** | **`308.5 ms`** | **真实编解码实测** |
| 进程工作集 / 托管堆增量 | `303.0 MB` / `161.39 MB` | **实测** |
| 冷恢复预计请求数 | **`~819 次`**（超 500 预算） | **算术估算** |
| 冷恢复预计预算等待 | **`~30.0 分钟`** | **算术估算** |
| 781 次累积索引维护累计流量（UP+回读） | **`~15.59 GB`** | **算术估算**（三角求和） |

**瓶颈结论（重要）**：
1. 在 `threshold = 128` 下逐篇自然增长至 10 万篇时，**快照包本身达到 `781` 个**，仅下载快照包就必然突破 500 次预算窗口（预计 `~819 次`，等待 30 分钟）。只放大 `MaxSnapshotEntries` 而维持 128 触发阈值无法减少历史包数。
2. **索引累积写入是二次方增长 $O(N^2)$**：1 万篇时 head `1.82 MB`、累积维护 `142 MB`；10 万篇时 head `20.44 MB`、累积维护估算达 **`15.59 GB`**。
3. **更大的系统瓶颈仍是全量权威清单**：1 万篇增长期内全量清单累计上传 `18.40 GB`、下载 `36.63 GB`（比累积快照索引维护高出 2 个数量级以上）。

---

## 六、剩余问题与技术风险

1. **过滤器命名备注**：本次测试类名为 `DiarySnapshotRecoveryValidationTests`，因此重型测试单独运行命令实际使用了 `--filter "FullyQualifiedName~DiarySnapshotRecoveryValidationTests.NaturalGrowth"`（原提示词模板省略了 `Tests` 后缀）。
2. **十万篇下 781 个快照包与 20.44 MB 索引**：当前单文件累积 head 在 10 万篇时仍可编解码（`< 64 MB` 上限），但 781 个包冷恢复超过 500 预算、且二次方索引维护流量较高，未来若要支持十万篇冷恢复需考虑周期性快照压实（compaction）或分片索引（本阶段未改动）。
3. **旧快照包未做物理回收**：完全失效的历史包仅退出 head 索引，服务端空间会随大量修改/删除缓慢累积（需后续独立设计安全 GC 策略）。
4. **未覆盖真实环境**：未在真实坚果云账户、弱网 RTT、HTTP 头字节及真实 SQLite 事务下端到端实测。
5. **未运行生产协议改造**：本次仅修复 `ValidationLayoutEngine` 测试原型，尚未迁移至生产引擎；全量清单瓶颈将在后续阶段（如 S3-D）专项评估。

---

## 七、复现命令

```powershell
# 快速回归测试（包含 S3-C 全部定向用例与现有快照/发布顺序测试）
dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --filter "FullyQualifiedName~DiarySnapshotRecoveryValidation|FullyQualifiedName~DiarySnapshotTests|FullyQualifiedName~SyncPublishOrderTests"

# 完整 50 -> 10,000 篇逐篇自然增长实测（约 15 分钟）
$previous = $env:SHIGUANG_S3C_GROWTH
try {
    $env:SHIGUANG_S3C_GROWTH = '1'
    dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~DiarySnapshotRecoveryValidationTests.NaturalGrowth"
} finally {
    $env:SHIGUANG_S3C_GROWTH = $previous
}
```
