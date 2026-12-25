# 时光下一代内容同步协议规范（拟议）

- **协议标识**：`shiguang-content-sync`
- **拟议版本**：`v4.0`（`schemaVersion = 4`，`format = "shiguang-content-sync"`）
- **状态**：**设计评审修订版（草案，未实施、未启用、不代表当前线上行为）**
- **当前线上协议**：见[现行线上协议](../protocol.md)（`schemaVersion 1..3`，`central` / `sharded`）
- **适用范围**：日记、自定义模板、分类、目录、日记本、白名单设置、附件元数据与加密附件，以及未来共用同一内容模型的 Markdown 个人知识库条目（文章、读书摘录、项目文档、知识关联字段）。不包含记账（`accounting/v2/`）和保险库（`vault/v1/`）。
- **约束用语**：**必须**（强制要求，违反即不合规）、**应当**（强烈推荐，仅在有书面理由时偏离）、**可选**（实现或未来阶段可按需启用）。

---

## 1. 证据边界与设计基线

本规范严格区分**生产代码现状/实测**、**原型实测**、**条件算术估算**和**本轮设计目标**：

| 来源 | 数据性质 | 关键事实 | 边界与不可外推项 |
| --- | --- | --- | --- |
| `Shiguang.Core/Sync` / `SqliteSyncStore` / `SyncEngine` | 生产代码现状 | `R` 在 `Small100` 端到端实测：开快照 UP `222` / DOWN `15` 次，关快照 UP `215` / DOWN `112` 次 | 未在 10k / 100k 端到端实跑 `R` |
| [S3 报告](../sync-layout-benchmark.md) | 原型实测 | 自然月 `A` 在 27 年稀疏万篇下 `666` 次请求突破 500 预算；固定桶长期写放大严重 | 旧虚拟时钟曾高估 `A` 的等待时间（4×） |
| [S3-B 报告](../sync-layout-validation.md) | 校准原型实测 | `D-Hybrid` 万篇批量 UP `50` 次（去 500 条上限 `34` 次）、DOWN `23`（或 `15`）次；发现**全量清单占上传流量 89.7%–99.86%** | `50` 次是批量导入，不是逐篇自然增长后的恢复；单窗口快照在 `50→10k` 退化至 `9,829` 次 |
| [S3-C 报告](../sync-snapshot-recovery.md) | 累积快照原型实测 | `50→10k` 单设备自然增长冷恢复从 `9,829` 降至 **`177` 次**（`1` 基础包 + `77` 快照包 + `94` 尾部 + `2` PROPFIND + `1` marker + `1` 清单 + `1` head），0 等待；**但 100k `threshold=128` 实测 `head` 达 `20.44 MiB`（超现行 `8 MiB` 上限），估算 `781` 包 / `~819` 次** | 三设备恢复为推算；100k 恢复次数与 `15.59 GiB` 索引流量为算术估算 |
| [S3-D 报告](../sync-manifest-validation.md) | 清单原型实测 | `E-BaseDelta` 100k 单条修改写入端双向中位 **`8.3 KiB`**、接收端 `4.5 KiB`、`0.16 ms`；空转 `0.8 KiB`；64 批后基线重建实测 **`105.3 MiB`** | 原型 `PullAndMergeAsync` 在空转时仍重新反序列化全量批次并重建内存集合，**不能直接复制到生产** |
| 本文档 | 正式设计目标 | D-Hybrid 正文 + E-BaseDelta 清单 + 分桶索引累积快照 + SQLite 读写分离水位 | 所有设计指标须在 S4-B/C/D 与 S5 真机验证后方可宣称达成 |

### 1.1 对实验原型的关键修正

1. **修正 S3-D 接收端空转与全量归并**：正式实现将**已读远端进度（`Observed*`）**与**已本地应用进度（`Applied*`）**分离持久化于 SQLite，并记录待应用对象。空转轮次同时检查本地脏项、待应用队列、待完成提交意图、已知设备根完整性；全部满足时才零反序列化返回 `NoChange`。
2. **修正 S3-C 单文件累积快照索引的 $O(N^2)$ 膨胀**：引入**确定性分桶索引（轻量 `head.json` + 不可变 `index-chunk`）+ 仅针对小型快照包的压实（compaction）**，避免重写大型历史包。
3. **修正现行 `IDiaryRemoteLayout` 职责不足**：现行接口仅抽象路径字符串，缺失批量正文包读写、增量清单提交确认、流式限长读取与本地持久化状态契约（见 §13）。

---

## 2. 总体架构图

```mermaid
flowchart TB
    subgraph Client["客户端（Desktop / Android / iOS）"]
        UI["UI / 编辑器 / 知识库"]
        Coord["UnifiedSyncCoordinator<br/>(Shiguang.Sync: SyncRoundScheduler + RequestGate 4并发/500次30m)"]
        Engine["ContentSyncEngine V4<br/>(授权、合并仲裁、读写分离状态机、预算控制)"]
        Merge["SyncMergeCore<br/>(逐ID仲裁 / 祖先消除 / 墓碑终态)"]
        Crypto["DiaryEncryptionSession + SyncKeyDerivation<br/>(AES-256-GCM / HKDF / HMAC-SHA256)"]
        SQLite[("SQLite 本地存储<br/>业务表 + SyncState / SyncTombstones /<br/>V4 持久化状态与待应用队列")]
    end

    subgraph WebDAV["坚果云 / 通用 WebDAV（无锁、无强ETag、无原子MOVE）"]
        Marker["shiguang-sync/library.json<br/>(schemaVersion=4, format=shiguang-content-sync)"]
        subgraph ContentV4["shiguang-sync/content/v4/"]
            Roots["manifests/roots/{deviceId}.json<br/>(单写者可变小型根索引, ≤256 KiB)"]
            Bases["manifests/base/{deviceId}/b-{gen}-{sha}.json.gz<br/>(不可变基础清单)"]
            Deltas["manifests/deltas/{deviceId}/d-{seq}-{sha}.json<br/>(不可变增量批次)"]
            Packs["body/packs/p-{sha}.bin<br/>(不可变权威基础正文包 SGPACK01)"]
            Entries["body/entries/e-{sha}.bin<br/>(不可变独立正文版本)"]
            SnapHeads["bootstrap/heads/{deviceId}.json<br/>(单写者可丢弃快照根, ≤1 MiB)"]
            SnapIdx["bootstrap/indexes/i-{sha}.json.gz<br/>(不可变分桶快照索引)"]
            SnapPacks["bootstrap/packs/s-{sha}.bin<br/>(不可变累积快照包 SGSNAP01)"]
        end
        Atts["attachments/{randomObjectId}<br/>(加密附件实体, 沿用阶段2)"]
        Other["accounting/v2/ 与 vault/v1/<br/>(完全独立格式、密钥、状态)"]
    end

    UI --> Coord
    Coord --> Engine
    Engine --> Merge
    Engine --> Crypto
    Engine --> SQLite
    Engine -->|"共享 RequestGate"| Marker
    Engine -->|"PROPFIND roots/ + GET/PUT"| Roots
    Engine -->|"GET/PUT 不可变"| Bases
    Engine -->|"GET/PUT 不可变"| Deltas
    Engine -->|"GET/PUT 不可变"| Packs
    Engine -->|"GET/PUT 不可变"| Entries
    Engine -->|"GET/PUT 不可变"| Atts
    Engine -.->|"可选/可丢弃"| SnapHeads
    Engine -.->|"可选/可丢弃"| SnapIdx
    Engine -.->|"可选/可丢弃"| SnapPacks
```

---

## 3. 身份、内容边界与版本仲裁

### 3.1 稳定内容身份（与日期/目录/标题解耦）

- 每条日记与知识笔记**必须**拥有全局唯一的 UUID v4（小写标准 `D` 格式，36 字符）。
- 协议**严禁**将自然月份、年份、日记日期、标题、分类、目录或物理存储位置（基础包 vs 独立版本）作为内容身份或路由分区键。
- 修改标题、正文、日期、类型、目录、标签或将条目从基础包修改为独立版本时，**必须**保持同一 UUID，仅生成新的 `semanticHash` 与 `parentHash`。
- **同步对象归属**：
  - **权威正文对象（必须携带 `loc`）**：`entry`（日记/笔记聚合信封）、`template`（用户自定义模板）。
  - **内联小对象（随清单携带 `pl`，不得携带 `loc`）**：`category`、`directory`、`book`、`setting`（白名单键）。
  - **加密附件实体**：`attachments/{randomObjectId}`，内容版本仅引用随机 `objectId`，不含明文哈希。
  - **终态记录**：`tombstone`（永久删除墓碑，阻止同 ID 复活）。
  - **不进入权威同步**：FTS 搜索索引、可重建反向链接图、缩略图/渲染缓存、临时草稿、UI 折叠状态。
  - **回收站软删除**：普通版本（`del: true`），沿用版本仲裁规则。
  - **身份与传输字节区分**：排序稳定仅保证未重新加密时的字节确定性；AES-256-GCM 使用随机 nonce，**同一逻辑内容重新加密后传输字节与 `sha256` 会变化，但 `semanticHash` 保持不变**。

### 3.2 五类序号与版本号严格区分

| 名称 | 作用域 | 递增规则 | 用途 | 禁止用途 |
| --- | --- | --- | --- | --- |
| `publishSeq` | 全局逻辑（内容版本） | 首次进入同步时取 `maxObservedSeq + 1` 并持久化，之后不可变 | `SyncMergeCore` 逐 ID 仲裁主键 | 禁止重试、重包、基线刷新或恢复时重编号 |
| `rootRevision` | 每设备根索引 | 作者每次发布 `roots/{deviceId}.json` 时 `+1` | 防回滚水位、检测根分叉 | 禁止跨设备比较内容新旧 |
| `deltaSeq` | 每设备增量链 | 从 `1` 开始连续递增；刷新基线后 `baseSeq = lastDeltaSeq`，新增量从 `baseSeq + 1` 继续 | 增量连续性校验、缺口检测、追赶水位 | 禁止跨设备比较或跳过缺口 |
| `baseGeneration` | 每设备基础清单 | 每次重建基础清单时 `+1` | 标识当前基础清单代次 | 禁止替代 `deltaSeq` |
| `snapGeneration` | 每设备快照根 | 每次重分桶或全量重建快照索引时 `+1` | 标识可丢弃快照版本 | 禁止影响权威合并结果 |

### 3.3 逐 ID 合并与墓碑规则（保留现行语义）

1. **终态墓碑优先**：任意已验证设备存在有效永久删除墓碑时，无论描述符 `publishSeq` 多大，均判定为永久删除，禁止复活。
2. **分类墓碑约束**：`entry` 引用已被永久删除的 `category` 时，本地落库强制将 `CategoryId` 置为 `null`。
3. **祖先消除**：先按 `semanticHash` 去重（保留最大 `publishSeq` 并并集祖先链 `anc`），再严格消除被其他候选的 `parentHash`/`anc` 单向覆盖的祖先版本。
4. **发布序全序**：幸存者按 `(publishSeq 数值, deviceId 字典序, semanticHash 字典序)` 降序取胜者。并发相同 `publishSeq` 不承诺与服务器实际接收先后一致，但保证所有设备收敛一致。
5. **缺失不等于删除**：远端文件 404、PROPFIND 漏列、包校验失败、以及设备在新基础清单中不再列出某历史候选，均**不得**被直接解释为用户删除。

---

## 4. 协议版本定义、旧端隔离证据与多模块共存

### 4.1 `library.json` 标记与旧端实际代码核查

V4 库在 `shiguang-sync/library.json` 中写入：
- `format = "shiguang-content-sync"`
- `schemaVersion = 4`
- `minReaderVersion = 4`、`minWriterVersion = 4`
- `mode = "base-delta-hybrid"`

**对已发布旧客户端代码的逐入口核查证据**：

| 旧端入口 | 源码证据 | 遇到 V4 `library.json` 的实际行为 | 风险定性 |
| --- | --- | --- | --- |
| 正常同步 / 绑定 / 加入 | `SyncEngine.cs:450, 838, 1818`、`SyncEngineB3.cs:87, 125, 136, 226, 235, 427, 436`、`SyncManifest.cs:253, 754` | `SyncManifest.SupportsSchema(4)` 返回 `false` → **立即返回 `UpgradeRequired`，不读写权威目录** | 低（已拦截） |
| 能力探测（加入快捷路径） | `WebDavCapabilityProbe.cs:194-201` | `TryExistingLibraryAsync` 仅判断 `marker.Mode is SyncMode.Central or SyncMode.Sharded`，**未调用 `SupportsSchema`** → 返回 `null` → 回退执行完整探测 `RunAsync` | **中：会在 `shiguang-sync/` 下创建临时 `.probe-<guid>/probe.txt`**（尝试清理，失败可能残留惰性空目录），但**不改写** `library.json` 或 `content/v4/` |
| 旧端显式重置/重新初始化 | `SyncEngine.cs:350-402` | 读取到已有 `library.json` 时返回 `AlreadyInitialized`（除非 `InitializePendingLibraryKey` 命中本机未完成 ID） | 低 |
| 在途旧写（迁移期间） | 若旧端在切换前已缓存旧 `marker` 与 `sharded` 路径 | 可能在迁移切换窗口内继续写入旧 `manifests/` 与旧 `entries/` | **高：必须在迁移流程中要求停旧写入并做最后一次变化核对** |

**隔离策略（不假定旧端可被修改）**：
1. V4 权威数据全部置于独立子树 `shiguang-sync/content/v4/`，不复用旧 `manifests/`、`entries/`、`templates/`、`bootstrap/`。
2. 针对 `WebDavCapabilityProbe` 的临时 `.probe-<guid>/` 写入：V4 引擎完全忽略 `.probe-*` 目录，不视其为错误或权威数据；**不得**宣称“旧端在所有入口绝对零 HTTP 写入”。
3. 若用户在测试/旧端发现 `shiguang-sync/.probe-*` 残留，不影响 V4 正确性。

### 4.2 最小服务器能力前提与多模块隔离

- **不依赖**：强 `ETag`、`If-Match` / `If-None-Match` 条件写、原子 `MOVE`、跨设备全局锁。
- **最小依赖**：`PROPFIND Depth: 1` 可列举 `manifests/roots/`（通常 `≤ 16` 个文件）；`PUT` 后 `GET` 可回读刚写入字节；TLS 证书有效（或显式确认局域网 HTTP）。
- **多模块隔离**：`accounting/v2/` 与 `vault/v1/` 保持独立目录、版本、密钥、主密码校验和 SQLite 状态表。共用 `WebDavRequestGate`（4 并发 / 30 分钟 500 次），但内容协议切换、迁移失败或重置缓存时**严禁**清空或修改其他模块。

---

## 5. 云端目录结构与文件命名规则

```text
shiguang-sync/
├── library.json                                         # [V4标记] 初始化时创建一次；旧库显式迁移时按 §12 切换
├── content/
│   └── v4/
│       ├── manifests/
│       │   ├── roots/
│       │   │   └── {deviceId}.json                      # [单写者可变] 每设备小型根索引
│       │   ├── base/
│       │   │   └── {deviceId}/
│       │   │       └── b-{baseGen:D6}-{sha256}.json.gz  # [不可变] GZip压缩基础清单
│       │   └── deltas/
│       │       └── {deviceId}/
│       │           └── d-{deltaSeq:D8}-{sha256}.json    # [不可变] 增量批次
│       ├── body/
│       │   ├── packs/
│       │   │   └── p-{sha256}.bin                       # [不可变] 权威初始基础正文包 (SGPACK01)
│       │   └── entries/
│       │       └── e-{sha256}.bin                       # [不可变] 独立正文版本文件
│       └── bootstrap/
│           ├── heads/
│           │   └── {deviceId}.json                      # [单写者可变·可丢弃] 快照根索引
│           ├── indexes/
│           │   └── i-{sha256}.json.gz                   # [不可变·可丢弃] 分桶快照索引
│           └── packs/
│               └── s-{sha256}.bin                       # [不可变·可丢弃] 累积恢复快照包 (SGSNAP01)
├── attachments/
│   └── {randomObjectId}                                 # [不可变] 阶段2加密附件（与旧协议复用）
├── accounting/v2/...                                    # [独立模块] 保持不变
└── vault/v1/...                                         # [独立模块] 保持不变
```

**路径安全约束**：`{deviceId}` 必须为小写 UUID v4（36 字符）；`{sha256}` 必须为 64 位小写 hex；解析索引路径时**必须**拒绝绝对路径、`..`、反斜杠 `\`、控制字符及越界前缀。正常运行仅对 `manifests/roots/` 和 `bootstrap/heads/` 执行 `PROPFIND`。

---

## 6. 文件契约、二进制格式与校验规则

### 6.1 文件大小与数量硬上限总表

| 文件 | 权威性 | 写入者 | 可变性 | 单文件上限 | 编码与认证 |
| --- | --- | --- | --- | --- | --- |
| `library.json` | 权威 | 初始化端/迁移端 | 见 §12 | `16 KiB` | UTF-8 JSON |
| `manifests/roots/{deviceId}.json` | 权威 | 仅对应 `deviceId` | 可变（覆盖+回读） | **`256 KiB`**（最多 **128** 条 delta 引用） | UTF-8 JSON + `HMAC-SHA256` |
| `manifests/base/{deviceId}/b-{gen}-{sha}.json.gz` | 权威 | 仅对应 `deviceId` | 不可变 | 压缩 **`64 MiB`** / 解压 **`128 MiB`** | GZip(UTF-8 JSON) + SHA-256 + `HMAC` |
| `manifests/deltas/{deviceId}/d-{seq}-{sha}.json` | 权威 | 仅对应 `deviceId` | 不可变 | 单批未压缩 **`4 MiB`** | UTF-8 JSON + SHA-256 + `HMAC` |
| `body/packs/p-{sha}.bin` | 权威 | 任意写入端 | 不可变 | 目标 `4 MiB` / 硬上限 **`8 MiB`**（完整编码后） / **`2,000` 条** | `SGPACK01` + 字节 SHA-256 |
| `body/entries/e-{sha}.bin` | 权威 | 任意写入端 | 不可变 | 硬上限 **`16 MiB`** | 原始密文信封字节 + SHA-256 |
| `attachments/{randomObjectId}` | 权威 | 任意写入端 | 不可变 | 按现行附件策略 | 阶段 2 `SGATT` 密文 |
| `bootstrap/heads/{deviceId}.json` | **可丢弃** | 仅对应 `deviceId` | 可变（覆盖+回读） | **`1 MiB`** | UTF-8 JSON + `HMAC-SHA256` |
| `bootstrap/indexes/i-{sha}.json.gz` | **可丢弃** | 仅对应 `deviceId` | 不可变 | 压缩 **`4 MiB`** / 解压 **`32 MiB`** | GZip(UTF-8 JSON) + SHA-256 |
| `bootstrap/packs/s-{sha}.bin` | **可丢弃** | 任意/对应设备 | 不可变 | 目标 `4 MiB` / 硬上限 **`8 MiB`** / `2,000` 条 | `SGSNAP01` + SHA-256 |

### 6.2 `loc` 定位字段契约

- **`entry` 与 `template` 必填 `loc`**：
  - 独立版本：`{ "k": "entry", "sha": "<64hex>", "len": 5120 }` → `content/v4/body/entries/e-{sha}.bin`
  - 包内条目：`{ "k": "pack", "pack": "<64hex>", "off": 103, "len": 5120, "sha": "<64hex>" }` → `content/v4/body/packs/p-{pack}.bin` 的 `[off, off+len)` 字节切片（`off` 为从文件字节 0 起算到 `payload` 首字节的绝对偏移；`len` 仅含 `payload` 字节，不含尾部 32 字节 SHA-256；首帧为 `entry` 时标准帧头为 `12 + 91 = 103` 字节。注：此处的 `len: 5120` 为独立单条目演示值，与 §6.3 双条目黄金向量 `len: 100 / 200`、总长 `561` 字节是不同样例）
- **`category`、`directory`、`book`、`setting`**：**禁止**携带 `loc`，内容位于 `pl`。
- `loc` **不参与** `semanticHash` 计算。

### 6.3 `SGPACK01` 权威正文包精确二进制格式

**编码约定**：全部整数为**小端序**；UTF-8 字符串无 BOM、无结尾 `\0`；单条 `payload` 为原始加密版本文件字节；`entryCount` 必须满足 `1 <= count <= 2000`（**禁止空包**）；整包**完整编码后总字节数**必须 `<= 8 MiB`（即使单篇 `payload` 恰好为 `8 MiB`，加上包头与帧开销后超过 `8 MiB`，**必须**改走 `body/entries/e-{sha}.bin` 独立文件，独立文件上限 `16 MiB`）。

| 偏移范围 | 字段 | 类型/长度 | 说明 |
| --- | --- | --- | --- |
| `0..8` | `magic` | ASCII 8B | 固定 `"SGPACK01"` |
| `8..12` | `entryCount` | `int32` LE (4B) | `1 <= entryCount <= 2000` |
| 重复 `entryCount` 次： | | | |
| `+0` | `typeLen` | `uint8` (1B) | `entry` = 5，`template` = 8 |
| `+1` | `type` | UTF-8 | 仅允许 `"entry"` 或 `"template"` |
| `...` | `idLen` | `uint8` (1B) | UUID `D` 格式固定 36 |
| `...` | `id` | UTF-8 | 小写标准 UUID v4 |
| `...` | `hashLen` | `uint8` (1B) | base64url 语义哈希固定 43 |
| `...` | `semanticHash` | UTF-8 | 43 字符 |
| `...` | `payloadLen` | `int32` LE (4B) | `1 <= payloadLen <= 8 MiB - header` |
| `...` | `payload` | `payloadLen` B | **描述符 `loc.off` 指向此处首字节** |
| `...` | `payloadSha256` | raw 32B | `SHA256(payload)` 原始摘要 |

**可人工复算的双条目示例**：
- 包头：`8 (magic) + 4 (entryCount=2)` = `12` 字节（当前偏移 `12`）。
- 条目 1（`entry`, `id=36B`, `hash=43B`, `payloadLen=100B`）：
  - 帧头：`1 + 5 + 1 + 36 + 1 + 43 + 4 = 91` 字节。
  - 条目 1 `payload` 绝对偏移 **`loc.off = 12 + 91 = 103`**，`loc.len = 100`。
  - 尾部 `payloadSha256` 占 `[203, 235)`（32 字节）。下一偏移 `235`。
- 条目 2（`template`, `id=36B`, `hash=43B`, `payloadLen=200B`）：
  - 帧头：`1 + 8 + 1 + 36 + 1 + 43 + 4 = 94` 字节。
  - 条目 2 `payload` 绝对偏移 **`loc.off = 235 + 94 = 329`**，`loc.len = 200`。
  - 尾部 `payloadSha256` 占 `[529, 561)`（32 字节）。
- **整包总长度 = `561` 字节**。读取端**必须**拒绝：魔数错误、`entryCount <= 0`、负数长度、重复 `(type, id)`、偏移/长度整数溢出、截断、尾部多余字节以及 SHA-256 不匹配。

**与现行 `SGSNAP01`（`DiarySnapshot.cs`）的边界**：`SGPACK01` 为**权威正文包**，格式字段与 `SGSNAP01` 一致但魔数不同（防止混用），且 `SGPACK01` 的 `loc.off` 必须从包头准确写入清单；`SGSNAP01` 仍为**可丢弃恢复快照缓存**，允许在无索引或损坏时整包丢弃并回退权威 `loc`。

### 6.4 密码学隔离与输入验证

- 复用 `DiaryEncryptionSession` AES-256-GCM 与 HKDF 派生的 `syncKey`；V4 域分离标签：`shiguang/diary-sync/v4/{root|base|delta|snap-head}`。
- 区分 `semanticHash`（逻辑内容，43 字符 base64url）与 `sha256`（物理原始字节，64 位小写 hex）。
- 所有下载走 `GetBoundedAsync(path, maxBytes)` 流式限长；GZip 解压使用带字节硬上限的流式解压器；JSON 拒绝重复键、非法字段类型、未知 `schemaVersion > 4` 或不匹配的 `libraryId`/`deviceId`/`keyFingerprint`。

---

## 7. 正文存储与确定性分桶累积快照

### 7.1 D-Hybrid 权威正文规则

- **空库初始化**：写入 `library.json`，无历史数据时不创建空基础包。
- **已有库批量导入**：按 `(objectType, objectId)` 排序打包为 `SGPACK01`（目标 `4 MiB`、硬上限 `8 MiB` / `2,000` 条）。
- **日常新增/修改**：始终写独立不可变 `body/entries/e-{sha}.bin`（单篇正文在典型 ~5 KiB 场景下本身仅约 `1.04×` 开销，**不计入**清单、回读、HTTP 头和周期性基线重建摊销）。修改基础包旧文时仅写独立文件并更新增量 `loc`，绝不重写基础包。
- **超大单篇**：完整编码加帧后 `> 8 MiB` 的条目走独立文件（`<= 16 MiB`）；附件走 `attachments/{randomObjectId}`。

### 7.2 确定性分桶快照索引路由

**选定唯一路由规则**：对任意 `(objectType, objectId)`，计算：
```text
bucket = uint32_be(SHA256(UTF8(objectType + "|" + objectId))[0..4]) % head.bucketCount
```
`head.bucketCount` 为 `2` 的幂（初始为 `1`，当单个分块解压后接近 `32 MiB` 或压缩后接近 `4 MiB` 时翻倍重建并 `snapGeneration + 1`）。

**`head.json` 路由表结构**：
```json
"bucketCount": 4,
"indexChunks": [
  { "bucket": 0, "path": "content/v4/bootstrap/indexes/i-<sha>.json.gz", "bytes": 41200, "rawBytes": 182000, "sha256": "<sha>", "itemCount": 512 }
]
```
**查找给定 `(t, id, semanticHash)` 流程**：
1. 仅读取 `head.json`（`<= 1 MiB`）。
2. 计算 `bucket = uint32_be(SHA256(t + "|" + id)[0..4]) % head.bucketCount`。
3. 仅在 `head.indexChunks` 中找到 `bucket` 对应的**唯一分块**（无对应分块即未命中，无需下载其他分块）。
4. 下载并校验该分块（限长 + GZip 限长 + SHA-256），按 `(t, id, semanticHash)` 精确查找 `{ packSha256, off, len, payloadSha256 }`。
5. **部分拉取**（如拉取 20 篇缺口）仅下载命中到的分块与对应包；**首次全量恢复**按需读取所有存在数据的分块（跨设备引用同一 `s-{sha}.bin` 时去重只下载一次）。
6. 任何分块/快照包损坏或 404 时，仅受影响条目回退权威 `loc`；401/403/429 与取消立即上抛。

### 7.3 快照触发与小包压实规则

| 参数 | 初始值 | 说明 |
| --- | --- | --- |
| `SnapshotProbeMinPulls` | `16` 条 | 本轮需拉取 `entry`/`template` `< 16` 条时不探测 `bootstrap/heads/` |
| `SnapshotDeltaThreshold` | `128` 条 | 未覆盖独立版本达到 `128` 条时生成一个新快照包 |
| `SnapshotPackTargetBytes` | `4 MiB` | 打包/压实目标容量 |
| `SnapshotSmallPackCeiling` | **`2 MiB`** | **仅 `< 2 MiB` 的快照包具备压实资格**；`>= 2 MiB` 视为已成熟封存包，禁止重复压实 |
| `SnapshotCompactionTrigger` | **`64` 个合格小包** | 当某设备快照中合格小包数 `>= 64` 时启动一次压实任务，冻结本次选中的源包集合 |
| `SnapshotCompactionBudget` | 每轮最多合并 16 个小包 | 冻结集合后，后续轮次即使剩余数量低于 64 也要继续处理，直至选定集合全部完成；新生成的包不进入本任务，新增小包留给下次任务；避免单轮维护耗尽 500 次请求预算；失败则保留原 `head.json` 与原分块，下次重试 |

**边界行为示例**：
- **100 个大包（各 `3.8 MiB`）+ 1 个小包（`0.4 MiB`）**：合格小包数 = `1 < 64` → **不触发压实**，100 个大包零重写。
- **100 个大包 + 64 个小包（各 `0.4 MiB`）**：合格小包数 = `64 >= 64` → 启动压实任务并冻结这 64 个小包 ID，按每轮最多处理 16 个输入包推进（即使第 2 轮起剩余 `< 64` 也继续执行）。若每轮独立封包，实际输出包数随每轮实际字节和封包边界决定（按内容完整、旧大包零重写、每轮上限 `<= 16` 验收，不硬编码“恰好 7 包”）；100 个大包引用原样保留、零重写。

---

## 8. 增量清单维护与统一限制

### 8.1 软阈值与硬上限（全文唯一口径）

| 指标 | 软阈值（安排后台基线刷新） | 硬上限（根引用/文件上限） |
| --- | --- | --- |
| 增量批次数量（`deltas[]`） | **`64` 批** | **`128` 批**（`roots/{deviceId}.json` 必须容纳 128 条） |
| 累计未压缩增量字节 | **`4 MiB`** | **`8 MiB`** |
| 单批增量未压缩字节 | — | **`4 MiB`**（超过则拆分或拒写单条超大描述符） |
| 根索引文件自身 | — | **`256 KiB`**（128 条 delta 引用约 ~34 KiB，预留充足余量） |
| 基础清单（GZip） | — | 压缩 **`64 MiB`** / 解压 **`128 MiB`** |

### 8.2 边界状态行为

- **第 64 批或累计 `>= 4 MiB`**：正常发布该增量后，标记 `needsBaseRefresh = true`，安排低优先级后台基线刷新。
- **第 65～127 批（刷新因弱网/计费网/低电量/预算 `< 30` 延期）**：继续允许普通小增量提交，不无提示阻塞编辑或强行触发百兆传输。
- **达到硬上限（第 128 批或累计 `>= 8 MiB`）**：停止向 `deltas[]` 追加第 129 批；**本地编辑继续完全可用并标记为待同步**，同步状态页提示“同步索引已达上限，正在整理后继续上传”。先完成基线刷新，再将积压编辑以 `seq = newBaseSeq + 1` 发布。
- **基线刷新失败或期间新增编辑**：刷新失败保留原 `base` 与 `deltas[]`，指数退避重试；刷新进行期间用户产生的新编辑保持 `Dirty = 1`，绝不遗漏。

---

## 9. SQLite 持久化逻辑设计与读写分离水位

> 本阶段不执行任何 DDL。保留原 4 张拟议逻辑表并明确补充 `SyncPendingApplies` 与 `SyncSnapshotCoverage` 职责。**所有 V4 表均以 `ContextKey`（`SHA256(ServerBindingFingerprint + "|" + LibraryId + "|" + KeyFingerprint)`）作为隔离前缀**，换绑、换库或密钥变更时自动隔离，防止复制库或旧回调串写。

### 9.1 物理映射方案（5 张轻量化表 + 复用现有表，不强行建 6 张）

- **复用现有表**：`SyncState`（本地业务状态 + `LastSyncedHash` + `Dirty`）、`SyncTombstones`（永久删除墓碑）、`SyncMeta`（设备身份、绑定、HLC、退避）。
- **新增 5 张拟议物理表**：

| 表名 | 主键 / 索引 | 核心字段 | 职责与生命周期 |
| --- | --- | --- | --- |
| `SyncRemoteDevices` | PK `(ContextKey, DeviceId)` | `ObservedRootRev`, `ObservedRootSha256`, `ObservedDeltaSeq`, `AppliedRootRev`, `AppliedBaseGen`, `AppliedDeltaSeq`, `Retired`, `UpdatedAtUtc` | **读写分离核心**：`Observed*` 表示已验签并写入待办的远端进度；`Applied*` 表示**其内容已全部本地落库**的连续水位 |
| `SyncRemoteCandidates` | PK `(ContextKey, DeviceId, ObjectType, ObjectId)`<br/>IX `(ContextKey, ObjectType, ObjectId)`<br/>IX `(ContextKey, DeviceId, BaseGen)` | `BaseGen`, `SourceDeltaSeq`, `SemanticHash`, `ParentHash`, `PublishSeq`, `EditHlc`, `Deleted`, `IsTombstone`, `LocJson`, `PayloadJson`, `AncJson`, `ExtJson` | 各设备 authored 候选完整信息（含内联 `pl`、扩展、祖先、定位、墓碑），支持基线替换时按 `BaseGen` 差集清理 |
| `SyncPendingApplies` | PK `(ContextKey, DeviceId, ObjectType, ObjectId, SourceDeltaSeq)`<br/>IX `(ContextKey, Status, SourceDeltaSeq)` | `TargetHash`, `IsTombstone`, `Status` (`pending`/`downloading`/`done`/`superseded`), `RetryCount`, `LastErrorKind` | **待应用对象持久化队列**；正文/附件落库确认后标 `done`，空批次可直接推进水位；若同 ID 被更高版本覆盖则标 `superseded` |
| `SyncCommitIntents` | PK `(ContextKey, IntentId)` | `DeviceId`, `PrevRootRev`, `PrevRootSha256`, `TargetRootRev`, `TargetDeltaSeq`, `BaseGen`, `CommittedVersionsJson`, `StagedDeltaPath`, `StagedRootPath`, `DeltaSha256`, `RootSha256`, `Status` (`prepared`/`delta_uploaded`/`root_published`/`acked`) | **持久化可重放密文引用**（`no-backup/sync-staging/` 下已加密字节文件，避免随机 GCM 重加密改变 SHA-256）及确切前驱/目标元数据 |
| `SyncSnapshotState` | PK `(ContextKey, DeviceId)` | `SnapGen`, `HeadRev`, `HeadSha256`, `BucketCount`, `CoveredCount` | 重启复用已验证快照根状态 |

- **`SyncSnapshotCoverage` 职责映射（不单独建第 6 张表）**：直接复用 `SyncRemoteCandidates` 增加可重建可选列 `SnapPackSha`, `SnapChunkSha`（或由本地可丢弃缓存文件按 `bucket` 重建）。当快照缓存失效时仅清空该两列，**不影响权威候选与水位**。

### 9.2 增量同步核心伪代码（严格读写分离）

```text
function SyncRoundV4(trigger, ctx, ct):
    if not session.IsUnlocked: return LockedPaused
    if encryptionGateBlocks(): return EncryptionRequired
    if not CheckDebounceAndBackoff(trigger): return Skipped
    marker = GetAndVerifyLibraryMarker(ctx.binding)
    if marker.SchemaVersion != 4 or marker.Format != "shiguang-content-sync":
        return UpgradeRequired
    contextKey = ComputeContextKey(ctx.binding, marker.LibraryId, session.SyncKeyFingerprint)

    // 1. 优先对账本机未完成提交意图
    intent = store.LoadPendingIntent(contextKey, ownDeviceId)
    if intent != null: ReconcileOwnCommitIntent(contextKey, intent, ct)

    // 2. 列举根索引并检查已知设备完整性（注：首次加入无法识别永久漏列）
    remoteRoots = dav.List("content/v4/manifests/roots/", ct)
    ValidateNoKnownDeviceMissing(contextKey, remoteRoots)
    changedDevices = []
    for each rootFile in remoteRoots:
        devId = ParseDeviceId(rootFile.Name)
        localDev = store.GetRemoteDevice(contextKey, devId) // 每设备独立加载！
        rootBytes = dav.GetBounded(rootFile.Path, 256 KiB, ct)
        root = VerifyRootStrict(rootBytes, marker, devId, localDev)
        if localDev == null
           or root.RootRevision != localDev.ObservedRootRev
           or Sha256(rootBytes) != localDev.ObservedRootSha256:
            changedDevices.Add((devId, localDev, root, rootBytes))

    // 3. 空转快路径：必须全部为空且缓存可信，才零反序列化返回
    hasPendingApplies = store.HasPendingApplies(contextKey)
    dirtyLocals = store.LoadDirtyObjects(batchCap)
    if changedDevices.IsEmpty and not hasPendingApplies and dirtyLocals.IsEmpty
       and intent == null and not NeedsForcedRecovery(contextKey):
        return NoChange // 实测口径：descriptorsDeserializedPerRound == 0

    // 4. 远端已读阶段：下载新 base/delta（网络等待期间不持有 SQLite 写事务！）
    for each (devId, localDev, root, rootBytes) in changedDevices:
        if root.BaseRef != null and (localDev == null or root.BaseRef.Gen != localDev.AppliedBaseGen):
            baseData = DownloadAndVerifyBaseToStaging(root.BaseRef, ct) // 完整验证后才进事务
            store.InTransaction(() =>
                // 计算消失的旧候选并重新归并（消失≠删除！）
                vanishedKeys = ReplaceBaseCandidatesAndDiff(contextKey, devId, root.BaseRef.Gen, baseData)
                EnqueuePendingApplies(contextKey, devId, baseData.ChangedKeys ∪ vanishedKeys, root.BaseRef.Seq)
                UpdateObservedWatermark(contextKey, devId, root, rootBytes, root.BaseRef.Seq)
            )
        appliedOrObserved = GetObservedSeq(contextKey, devId)
        ValidateContinuousDeltaSeq(root, appliedOrObserved)
        for each dref in root.Deltas where dref.Seq > appliedOrObserved:
            delta = DownloadAndVerifyDeltaBounded(dref, 4 MiB, ct)
            store.InTransaction(() =>
                UpsertCandidates(contextKey, devId, delta.Upserts, delta.Tombstones, dref.Seq)
                EnqueuePendingApplies(contextKey, devId, delta.ChangedKeys, dref.Seq) // 空批次也推进Observed
                UpdateObservedWatermark(contextKey, devId, root, rootBytes, dref.Seq)
            )

    // 5. 本地应用阶段：从 SyncPendingApplies 读取待办（重启后无远端变化也能续传！）
    pendingItems = store.LoadPendingApplies(contextKey, limit: batchCap)
    if pendingItems.NotEmpty:
        winnersToPull = ReduceWinnersForPendingKeys(contextKey, pendingItems)
        snapCache = winnersToPull.Count >= 16 ? TryLoadBucketedSnapshots(winnersToPull, marker, ct) : Empty
        for each item in winnersToPull:
            DownloadAndVerifyBodyAndAttachments(item, snapCache, ct) // 不持有写事务
            if ctx.IsStaleOrLocked(): return AbortedByContextChange
            store.InTransaction(() =>
                ApplyObjectIfNotSupersededByLocalEdit(contextKey, item)
                MarkPendingApplyDone(contextKey, item)
                AdvanceContiguousAppliedDeltaSeq(contextKey, item.DeviceId) // 仅越过连续已完成批次！
            )

    // 6. 发布本地脏变更
    if dirtyLocals.NotEmpty:
        PublishDirtyBatchV4(contextKey, dirtyLocals, marker, ct)

    // 7. 低优先级可跳过维护
    MaybeRunDeferredMaintenance(contextKey, ct)
```

---

## 10. 提交对账与条件确认

### 10.1 重启对账四种结果（禁止盲目覆盖新根）

读取 `SyncCommitIntents`（状态非 `acked`）后，执行 `GET roots/{ownDeviceId}.json`：

| 远端当前根状态 | 处理方式 |
| --- | --- |
| 等于 `PrevRootSha256`（前驱） | 远端尚未提交：复用 `StagedDeltaPath`/`StagedRootPath` 中的**同一密文文件**重试上传并回读校验 |
| 等于 `TargetRootSha256`（目标） | 服务端已落盘（响应丢失）：**直接补记本地确认**，绝不重发新版本号 |
| `RootRevision > TargetRootRev` | 检查远端链中是否已包含本意图的 `DeltaSha256`；若包含则确认意图，否则视为并发分叉 → `IntegrityStopped` |
| `RootRevision == TargetRootRev` 但字节不同 | 疑似**设备身份复制双写**：立即停止写入并报 `IntegrityStopped` |

### 10.2 同步期间再次本地编辑的条件确认

- 若提交时 `SyncState.SemanticHash == committedHash`：原子更新 `LastSyncedHash = committedHash, Dirty = 0`。
- 若提交期间用户再次编辑（`SemanticHash != committedHash`）：**仅更新 `LastSyncedHash = committedHash`（使其成为新编辑的基线/父版本），保留 `Dirty = 1` 与新 `SemanticHash`**，留待下一轮提交。
- 任何回调在执行本地事务前**必须**校验 `ctx.BindingGeneration` 与 `session.IsUnlocked`，换绑或锁定后严禁推进新库。

---

## 11. 垃圾回收证据与安全边界

| 对象类别 | 可自动删除的必要证据 | 绝对禁止删除条件 | 无法证明安全时的默认策略 |
| --- | --- | --- | --- |
| 权威正文包 `p-*.bin` / 独立 `e-*.bin` | 所有**已知活跃设备**的候选集均不再引用该哈希，且无未完成 `SyncPendingApplies` 或 `SyncCommitIntents` | 仍被任意设备引用；或存在长期离线/未知本地意图的设备 | **默认禁用权威对象自动删除**（说明：存储可能随长期修改持续增长，未来需用户显式退役离线设备后方可清理） |
| 旧基础清单 `b-*.json.gz` / 旧增量 `d-*.json` | 已被新 `baseGen` 替代，且经过候选宽限期（如 30 天） | 任何已知设备 `AppliedBaseGen` 仍指向旧代次 | 默认保留 |
| 可丢弃快照包 `s-*.bin` / 索引 `i-*.json.gz` | 已完全退出本机 `head.json` 且超过候选宽限期（如 14 天） | 仍被本机 `head.json` 引用 | 允许保守清理本机已失引快照（失败忽略，不影响权威数据） |

> 声明：客户端**无法读取其他离线设备的本地 `SyncCommitIntents`**，因此 14 天/30 天仅是候选宽限期，**绝不等于安全删除证明**。

---

## 12. 旧库迁移：可恢复分阶段切换流程

针对 `library.json` “仅创建一次”与“V3→V4 迁移升级”的语义区分：
- **新建库**：使用 create-only 语义创建一次。
- **V3→V4 显式迁移**：采用**分阶段可恢复切换**（坚果云无原子替换，**不宣称原子切换**）：
  1. **完整备份**：本地导出加密 SQLite 备份 + 记录旧 `library.json` 与云端清单摘要。
  2. **停旧写入**：向导要求关闭或升级所有绑定设备，确认无在途旧提交。
  3. **隔离构建**：在 `content/v4/` 下生成 `p-*.bin`、GZip `base`、`roots/`，**此时顶层 `library.json` 仍为旧版（旧端可正常运行）**。
  4. **完整恢复核验**：使用临时状态验证新构建的 `content/v4/` 能完整还原所有 UUID、语义哈希、附件引用、软删除、墓碑及非正文小对象，且 `accounting/v2/`、`vault/v1/` 毫发无损。
  5. **最后一次变化核对**：重读旧端清单，确认构建期间无旧端晚写；若有晚写则增量补齐后重验。
  6. **持久化切换意图 → 写入 `library.json (v4)` → 强制回读校验 → 确认**：若写入超时/截断/进程崩溃，重启后先读 `library.json` 对账（仍为 v3 则可安全重试或回退；已为 v4 且回读一致则完成确认）。
  7. **切换后保护**：切换后若已产生 V4 新增数据，**优先修复 V4**，禁止未经完整数据保全即强行降级回旧标记。

---

## 13. 资源预算与请求上界分析

以下明确区分**历史实测**、**条件算术估算**与**设计验收目标**（按单设备 `500` 次/30 分钟，含 `marker`、`PROPFIND`、`roots`、`base`、`deltas`、`heads`、`index-chunks`、快照包、基础包及尾部）：

| 场景 | 规模与设备 | 无增量（新鲜基线） | 64 批（软阈值） | 128 批（硬上限） | 口径说明 |
| --- | --- | --- | --- | --- | --- |
| 空转无变化 | 100k / 1–3 设备 | `2–4` 次（`~1–3 KiB`） | `2–4` 次 | `2–4` 次 | 协议计算（仅根无变化时） |
| 日常改 1 篇（写入端） | 100k / 1 设备 | `7–8` 次（清单 `~8.3 KiB`） | 同左 + 触发后台刷新 | 阻塞上传直至刷新 | 正文 S3-B + 清单 S3-D 估算 |
| 10k 冷恢复（快照完整） | 10k / 1 设备 | `1 + 1 + 1 + 1 + 0 + 1 + 1 + 1 + 77 + 1 + 94 = 179` 次* | `179 + 64 = 243` 次 | `179 + 128 = 307` 次 | **条件估算**（*基于 S3-C `177` 扣重并改按分桶索引估算） |
| 10k 冷恢复（快照完整） | 10k / 3 设备 | `~183` 次 | `~183 + 192 = 375` 次 | `~183 + 384 = 567` 次（**超 500，需跨窗口续传**） | **条件算术估算**（未计入重试与附件） |
| 10k 冷恢复（单包损坏） | 10k / 1 设备 | `~307` 次 | `~371` 次 | `~435` 次 | **条件估算**（约 128 条回退 `loc`） |
| 100k 冷恢复（已压实快照） | 100k / 1–3 设备 | 约 `120–260` 次（视包容量） | `120–260 + 64/192` | 最高可超 `500`（**断点续传**） | **条件估算**（目标，待 S4-D 实测） |

> 补充：若出现 **128 批硬上限 × 3 设备**，或含大量附件与失败重试，**必然突破单 30 分钟 500 次窗口**；客户端通过 `SyncPendingApplies` 按批落库并进入 `WaitingForBudget`，窗口恢复后断点续传，**不承诺单一窗口内完成**。

---

## 14. 后续开发阶段与模块边界

| 阶段 | 目标 | 主要模块/接口归属 | 退出条件 |
| --- | --- | --- | --- |
| **S4-B** | 正文包与分层快照编解码层 | `Shiguang.Core/Sync`：`IContentPackStore`、`SGPACK01` 编解码、确定性分桶 `DiarySnapshot` 与小包压实逻辑 | 单元测试 + 故障注入通过（含 8 MiB/16 MiB 边界、双条目手工偏移向量、大包不压实） |
| **S4-C** | 增量清单、SQLite 状态与提交引擎 | `Shiguang.Core/Sync`：`IManifestDeltaTransport`、`ContentSyncEngineV4`；`Shiguang.Infrastructure`：5 张逻辑表与 `ISyncV4LocalStore` | 空转 `descriptorsDeserializedPerRound == 0`、断电续传（101 批 A/B/C）、缺口/回滚/分叉拦截通过 |
| **S4-D** | 组合联调与压力验证 | `Shiguang.Tests`：真实 SQLite + 模拟 WebDAV 的 10k/100k 端到端与多设备并发测试 | 满足 `content-sync-acceptance.md` 全部验收线 |
| **S5** | 迁移向导、灰度开关与真机验证 | `Shiguang.App`：分阶段迁移向导与状态投影；坚果云真机双/三端验证 | 真机测试、回退演练通过，旧端兼容确认不影响记账与保险库 |
