# S3-B 日记同步布局复核与 D 组混合存储验证报告

日期：2026-12-25  
分支：`feat/directories-ai-mcp`  
随机种子：`20261225`（`Small100` 数据集摘要：`05741545282d6e3d`）  
测试代码：`Shiguang.Tests/DiaryLayoutValidation/`（完整保留 S3 目录 `Shiguang.Tests/DiaryLayoutBenchmark/` 及原始数据）  
原始数据目录：`artifacts/s3b-diary-layout-validation/`

---

## 一、核心结论与五方案总表

**先回答 S3-B 的三个核心问题：**

1. **修正计时、目录和回读成本后，A 月份、B 季度、C 固定 64 桶的排名是否改变？**
   - **万篇批量导入排名未变**（`C 136 < B 228 < A 666`），但 **S3 对 `A-Month` 预算等待时间的测量存在 4 倍高估**（实际 `30.0 min`，而非旧报告 `120.0 min`）。
   - **日常写放大排名发生反转**：在真实 **1 万篇库改 1 篇**（30 次重复 P50）中，`C-Bucket64` 从小样本的 `1.04×` 暴涨至 **`173.75×`**（成为最差！），`B-Quarter` 为 **`89.40×`**，`A-Month` 为 **`25.95×`**。
   - **十万篇压力测试中，补齐强制正文回读校验后 `C-Bucket64` 突破 500 预算**（`510 次`，`30.0 min` 等待），`A-Month` 仍为 `666 次`（`30.0 min`），仅 `B-Quarter`（`448 次`）与 `D-Hybrid`（`409 次`）在 500 以内。

2. **D 混合存储（初始权威基础包 + 日常独立文件 + 可丢弃恢复快照）能否同时降低万篇首次上传、日常修改流量和换机恢复成本？从 50 篇逐年写到 1 万篇时是否仍然成立？**
   - **万篇批量导入 + 日常正文写放大：成立。** `D-Hybrid-500cap` 首次上传仅 **50 次**（0 等待）、冷恢复 **23 次**（解除 500 条上限后更降至 **34 / 15 次**）；1 万篇库日常改 1 篇的正文写放大始终为 **`1.04×`**；10 年云端总占用仅 **20.69 MB**（无快照）/ **39.08 MB**（含快照），远低于 A（115.98 MB）、C（209.00 MB）、B（324.48 MB）。
   - **从 50 篇自然增长到 1 万篇：当前单窗口快照原型不成立！** 因为原型每次生成新快照 head 时未延续引用历史已封存的快照包（只覆盖最新 128 条未覆盖增量），导致 `@10,000` 恢复时仅命中最新 128 条、9,822 条回退逐篇 GET，冷恢复高达 **9,829 次（570 min 等待）**；无快照 `D-Hybrid-NoSnap` 更达 **9,954 次（570 min 等待）**。
   - *理论补充（明确标注为未实测估算）*：若快照 head 改为**增量追加延续引用历史不可变快照包**（`head.Packs = prevPacks + newPack`），按已测 `snapGens=77` 计算，冷恢复约为 **~80 次**（0 等待），总占用仍约 **102.4 MB**（53.5 MB 权威 + 48.9 MB 快照），但此修复尚未在代码中实跑验证。

3. **最终推荐与最小剩余问题**
   - **结论：本阶段仍不强行宣布任何方案直接上线，停止在实验阶段等待下一阶段选型。**
   - **全方案共同的真正头号瓶颈不是正文分组，而是「全量清单」。**
     - 1 万篇库修改 **1 篇 ~5 KB** 日记，单机清单 `PUT + GET 回读 + 对端 GET` 高达 **~11.5 MB**（占上传总流量的 **89.7%–99.86%**）。
     - 10 万篇库修改 **1 篇 ~5 KB** 日记，清单往返高达 **106–109 MB**（超过被修改日记体积的 **21,000 倍**）。
   - **值得继续推进 D 方向的两个前提条件**：
     1. 修正 D 的快照 head 为**累积引用多个不可变快照分块**（并补跑 `50→10,000` 实测确认低于 150 次）；
     2. 单独设计**增量/分页清单或清单压缩与 ETag/条件读替代机制**，先解决 1 万–10 万篇库每次改单篇仍要传输 11.5–109 MB 清单的根本瓶颈。

### 五方案核心对照总表（实际模拟测量，校准口径：平铺目录 + 强制正文 GET 回读 + 绝对到期虚拟时钟）

| 方案 | 100 篇 UP/DOWN | 均匀万篇批量 UP/DOWN | 自然增长 50→10k 恢复 | 无快照万篇恢复 | 万篇改 1 篇上传 (清单占比) | 10 年云端占用 (残留包) | 100k UP/DOWN (改 1 篇清单总往返) | 正确性 |
|---|---|---|---|---|---|---|---|---|
| **R-Prod-SnapOn**（真实引擎） | 222 / **15** | 未实跑* | 未实跑 | 未实跑 | 未实跑 | 未实跑 | 未实跑 | 生产基线 |
| **R-Prod-SnapOff**（真实引擎） | 215 / 112 | 未实跑* | 未实跑 | 未实跑 | 未实跑 | 未实跑 | 未实跑 | 生产基线 |
| **Control-PerEntry** | 208 / 103 | 未实跑 | 未实跑 | 未实跑 | 未实跑 | 未实跑 | 未实跑 | 通过 |
| **A-Month** | 16 / 7 | **666** (30m) / 332 | 332 (0m, **779.2 MB**) | 332 | 4.02 MB (**96.8%**, amp 25.95×) | 115.98 MB (3,529) | **666** (30m) / 332 (108.48 MB) | 通过 |
| **B-Quarter** | 12 / 5 | 228 (0m) / 113 | 未单跑 | 113 | 4.34 MB (**89.7%**, amp 89.40×) | **324.48 MB** (3,763) | 448 (0m) / 223 (108.55 MB) | 通过 |
| **C-Bucket64** | 108 / 53 | 136 (0m) / 67 | 未单跑 | 67 | 4.68 MB (**81.4%**, amp **173.75×**) | 209.00 MB (3,690) | **510** (30m) / 254 (105.97 MB) | 通过 |
| **D-Hybrid (500cap)** | **11 / 4** (无快照) | **50 (0m) / 23** | 9,829 (570m, 102.4 MB)** | 9,954 (570m) | **3.82 MB** (**99.86%**, amp **1.04×**) | **20.69 / 39.08 MB** (**89**) | **409 (0m) / 203** (105.98 MB) | 通过 |

> \* R 在万篇/十万篇未实跑真实 SQLite 全量端到端（预期请求数 ~20,000+ 次，超出 500 预算 40 倍以上）。  
> \*\* D-Hybrid 自动快照在 `50→10,000` 自然增长中出现 **9,829 次**，源于原型快照 head 未延续历史包引用（详见第五节）。

---

## 二、S3 上一阶段测试问题的独立审查与修复

| 问题 | S3 源码核查结果 | 修复方式与复现验证 |
|---|---|---|
| **1. 虚拟时钟并发等待重复计算** | **确认存在**。`BenchmarkClock.cs` 在每次 `CreateTimer` 中直接 `_now += span`，4 个并发任务各加 30 min，导致 `Uniform10k A-Month` 错报 `120.0 min`（而 `MixedLength10k` 凑巧报 `30.0 min`）。 | 新增绝对到期时间事件队列 `CalibratedVirtualClock`，同批并发 timer 同时触发，并增加 1 ms 合并窗口消除旧 `_now+30m→60m` 竞态。`500/501/666/1000/1001` × 并发 `1/4` × 5 次重复（共 **50 次**）全部精确等于 `0/30/30/30/60 min`。 |
| **2. 逐组 `MKCOL` 与缺少正文回读校验** | **确认存在**。S3 为每个月/季/桶建子目录，导致请求数翻倍；且只对清单做 GET 回读，未对新上传正文包做 GET 回读。 | 改为平铺 `packs/` 目录 + 不可变哈希文件名，并在清单发布前强制执行正文包 GET 回读校验（核对长度、SHA-256 及包结构），同时用故障注入证明**回读失败严格阻断清单发布**。 |
| **3. 冷热缓存测试伪冷读** | **确认存在**。S3 `Scenario2` 先热拉取推进了基线，再清缓存重拉时已无对象可拉。 | 新增 `ForkStateTo(...)`，从同一变更前基线克隆两个隔离副本分别做热/冷增量拉取。 |
| **4. `ExpectedOracle` 大样本与作者校验缺失** | **确认存在**。S3 的 `100k` 与 `10yr-ColdRestore` 未调用全量 Oracle 校验；且缺少重包作者归属断言。 | 新增 `ValidationOracle` 覆盖全部大规模、10 年、自然增长和故障场景；补充负向自测（漏 1 篇、改 1 篇均被捕获）。校准测试还额外捕获并修复了 `ValidationLayoutEngine` 重包更新 `E2` 时误覆写本地 `_lastObservedAuthors[E1]` 的 bug（云端清单本身未重发）。 |
| **5. 缺少 D 组与 `50→10k` 自然增长** | **确认缺失**。 | 已完整实现 `D-Hybrid`（含初始权威基础包、日常独立增量文件、可丢弃分块恢复快照）及完整 `50→10,000` 自然增长实测。 |

---

## 三、目录与正文回读消融实验（`Uniform10k`）

数据来源：`artifacts/s3b-diary-layout-validation/ablation-dir-and-readback.csv`

| 方案 | 1. 旧布局 (逐组 MKCOL, 无回读) | 2. 平铺目录 (无 MKCOL, 无回读) | 3. 平铺目录 + 强制正文回读 (校准基线) | 冷恢复 DOWN |
|---|---|---|---|---:|
| **A-Month** | 666 (`MK=332, P=331, G=2`, wait **30.0m**) | **337** (`MK=3, P=331, G=2`, wait 0.0m) | **666** (`MK=3, P=331, G=331`, wait **30.0m**) | 332 |
| **B-Quarter** | 228 (`MK=113, P=112, G=2`, wait 0.0m) | **118** (`MK=3, P=112, G=2`, wait 0.0m) | 228 (`MK=3, P=112, G=112`, wait 0.0m) | 113 |
| **C-Bucket64** | 136 (`MK=67, P=66, G=2`, wait 0.0m) | **72** (`MK=3, P=66, G=2`, wait 0.0m) | 136 (`MK=3, P=66, G=66`, wait 0.0m) | 67 |

**修正前后对比解释**：平铺目录省下的 `MKCOL` 恰好与强制正文回读新增的 `GET` 1:1 抵消，因此总请求数与 S3 巧合相同，但**真实瓶颈从「目录创建」变成了「权威包回读校验」**，且等待时长从错误的 `120.0 min` 修正为精确的 **`30.0 min`**。

---

## 四、万篇全分布批量导入与 100 / 10k / 100k 日常修改

### 4.1 批量导入（`artifacts/s3b-diary-layout-validation/scale-10k-calibrated.csv`）

| 样本分布 | A-Month (UP / DOWN) | B-Quarter (UP / DOWN) | C-Bucket64 (UP / DOWN) | D-Hybrid-500cap (UP / DOWN) | D-Hybrid-NoEntryCap (UP / DOWN) |
|---|---|---|---|---|---|
| **Uniform10k**（27.4 年） | 666 (30m) / 332 | 228 / 113 | 136 / 67 | **50 / 23** (20 包, 19 拆分) | **34 / 15** (12 包, 11 拆分) |
| **Dense5Year10k**（5 年） | 130 / 64 | 68 / 33 | 136 / 67 | **50 / 23** | — |
| **SingleMonthBurst10k** | **48 / 23** | **48 / 23** | 136 / 67 | 50 / 23 | — |
| **MixedLength10k** | 666 (30m) / 332 | 228 / 113 | 136 / 67 | **50 / 23** | — |
| **WithAttachmentsSmall100** | 57 / 27 | **53 / 25** | 143 / 70 | **53 / 24** | — |

### 4.2 不同库规模日常改 1 篇（30 次重复 P50；100k 为 10 次重复 P50）

数据来源：`artifacts/s3b-diary-layout-validation/daily-ops-100-and-10k.csv`、`stress-100k-calibrated.csv`

| 库规模 | 方案 | 请求 P50/P95 | 单轮上传总字节 | 清单 PUT | 清单回读 GET | 正文写放大 P50/P95 | 清单占上传比 |
|---|---|---|---:|---:|---:|---|---:|
| **Small100** | A-Month | 7/7 | 169.6 KB | 39.4 KB | 39.4 KB | 26.02× / 26.38× | 23.2% |
| **Small100** | B-Quarter | 7/7 | 485.6 KB | 39.5 KB | 39.5 KB | 89.24× / 89.95× | 8.1% |
| **Small100** | C-Bucket64 | 7/7 | 43.4 KB | 38.3 KB | 38.3 KB | **1.04× / 1.04×** | 88.2% |
| **Small100** | D-Hybrid | 7/7 | 43.8 KB | 38.6 KB | 38.6 KB | **1.04× / 1.04×** | 88.2% |
| **Uniform10k** | A-Month | 7/7 | 4.02 MB | 3.89 MB | 3.89 MB | 25.95× / 26.18× | **96.8%** |
| **Uniform10k** | B-Quarter | 7/7 | 4.34 MB | 3.90 MB | 3.90 MB | 89.40× / 90.03× | **89.7%** |
| **Uniform10k** | C-Bucket64 | 7/7 | 4.68 MB | 3.81 MB | 3.81 MB | **173.75× / 175.85×** | **81.4%** |
| **Uniform10k** | D-Hybrid | 7/7 | **3.82 MB** | 3.82 MB | 3.82 MB | **1.04× / 1.04×** | **99.86%** |
| **Stress100k** | A-Month | — | 37.40 MB | — | — | — | 清单往返 **108.48 MB** |
| **Stress100k** | B-Quarter | — | 40.45 MB | — | — | — | 清单往返 **108.55 MB** |
| **Stress100k** | C-Bucket64 | — | 43.19 MB | — | — | — | 清单往返 **105.97 MB** |
| **Stress100k** | D-Hybrid | — | **35.33 MB** | — | — | — | 清单往返 **105.98 MB** |

---

## 五、50 篇自然增长至 10,000 篇（9,950 次逐篇同步）

数据来源：`artifacts/s3b-diary-layout-validation/natural-growth-50-to-10000.csv`

| 方案 | @1,000 恢复请求 (等待) | @5,000 恢复请求 (等待) | @10,000 恢复请求 (等待) | @10,000 云端总占用 | 残留包 | 快照生成次数 |
|---|---|---|---:|---:|---:|---:|
| **D-Hybrid-AutoSnap** | 829 (30m) | 4,829 (270m) | **9,829 (570m)**（命中 128 / 回退 9,822） | 102.4 MB | 0* | 77 |
| **D-Hybrid-NoSnap** | 954 (30m) | 4,954 (270m) | **9,954 (570m)** | **53.5 MB** | **0** | 0 |
| **A-Month** | **37 (0m)** | **168 (0m)** | **332 (0m)** | **779.2 MB**（14.6× 膨胀） | **9,623** | 0 |

> \* `D-Hybrid-AutoSnap` 每次仅将最新 128 条未覆盖增量写入新快照 head（未延续历史包引用），导致旧快照包虽仍在云端计入 `102.4 MB` 但未被恢复端利用。

---

## 六、十年连续演进（3 设备交替，3,650 天，第 10 年第四台设备全量校验）

数据来源：`artifacts/s3b-diary-layout-validation/ten-year-calibrated.csv`

| 方案 | Y01 总占用 (残留) | Y05 总占用 (残留) | Y10 总占用 (残留) | Y10 快照占用 | 10 年累计上传 / 下载 | Y10 第 4 台设备冷恢复 |
|---|---|---|---|---:|---|---:|
| **A-Month** | 11.34 MB (349) | 57.88 MB (1,762) | 115.98 MB (3,529) | 0 | 962.5 / 3,734.1 MB | 365 |
| **B-Quarter** | 31.38 MB (371) | 161.66 MB (1,878) | **324.48 MB (3,763)** | 0 | 1,172.5 / 4,365.5 MB | **125** |
| **C-Bucket64** | 3.83 MB (220) | 57.45 MB (1,748) | 209.00 MB (3,690) | 0 | 1,035.7 / 3,934.0 MB | 197 |
| **D-Hybrid-NoSnap** | **2.05 MB (10)** | **10.33 MB (45)** | **20.69 MB (89)** | 0 | **921.2 / 3,664.3 MB** | 3,655 |
| **D-Hybrid-AutoSnap** | 2.70 MB (10) | 18.61 MB (45) | 39.08 MB (89) | 18.38 MB | 944.6 / 3,979.1 MB | 3,279 |

---

## 七、快照失效、并发与安全验证

- **快照失效矩阵**（`snapshot-fault-matrix.csv`，10 base + 12 delta，源设备离线）：
  - `Snap-FullHit`：**7 次请求**（`hits=12, misses=0, fallbackGets=0`），Oracle 通过。
  - `Snap-Missing`（删除 `bootstrap/`）：**17 次请求**（`hits=0, misses=12, fallbackGets=12`），自动回退权威增量，Oracle 通过。
  - `Snap-Corrupt`（损坏快照包）：**19 次请求**（`hits=0, misses=12, fallbackGets=12`），拒绝损坏快照并回退权威增量，Oracle 通过。
- **全量故障与重启恢复**：`A/B/C/D` 均通过永久删除防复活、429 重试、清单提交前崩溃重启、响应丢失对账、以及 D 快照生成中断（权威数据完好无损）。
- **重包作者归属验证**：`A/B/C` 均通过“手机建 E1 → 电脑改 E1 → 手机改同组 E2”场景，手机清单绝不将电脑胜出的 E1 重新标为本机发布。

---

## 八、未验证项目与剩余风险

1. 尚未验证「D 组快照 head 延续引用历史不可变快照分块」在 `50→10,000` 自然增长下的实测请求数。
2. 未连接真实坚果云账户与真机弱网，未计 HTTP 头字节与真实 RTT。
3. 10 万篇峰值工作集 `3.8–6.6 GB` 包含同进程内存服务端及双端完整数据集，不代表单端移动端真实内存。
4. 原型 A/B/C/D 使用内存表替代 SQLite 落库，未计数据库事务耗时及磁盘 I/O。
5. 未测试真实 `R` 生产引擎在 1 万篇及 10 万篇下的端到端运行。

---

## 九、复现命令

```powershell
# 1. 默认校准、安全与快照矩阵
dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --filter "FullyQualifiedName~DiaryLayoutValidation"

# 2. 消融实验 / 万篇全分布 / 日常操作 / 自然增长 / 十年演进 / 十万篇压力
$env:SHIGUANG_S3B_ABLATION='1'; dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~Ablation_DirectoryAndReadBack_Uniform10k"; Remove-Item Env:SHIGUANG_S3B_ABLATION
$env:SHIGUANG_S3B_SCALE='1';    dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~Scale_10k_AllDistributions_And_HybridD"; Remove-Item Env:SHIGUANG_S3B_SCALE
$env:SHIGUANG_S3B_DAILY='1';    dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~DailyOps_At100_And_10k_WithManifestBreakdown"; Remove-Item Env:SHIGUANG_S3B_DAILY
$env:SHIGUANG_S3B_GROWTH='1';   dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~NaturalGrowth_50To10000_WithRestoreCheckpoints"; Remove-Item Env:SHIGUANG_S3B_GROWTH
$env:SHIGUANG_S3B_10YR='1';     dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~TenYearEvolution_3DevicesDaily_WithOracleAndYearlyRestore"; Remove-Item Env:SHIGUANG_S3B_10YR
$env:SHIGUANG_S3B_STRESS='1';   dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~Stress_100k_AllCandidates_WithOracleAndDailyOps"; Remove-Item Env:SHIGUANG_S3B_STRESS
```
