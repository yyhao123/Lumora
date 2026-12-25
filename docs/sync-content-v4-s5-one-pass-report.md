# V4 内容同步 S5 报告（应用接入 + 双端真机验证 + 正式切换）

日期：2026-12-25。分支 `feat/directories-ai-mcp`，基线 head `de03e4d`，
本报告随 S5 接入代码一并提交推送至该分支（PR #124）。
规格：`docs/sync-prompts/S5-one-pass.md` + 用户本条消息。
场景限定：全新安装 / 全新库 / 全新云端目录。无旧数据迁移、双写、兼容向导；
程序不自动删除或清空任何本地/云端用户数据；未访问真实坚果云、未用真实凭据、
未安装到真机、未正式发布。记账与保险库独立同步线未改动其协议。

## 结论

V4 引擎已接入应用并完成正式切换：普通构建、Rider 直接运行、正式包
一律走 V4 完成日记/知识条目同步，无新旧选择、无失败回退、无双写；
候选开关、候选横幅与旧日记同步引擎专属代码已删除（见文末
「正式切换与旧引擎清理」）。
双实例生产路径验证通过（建库→第二台仅凭日记口令加入→三篇修改→
双端离线各加一篇收敛五篇→并发→软删/恢复/永久删→重启）。
**真机 + 真实坚果云验证通过（2026-12-25，用户实测）**：电脑建库
3 篇（含图片）→手机凭日记口令加入核对→手机修改 3 篇回同步→双端
离线各加 1 篇收敛 5 篇无重复无丢失→删除/恢复/杀进程重启均正常
（手册：`docs/sync-content-v4-s5b-checklist.md`）。
**1000 篇测试本真机验证通过（2026-12-25，用户实测）**：电脑上传
1000 篇、手机接收最新同步均正常。模拟实测请求数：首传 61 次
（含配置）、手机冷恢复 49 次（含配置）；用户未报耗时，不记录
真机耗时数字。

## 交付物

目录 `artifacts/s5-one-pass/`（已被 .gitignore 忽略，不进仓库）：

| 文件 | 大小 | SHA-256 |
|---|---|---|
| `Shiguang-V4Candidate-Windows-x64-1.0.0.24.zip` | 106,549,353 B | `065f20a35ce80e14f85a13136ab1df21b6d774d6e596031389bf2f9ca670c7a0` |
| `Shiguang-V4Candidate-Android-arm64-1.0.0.24.apk` | 38,141,166 B | `c30c47f39f9372436998a0407fb79811087c1fb1de28ef24e5b8c06fcebb4058` |
| `win-x64/`（ZIP 内容的未压缩目录） | — | — |
| `android/`（publish 原始输出） | — | — |

复现命令（在工作树根目录，串行执行；切换变体前清相关 obj/bin 防陈旧增量）：

```bash
# Windows x64 自包含候选包
TMPDIR=~/bigtmp dotnet publish Shiguang.Desktop/Shiguang.Desktop.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:ShiguangV4Candidate=true -p:DebugType=none \
  -o artifacts/s5-one-pass/win-x64
# 删 win-x64/*.pdb，加 说明.txt，整目录压 zip（exe + shiguang-mcp.exe + Assets 同目录）

# Android arm64 候选 APK（Release、trim 开、AOT 关、debug 测试签名）
TMPDIR=~/bigtmp JAVA_HOME=$HOME/jdk dotnet publish Shiguang.Android/Shiguang.Android.csproj \
  -c Release -r android-arm64 -p:PublishTrimmed=true -p:RunAOTCompilation=false \
  -p:ShiguangV4Candidate=true -p:AndroidSdkDirectory=$HOME/android-sdk \
  -p:JavaSdkDirectory=$HOME/jdk -p:AndroidPackageFormat=apk \
  -p:AndroidKeyStore=true \
  -p:AndroidSigningKeyStore="$HOME/.local/share/Xamarin/Mono for Android/debug.keystore" \
  -p:AndroidSigningKeyAlias=androiddebugkey \
  -p:AndroidSigningKeyPass=android -p:AndroidSigningStorePass=android \
  -o artifacts/s5-one-pass/android
```

隔离方式：Android 独立应用 ID `com.shiguang.app.v4test`（标签
「Shiguang V4测试」，FileProvider/附件 provider authority 同步独立，
数据落 `Android/data/com.shiguang.app.v4test/files/Shiguang`，
Keystore 按应用 UID 隔离）；Windows 数据根 `%LOCALAPPDATA%\Shiguang-V4Test`
（保管状态、staging、MCP 桥配置/管道、安装锁均派生自数据根，自动隔离）。
版本仍为 1.0.0.24 / code 25（版本单一来源未动），靠包名/标签/文件名区分。
已知未隔离的边角：Windows 日志/导出目录与开机自启注册表值名仍用正式名
（候选包里开关自启会覆盖正式包 Run 值——验证时不要在候选包里开自启）；
Android 公共 Download 日志/导出目录与正式版同名（固定名日志镜像会互相覆盖，
不影响数据）；候选包更新检查默认开，会按正式版上报 platform+version 并可能
提示正式版下载（可在设置关掉）。以上均不触碰正式数据，正式切换前应一并处理。

## 接入实现

- **钥匙材料入标记**（此前决定性缺口：新设备无从加入）：V4 `library.json`
  新增可选 `keyMaterial`，内容为既有口令包裹的 `SyncKeyMaterial`
  （不发明新密码学；明文钥匙/口令永不上传）。建库时本地无有效材料直接拒绝
  建库（不建无法加入的库）；旧标记无材料时同钥设备同步回填；口令变更后
  刷新标记（含远端代次更新、本地脏/冲突分支，远端更新时不覆盖并提示对齐）；
  加入时先验口令再采纳，错口令不改动任何数据；材料格式严格校验
  （版本、KDF 参数长度、base64、时间戳），无效即拒绝。
- **生产适配层** `Shiguang.App/Services/V4DiarySyncService.cs`（新，约 850 行）：
  以既有 `SyncResult/SyncStatus/SyncJoinAssessment` 契约实现评估/建库/
  空本加入/同钥合并/导出后清空加入/口令对齐/状态/多轮同步；
  `SyncCoordinator` 候选模式内部分支路由，上层 UI、按钮、触发点零改动。
  清空加入先验远端口令、后清本地；候选模式清空服务端直接拒绝且 UI 隐藏。
- **异库拒绝**：新增 `SyncJoinCase.ForeignLibraryRefused`——目录非空但不是
  V4 库（旧格式/其他数据/损坏或更新版本标记）明确拒绝、停在状态页说明，
  不进「不同钥匙」页、不提供清空选项、原文件不触碰。
- **多轮自动续跑**：一次命令在部分完成且有净进展时自动续轮（上限 256 轮，
  覆盖万篇恢复量级）；缺附件无进展、预算等待、锁定、完整性停止、取消、
  换绑立即停并如实报待同步数；部分完成映射为 Deferred + 明细，
  永不报全部成功。候选轮单飞（自动触发撞轮直接报待同步不排队堆积），
  换绑/忘记/释放推进绑定代次防旧轮写入新绑定。
- **候选配置探针**：替换旧能力 scratch 探针为只读连通/鉴权检查
  （GET 标记→PROPFIND 根；根 404 视为全新空目录），披露/加入决策前不写
  任何东西。局限：基目录不存在与空同步根同为 404，建库 MKCOL 时才如实报错；
  手册要求先在坚果云建好个人同步文件夹。
- **候选模式禁用旧维护**：旧 shard housekeeping/设备清单不运行（防误删
  V4 目录）；代价是记账孤儿镜像清理在候选模式跳过（只少删、不误删）。
- **UI**：同步页候选横幅（明示数据隔离、须用全新空目录）、模式行
  「V4 内容同步（候选版）」、保证行按 V4 实际口径（正文/附件密文；
  标题/日期/分类/标签/目录名明文元数据）、隐藏清空服务端选项与旧 V4
  测试卡（只留一个同步入口）；Deferred/错口令等带明细时显示明细原文，
  不误标为编辑防抖。三语资源同步。
- **Intent 恢复不重传**：PhaseJson 记录每批 artifact 清单（附件+正文累计，
  路径/长度/sha256）；Preparing/BodiesUploaded 恢复时先有界 GET 校验
  已上传对象，字节一致直接复用跳过 PUT 与二次回读，缺失只补传缺失件，
  内容寻址路径出现不同字节则完整性停止、绝不覆盖；>256MiB 制品跳过
  恢复校验走正常 create-only+回读。旧 intent 无清单时按原行为重计划。

## 验证中抓到并修复的真实缺陷

1. **仲裁发布序号丢失（S4 期遗留，数据正确性）**：`SyncObjectDescriptor.
   PublishSeq` 实际存于 `ExtensionData["seq"]`，而
   `ContentV4Descriptor.ToSyncDescriptor()` 与
   `SyncV4CandidateRow.ToSyncDescriptor()` 在初始化器中先赋 PublishSeq、
   后赋 ExtensionData，后者把 seq 抹掉——仲裁时所有候选 seq=0，
   靠随机 deviceId 决胜，新编辑/软删除可能被旧版本复活（双实例实测复现：
   第二台编辑后软删，同步后条目复活为原版）。已修复赋值顺序并加
   8 轮随机 deviceId 循环回归 + 协调器路径回归。
2. **永久删除待同步永不清零**：tombstone 状态行 hash 为 NULL，
   `MarkSyncedAsync` 在途编辑保护误判为新编辑，发布后 dirty 永不清。
   已对 tombstone 行豁免该保护（条目已不存在，无在途编辑可保护）；
   共享存储改动，旧线回归无新增失败（见下）。
3. **子进程崩溃测试在 Release 下从未真跑**（S5-A 遗留测试缺陷）：
   子进程 `dotnet test --no-build` 未带 `-c`，父套件 Release 时子进程
   加载 Debug 程序集直接失败，测试只看到非零退出误以为崩溃发生；
   且 harness `Dispose` 会删共享根目录（Linux 可 unlink 打开中的 SQLite），
   种子库被删。已修：子进程带同配置、共享根不删、捕获子进程输出。
   修复后该测试真实经历 Exit(42) 崩溃→intent 对账→收敛并通过。
   即 S5-A 报告的「68/68」中此项在 Release 口径下不成立，特此更正记录。

## 测试证据（2026-12-25，本机沙箱/mock，非真机）

新增 `Shiguang.Tests/ContentV4/ContentSyncV4S5OnePassTests.cs`（6 个，
走生产路径：候选模式 SyncCoordinator + 真实 SQLite + 真实加密 +
磁盘 mock WebDAV；无测试注入、无拷贝钥匙/数据库/deviceId，
第二台纯凭日记口令加入；条目经日记仓储保存路径写入，
编辑器 ViewModel 本身未在无头环境驱动——此为已知验证缺口）：

- 双实例全流程：3 篇（含中文/Markdown/图片附件）建库上传→手机全新无本、
  错口令被拒且无数据改动→正确口令加入、附件密文字节一致、deviceId 不同
  库 ID 相同→手机改 3 篇电脑收到→双端离线各加 1 篇收敛 5 篇 ID 不变
  无重复→空转 NoChange 待同步 0→热路径单篇编辑 **11 请求**
  （GET 7 / PUT 3 / LIST 1，目标 ≤12）→同篇并发收敛一致→软删进对方
  回收站→恢复→永久删双端消失→手机重启重开库、评估同钥合并、同步干净、
  deviceId 稳定。**通过**。
- 第二台编辑后软删传播（仲裁回归，协调器路径）；引擎级编辑后软删
  8 轮循环（随机 deviceId）；缺附件部分完成不报成功、补回确切密文文件后
  完成；异库拒绝且原文件原样、wipe 拒绝；intent 崩溃恢复正文 PUT 数不增加。
  **6/6 通过**（2 分 56 秒）。

回归（同日，Release）：

| 套件 | 结果 |
|---|---|
| S5 新增双实例等 | 6/6 通过 |
| V4 既有：S5A + EndToEnd + RecoveryAndFault + Manifest/MergeCore + PublishOrder | 49/50，唯一失败为上文子进程测试缺陷；修复后单跑通过 |
| 记账 V2 同步 + 保险库加入同步 | 与下行合计 45 通过 |
| 旧协议已知两失败复核 | 仍失败且数值与 S5-A 基线完全一致（期望 6 实际 7；期望 NoChange 实际 Completed），为既有问题、非本次引入；未删测试、未放宽断言 |
| 普通构建 App Release / 候选构建 App Release | 均 0 警告 0 错误 |

未跑：全量测试套件（本 VM 约 40 分钟且可能不完成，不声称通过）；
十万篇压测（按规格不跑，沿用既有 10k/50k/512 轮证据）；
生产 `WebDavClientAdapter` 对 mock HTTP 端点的路径/方法核查（仍为缺口，
双实例用的是磁盘 mock 客户端）；真机/真实坚果云已由用户验证通过
（见结论，含 1000 篇测试本）。

请求数口径：热路径单篇编辑实测 11（协调器全路径，含标记 GET 等；
引擎直调热路径既有证据 10）。冷缓存 19 的构成既有审计已定位为
9 次逐级 MKCOL（其余与热路径相同）；乐观 PUT（先 PUT、404/409 才建目录）
可消除，但个别服务器对父目录缺失的返回码需坚果云实测确认，
本次未改，列为真机验证后的优化项。万篇恢复多轮：协调器自动续轮已实现
（上限 256），一键完成由续轮逻辑 + 既有 21 轮证据推得，
本次未在万篇规模复测。

## 正式切换与旧引擎清理（2026-12-25，真机验证通过后执行）

用户真实手机 + 电脑 + 真实坚果云验证全部通过（含 1000 篇测试本
首传/冷恢复）后，按约完成正式收尾，基线 `8fad9fa`：

- **去开关**：删除 `ShiguangV4Candidate` 属性、
  `SHIGUANG_V4_CANDIDATE` 常量、同步页候选横幅、V4 测试卡及全部
  条件分支。普通构建、Rider 直接运行、正式包一律 V4；无新旧
  选择、无失败回退、无双写。模式文案改为「V4 内容同步」。
- **删旧引擎**：`SyncEngine.cs`、`SyncEngineB3.cs`（契约类型抽到
  新 `SyncContracts.cs`）、`SyncEngineRetireShard.cs`、
  `SyncEngineAutoRetire.cs`、`SyncEngineSnapshot.cs`、
  `AutoRetirement.cs`、`RetiredShards.cs`、
  `ShardedManifestTransport.cs`、`CentralManifestTransport.cs`、
  `DiaryRemoteLayout.cs`、`SyncDeviceInventory.cs`、
  `V4TestSyncService.cs`、`SyncSettingsViewModel.V4Test.cs`，
  及旧引擎专属测试与布局研究 harness。同步设置页随之删除
  清空服务端、过期设备裁决、设备清单三块 UI（候选期本就停用；
  记账/保险库孤儿镜像不再自动收养，镜像继续参与合并、永不
  物理删除）。`WebDavCapabilityProbe.cs` 精简为记账/保险库仍用
  的 `IsStrongETag`。
- **规模**：76 文件（37 改、37 删、2 新增），+540 / −28,025 行。
- **共用保留**：`SyncManifest.cs`（描述符/钥匙材料类型）、
  `SyncMergeCore.cs`、`SyncKeyDerivation.cs`、`DiarySnapshot.cs`、
  `SyncObjectPayloads.cs`、`SyncContracts.cs`、`SyncDisclosure.cs`、
  WebDAV 客户端/请求门/凭据保管、`SqliteSyncStore`、加密会话与
  附件加密、统一协调器与同步设置 UI、记账 V2 与保险库独立线。
  目录元数据、`directoryId/source` 与「Codex 写入」徽章经 V4
  同步不变（目录/AI 权限测试覆盖）。

### 清理回归中抓到并修复的真实缺陷

1. 附件密文被篡改/明文对象时 `AttachmentDecryptionException`
   逃逸同步轮次 → 引擎映射为完整性停止，零落库、明确报错。
2. 一台改日记口令后另一台普通同步检测不到代次前进、不弹对齐
   提示 → 每轮比对 marker 钥匙代次并标记
   `PasswordChangedElsewhere`（同钥匙，同步不中断）。
3. V4 路径未执行 5 秒编辑静默/30 秒最小推送间隔/退避策略
   （旧引擎内部执行）→ 协调器在 V4 轮次前统一评估，手动/
   冷启/前台/退出编辑按策略豁免推送间隔，延后轮自动重试。
4. 忘记旧服务器→新空目录建库时本地数据因旧基线被当作已同步
   而不重新发布（新库为空却报成功）→ 建库前清传输基线，
   首轮全量本地 prepare 扫描重新发布；建库中途崩溃后经
   同钥匙合并恢复同样补发。记账/保险库发布状态随基线重置
   一并重新发布，设备身份保留。

### 清理回归证据（2026-12-25，沙箱/mock；真机证据见结论）

- S5 OnePass + S5A + 目录/AI 权限 33/35（2 失败为缺陷 1，
  修复后附件加密组 6/6）；V4 核心（端到端/恢复故障/正文包/
  快照/预算/风险复现）56/56。
- SyncB3 加入/披露/口令对齐/锁定/401 提示 22/22；JoinVault
  12/12（含忘记→新库全线重新发布、空设备加入核对正文/附件/
  记账/保险库）；MultiDevice 双端交接 6/6；UnifiedSync 8/8；
  TriggerUx 19 通过 + 2 跳过；DataPackage 7/7；
  Manifest/MergeCore 27/27。
- 保险库+记账组（VaultSync 引擎/协调器/合并、VaultCrypto、
  AccountingV2Sync、Accounting、SyncB4Gate、SyncAutoCleanup、
  SyncPerf）168/168；WebDAV 凭据/披露风暴/冷启门/UI 线程/
  目录渲染/AI IPC/AI 对话/onboarding 渲染 80 通过 + 3 跳过；
  Shiguang.Sync.Tests 11/11。
- 未跑：全量套件（VM 约 40 分钟可能跑不完，不声称通过）；
  100k/50k 全恢复/10 年规模组（沿用既有证据，本次改动不触及
  规模路径）；真机升级验证（最终包覆盖现有 1000 篇测试库）
  待用户按交付说明执行。

## 剩余风险与未决

- 最终包对现有 1000 篇测试库的升级验证待用户执行（覆盖安装
  保数据、空转同步待同步 0、双向改一篇互传、杀进程重开无
  重复）；在此之前不宣称升级路径真机通过。
- 编辑器 ViewModel 未无头驱动；生产 HTTP 适配器未对 mock
  HTTP 端点核查。
- 设置页尚无 V4 分阶段进度明细；加入页远端篇数为空降级。
- 双端同时改口令的冲突分支有实现、缺专项测试（单端改口令→
  对端对齐已由 SyncB3 覆盖）。
- 冷缓存逐级 MKCOL 优化（乐观 PUT）未做，待坚果云实测确认
  父目录缺失返回码后再议；请求数显示用户决定暂不加。
- `SyncManifest.cs` 内中央/分片模式常量与清单编解码为共用
  类型保留面，未做文件内瘦身（不影响运行路径）。
