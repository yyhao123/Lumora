# 时光下一代内容同步协议验收与迁移方案（拟议）

- **配套规范**：[content-sync-protocol.md](content-sync-protocol.md)（`shiguang-content-sync` `v4.0`，设计评审修订版，草案未实施）
- **声明**：本文档所有 UUID、SHA-256、语义哈希和 HMAC 均为**合成占位符**，仅用于协议字段一致性演示，**不是**真实密钥、**不是**真实用户数据，也**不是**已通过密码学验证的测试向量。

---

## 1. 评审问题 → 规范条款 → 验收用例 → 验证阶段映射表

| 编号 | 评审问题 | 规范正文条款 | 验收用例 | 后续验证阶段 |
| --- | --- | --- | --- | --- |
| P0-1 | 远端已读与本地已应用水位未分离 | §9.1, §9.2 | F-01, F-15, F-16, F-17 | S4-C / S4-D |
| P0-2 | SQLite 状态缺待应用/覆盖职责与可重放密文 | §9.1, §10.1, §10.2 | F-05, F-06, F-07, F-18 | S4-C / S4-D |
| P0-3 | 64/128 批与字节上限不统一 | §6.1, §8.1, §8.2 | F-19, F-20 | S4-C / S4-D |
| P0-4 | 旧端 `WebDavCapabilityProbe` 盲区与切换非原子性 | §4.1, §12 | F-13, F-21, F-22 | S4-D / S5 |
| P1-5 | `SGPACK01` 偏移/长度/8 MiB 边界不精确 | §6.2, §6.3 | F-23, F-24 | S4-B |
| P1-6 | 快照分块无路由规则、压实会重写大包 | §7.2, §7.3 | F-10, F-25, F-26 | S4-B / S4-D |
| P1-7 | 128 批最坏请求预算与性能口径混淆 | §13 | 第 5 节预算矩阵 | S4-D / S5 |
| P1-8 | GC 无法证明离线设备无引用 | §11 | F-27 | S4-D / S5 |

---

## 2. 全程合成演练（双写设备 + 新设备冷恢复）

**参与设备**：
- `dev-phone`：`11111111-1111-4111-8111-111111111111`
- `dev-pc`：`22222222-2222-4222-8222-222222222222`
- `dev-tablet`（新设备）：`33333333-3333-4333-8333-333333333333`
- `libraryId`：`99999999-9999-4999-8999-999999999999`
- `keyFingerprint`：`SYNTHETIC_KEY_FP_22CH`

> **说明**：S0–S5 仅含 `A/B/C/D/E` 五条内容，用于清晰演示版本仲裁、墓碑与基线刷新，**不会**触发默认的 `16` 条快照探测或 `128` 条快照生成阈值；S6/S7 的快照演练假设前置已存在 128+ 历史条目并已生成 `head.json` 与至少 2 个快照包。

| 步骤 | 操作 | `dev-phone` 根/增量/水位 | `dev-pc` 根/增量/水位 | 权威文件变化 | 期望收敛结果 |
| --- | --- | --- | --- | --- | --- |
| **S0** | `dev-phone` 初始化并批量导入 `A/B/C` | `rev=1`, `baseGen=1, baseSeq=0`, `deltas=[]` | 未加入 | `library.json`; `p-<pack1>.bin`; `base/phone/b-000001-<b1>.json.gz`; `roots/phone.json` | `A(v1,seq=1)`, `B(v1,seq=2)`, `C(v1,seq=3)` |
| **S1** | `dev-pc` 加入并拉取 | 不变 | `Observed=Applied(phone: rev=1, seq=0)` | 无写入 | 双方均拥有 `A/B/C` |
| **S2** | 并发新增：`phone` 加 `D`；`pc` 加 `E` | `rev=2`, `deltas=[1]` (`D, seq=4`) | `rev=1`, `deltas=[1]` (`E, seq=4`) | 各自写 `e-*.bin`、`d-00000001-*.json`、`roots/*.json` | 双方均拥有 `{A,B,C,D,E}` |
| **S3** | 同篇并发改 `B`：`phone` `v2 (seq=5)`；`pc` `v2' (seq=5)` | `rev=3`, `deltas=[1,2]` | `rev=2`, `deltas=[1,2]` | 各自写 `e-*.bin`、`d-00000002-*.json` | 同 `seq=5`，按 `deviceId` 字典序 `2222... > 1111...`，**收敛到 `B(v2', pc)`**；`p-<pack1>.bin` 未改未删 |
| **S4** | 永久删除 + 离线回归：`pc` 永久删 `C`；离线 `phone` 改 `C→v2 (seq=6)` 后上线 | `rev=4`, `deltas=[1,2,3]` | `rev=3`, `deltas=[1,2,3]` (`tombstone C`) | `d-00000003-*.json` | 终态墓碑优先于 `seq=6`：**两端 `C` 保持永久删除** |
| **S5** | 基线刷新（演练假设 `pc` 达软阈值） | 观察 `pc` `baseGen=1, baseSeq=3` | `rev=4`, `baseGen=1, baseSeq=3`, `deltas=[]` | `base/pc/b-000001-<cb1>.json.gz`, `roots/pc.json` | 保留 `pc` 自有 `E`、`B(v2')` 与 `C` 墓碑 |
| **S6** | 快照缺失演练（前置 128+ 历史条目已生成快照） | — | — | 删除 1 个 `bootstrap/packs/s-*.bin` | 权威文件完好 |
| **S7** | 第三端 `dev-tablet` 冷恢复 | — | — | 读 `library.json`、`roots/`、`base/`、`deltas/`、快照（命中未缺失包）+ 回退 `loc` | 收敛一致；`SyncRemoteDevices` 的 `Observed*` 与 `Applied*` 仅在全部落库后对齐 |

---

## 3. 自洽合成示例 JSON（均为占位符）

### 3.1 根索引 `manifests/roots/22222222-2222-4222-8222-222222222222.json`（S3）

```json
{
  "format": "shiguang-content-root",
  "schemaVersion": 4,
  "libraryId": "99999999-9999-4999-8999-999999999999",
  "deviceId": "22222222-2222-4222-8222-222222222222",
  "keyFingerprint": "SYNTHETIC_KEY_FP_22CH",
  "rootRevision": 2,
  "prevRootSha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
  "retired": false,
  "maxPublishSeq": 5,
  "tombstoneHorizon": 0,
  "keyMaterial": null,
  "baseRef": null,
  "deltas": [
    {
      "seq": 1,
      "path": "content/v4/manifests/deltas/22222222-2222-4222-8222-222222222222/d-00000001-bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb.json",
      "bytes": 612,
      "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
      "upsertCount": 1,
      "tombstoneCount": 0
    },
    {
      "seq": 2,
      "path": "content/v4/manifests/deltas/22222222-2222-4222-8222-222222222222/d-00000002-cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc.json",
      "bytes": 688,
      "sha256": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
      "upsertCount": 1,
      "tombstoneCount": 0
    }
  ],
  "hmac": "SYNTHETIC_ROOT_HMAC_PLACEHOLDER_43_CHARS_00"
}
```

### 3.2 分桶快照根 `bootstrap/heads/11111111-1111-4111-8111-111111111111.json`

```json
{
  "format": "shiguang-content-snap-head",
  "schemaVersion": 4,
  "libraryId": "99999999-9999-4999-8999-999999999999",
  "deviceId": "11111111-1111-4111-8111-111111111111",
  "keyFingerprint": "SYNTHETIC_KEY_FP_22CH",
  "snapGeneration": 1,
  "headRevision": 1,
  "bucketCount": 4,
  "packCount": 1,
  "coveredCount": 128,
  "indexChunks": [
    {
      "bucket": 0,
      "path": "content/v4/bootstrap/indexes/i-e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0.json.gz",
      "bytes": 2610,
      "rawBytes": 11400,
      "sha256": "e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e0",
      "itemCount": 32
    }
  ],
  "hmac": "SYNTHETIC_SNAP_HMAC_PLACEHOLDER_43_CHARS_00"
}
```

---

## 4. 功能与故障注入验收矩阵

| 编号 | 初始状态与操作交错 | 期望远端状态 | 本地事务与用户结果 | 可重试性 | 通过判据 |
| --- | --- | --- | --- | --- | --- |
| **F-01** | 100k 空转（热缓存及重启后，无脏项/无待应用/无意图） | 仅 `PROPFIND roots/` + `GET root` | `NoChange` | 是 | `descriptorsDeserializedPerRound == 0`，不调用 `ReduceCandidates` |
| **F-05** | 写根前强杀进程（意图 `prepared`/`delta_uploaded`） | 旧根未变 | 保留 `StagedDeltaPath`/`StagedRootPath` | 是 | 重启复用同一密文字节完成发布，不重生成 `publishSeq` |
| **F-06** | 写根响应丢失（远端已为 `TargetRootSha256`） | 远端已是 `rev+1` | 对账直接补记确认 | 是 | 不重复上传增量批、不产生重复版本 |
| **F-07** | 同步期间用户本地再编辑同一篇 | 远端提交旧版 `v1` | 更新 `LastSyncedHash=v1`，**保留 `Dirty=1` 和 `v2`** | 是 | `v2` 在下一轮继续上传 |
| **F-08** | 增量缺口（跳过 `seq=3`） | 无写入 | 拒绝合入，保留水位，报 `IntegrityStopped` | 否 | 明确提示索引不连续，本地数据完整 |
| **F-09** | 根回滚或同 `rev` 不同字节 | 停止写入 | 报 `IntegrityStopped` | 否 | 禁止静默覆盖或回滚 |
| **F-10** | 快照单包损坏或 404 | 权威文件不变 | 仅受影响条目回退 `loc` | 是 | 全量 Oracle 一致，未损坏包仍命中 |
| **F-13** | 旧端（`schemaVersion<=3`）读取 V4 库 | `library.json`/`content/v4/` 零改动（探测可能留惰性 `.probe-*`） | 同步返回 `UpgradeRequired` | 否 | 权威数据零写入、V4 忽略 `.probe-*` |
| **F-15** | **批次 101 含 A/B/C；A 落库后断电，远端不再变化** | 远端根不变 | `ObservedDeltaSeq=101`, `AppliedDeltaSeq=100`，`B/C` 仍在 `SyncPendingApplies` | 是 | **重启后不得返回 `NoChange`，必须续传并落库 `B/C` 后才推进 `AppliedDeltaSeq=101`** |
| **F-16** | **批次 102 先完成但 101 的 B 下载失败** | 远端根不变 | `AppliedDeltaSeq` 仍为 `100`（不得跳过 101），`B` 保持 `pending` 重试 | 是 | 重试成功落库 `B` 后 `AppliedDeltaSeq` 才一次推进至 `102` |
| **F-17** | **新基线替换旧批次期间重启** | 远端新 `baseGen` 已存在 | 半份基线不进事务；完整下载校验后单事务替换，消失的旧候选不视为删除并重归并 | 是 | 受影响 ID 全部重算并入队，无半份基线、无误删 |
| **F-18** | 换绑/换库/密钥变更 | — | 按 `ContextKey` 隔离，旧回调校验 `BindingGeneration` 后丢弃 | — | 不串用旧水位、不污染新库 |
| **F-19** | 达到 64 批软阈值，刷新连续延期至 127 批 | 正常追加增量 | `deltas[]` 正常增长，不无提示触发百兆传输 | 是 | 第 65～127 批正常同步 |
| **F-20** | 达到 **128 批或 8 MiB** 硬上限，继续编辑第 129 批 | 停止追加第 129 批 | 本地编辑正常保存，`Dirty=1`，提示正在整理索引 | 是 | 基线刷新完成后积压编辑以 `newBaseSeq+1` 成功发布 |
| **F-21** | 迁移切换写入 `library.json` 时超时/截断/崩溃 | `library.json` 为 v3 或 v4 | 重启先读 `library.json` 对账，v3 可重试/回退，v4 回读一致则确认 | 是 | 无半截损坏状态 |
| **F-22** | 迁移后已产生 V4 新增数据，遇到故障 | — | 优先修复 V4，禁止未保全即降级 | 是 | 新增数据零丢失 |
| **F-23** | `SGPACK01` 双条目手工向量 + 负例 | — | 精确匹配 `loc.off=103/329`、总长 `561` B；拒收空包/负数/重复 ID/截断/尾垃圾/坏 SHA | — | 跨平台一致 |
| **F-24** | 恰好 `8 MiB` 单篇 `payload` | 必须走 `e-{sha}.bin` | 加帧后超 `8 MiB` 包硬上限，自动走独立文件（`<=16 MiB`） | 是 | 零越界打包 |
| **F-25** | 100 个 `3.8 MiB` 大包 + 1 个 `0.4 MiB` 小包 | 无压实写入 | 合格小包数 `1 < 64` | — | 100 个大包零重写 |
| **F-26** | 100 个大包 + 64 个 `0.4 MiB` 小包 | 按每轮最多 16 个输入包跨轮封包输出（不硬编码包数） | 100 个大包引用不变，冻结的 64 个小包在剩余 `< 64` 时继续推进完成，新生成包不回流本任务 | 是 | 压实失败或重启可从进度记录恢复，保留原 `head.json` |
| **F-27** | 存在长期离线设备时执行维护 | 不删除权威 `p-*`/`e-*` | 仅可保守清理本机失引且过期的快照缓存 | — | 零误删离线设备仍可能引用的权威对象 |

---

## 5. 请求预算与性能验收目标

> 以下**明确区分**：历史原型实测、条件算术估算与上线验收目标（单设备 `500` 次/30 分钟）。

| 场景 | 规模与设备 | 新鲜基线 (0 批) | 64 批 (软阈值) | 128 批 (硬上限) | 性质 |
| --- | --- | --- | --- | --- | --- |
| 空转无变化 | 100k / 1–3 设备 | `2–4` 次（`~1–3 KiB`） | `2–4` 次 | `2–4` 次 | 协议目标（须 `descriptorsDeserialized==0`） |
| 日常改 1 篇（写入） | 100k / 1 设备 | `7–8` 次（清单 `~8.3 KiB`） | 同左 + 触发刷新 | 先刷新后发布 | 清单参考 S3-D 实测，总体待 S4-D 实测 |
| 10k 冷恢复（快照完整） | 10k / 1 设备 | **`~179` 次** | **`~243` 次** | **`~307` 次** | **条件估算**（基于 S3-C `177` 扣重 + 分桶索引） |
| 10k 冷恢复（快照完整） | 10k / 3 设备 | `~183` 次 | `~375` 次 | **`~567` 次（跨窗口续传）** | **条件算术估算** |
| 10k 冷恢复（单包损坏） | 10k / 1 设备 | `~307` 次 | `~371` 次 | `~435` 次 | **条件估算**（约 128 条回退） |
| 100k 冷恢复（压实后） | 100k / 1–3 设备 | `~120–260` 次 | `~184–452` 次 | 可超 `500`（断点续传） | **设计目标**（待 S4-D 实测） |

---

## 6. 上线前必须满足的条件（区分 S4-B vs S5）

- **进入 S4-B（编解码开发）只需满足**：本规范 `SGPACK01` 二进制契约、`loc` 字段契约、确定性分桶快照路由与小包压实规则经评审冻结（**当前已满足**）。
- **S4-C 必须验证的专项事项（S4-B 不提前实现清单引擎）**：
  1. **远端根部分接收续传**：根修订 10 包含 101–103 批，仅收到 101 后崩溃，即使重启时远端根未变，也必须补收 102、103。须明确区分目标序号、已读序号、已应用序号，或提供等价的完整接收判定。
  2. **非下载对象与空批次水位确认**：墓碑、内联对象、同版本、已被替代项和空批次也必须完成待办及连续水位确认，不可只处理需要下载正文的胜者。
- **S4-D / S5（正式启用与旧库迁移）必须满足**：
  1. F-01～F-27 全部在真实 SQLite 下通过；
  2. 完成 10k / 100k 端到端性能与内存实测（确认空转解析数为 0、跨窗口断点续传可靠）；
  3. 坚果云真机双/三端并发、限流、弱网中断及回退演练通过；
  4. 实测旧构建读取 V4 测试库确实拦截在 `UpgradeRequired` 且不破坏权威数据；
  5. 记账（`accounting/v2/`）与保险库（`vault/v1/`）回归完全通过。
