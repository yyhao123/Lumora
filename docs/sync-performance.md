# 时光 WebDAV 同步性能

## P2-A 复测方法

使用 .NET 10 SDK 和 `Shiguang.Tests`，在仓库根目录执行。测量只访问内存中的 `FakeWebDavServer`。请勿把真实云盘、凭据或用户数据代入探针。

```powershell
dotnet test Shiguang.Tests/Shiguang.Tests.csproj --filter "FullyQualifiedName~JoinVaultSyncTests.MeasureWizard" --logger "console;verbosity=detailed"
dotnet test Shiguang.Tests/Shiguang.Tests.csproj --filter "FullyQualifiedName~Sync|FullyQualifiedName~WebDav|FullyQualifiedName~AccountingTests"
dotnet test Shiguang.Tests/Shiguang.Tests.csproj
```

独立运行宿主测试时，将环境变量 `SHIGUANG_HOSTED_TESTS` 设为 `1`，分别按 `FullyQualifiedName~SyncPerfTests` 和 `FullyQualifiedName~SyncTriggerUxTests` 过滤。跑全量前移除该变量。

### 场景和口径

- 改动前使用当前分支基线 `09867c4` 的生产代码。复测时在单独目录导出该提交，带入相同的 `MeasuredDavClient.cs`、线程安全的 `FakeWebDavServer.cs` 和 `JoinVaultSyncTests.cs` 的测量用例及其夹具。新增的配置切换和部分完成断言依赖新接口，只在改动后运行。为了统计旧版后台成本，基线副本中把 `VaultSyncCoordinator` 的 `_ = UnlockPullAsync()` 改为给仅用于测量的 `Task ObservedUnlock` 赋值，初始值为 `Task.CompletedTask`。在两个设备的 `ConfirmVaultJoinCommand` 返回后、阶段统计前等待各自的 `ObservedUnlock`。不改变后台启动时机。否则在向导返回时截断，同钥场景可能少计 4 次请求。
- 走实际设置向导、协调器、加密会话和临时 SQLite 库。源设备有 40 篇短日记、记账默认数据和一条合成预算（共 13 个非空桶）、一条保险库记录。服务器忽略条件写，所有方法均无 ETag。设备身份、密钥和记录标识独立生成。此样本不等同于 7.75 MB 的真机目录。
- 测量客户端在每次模拟 HTTP 操作外共用一个真实请求门，通常等待 16 ms，首次日记版本 GET 等待 160 ms。只给空设备的首项注入长尾。建库和造数不计入加入时间，测量期间包含密码校验、数据库操作、时钟 HEAD、读回、镜像发布和旧版本回收。手动输密码的时间为零。无真机网络、界面渲染和后台全文索引耗时。
- `configure` 含配置和披露确认。`diary-local` 在日记首轮持久化后收到 LocalDataChanged 时采样，是 `diary-ready` 的子集，不重复累加。`diary-ready` 截至保险库口令页可操作，`vault-done` 包括主密码确认、正式合并及发布。随后依次测无变化、单篇正文修改，再用只复制日记密钥材料的新设备同钥合并。此时已有两个远端设备。
- 每段独立统计在途峰值、申请租约至取得租约的累计等待，以及同方法同路径的额外出现次数。重复次数包括必要复核和写后读回。探针只输出聚合数字。耗时受系统定时器、磁盘和调度影响，不作为自动化断言。

## 实测结果

2026-12-22，Windows、.NET SDK 10.0.400，同机交替运行基线和 P2-A 各三次。累计里程碑先在每次运行内相加，再取中位数。耗时单位为毫秒。

| 里程碑或场景 | 请求数（前 → 后） | 耗时中位数（前 → 后） | 中位数减少 |
| --- | --- | --- | --- |
| 空设备日记本地数据可用 | 55 → 53 | 1,236 → 1,068 | 168 |
| 空设备可操作保险库口令页 | 96 → 86 | 2,143 → 1,628 | 515 |
| 空设备三线全部结束 | 107 → 90 | 2,591 → 1,827 | 764（29.5%） |
| 同钥合并到保险库口令页 | 122 → 111 | 2,052 → 1,695 | 357 |
| 同钥合并三线全部结束 | 135 → 116 | 2,491 → 1,850 | 641（25.7%） |
| 无变化同步 | 24 → 24 | 527 → 477 | 50 |
| 修改一篇日记 | 34 → 34 | 805 → 763 | 42 |

三次空设备全量耗时依次为 2,573 / 2,591 / 3,608，优化后为 1,823 / 1,827 / 2,938。同钥全量为 2,403 / 2,491 / 3,742，优化后为 1,805 / 1,850 / 2,687。第三组两版均明显变慢，无变化轮次由 756 增至 784，单篇修改由 1,219 增至 1,223。普通同步的收益较小且有波动。不能用这组数值承诺真机加速比例。

| 独立阶段 | 毫秒（前 → 后） | 在途峰值 | 累计门等待毫秒 | 重复请求 |
| --- | --- | --- | --- | --- |
| configure | 129 → 97 | 1 → 1 | 1.0 → 1.0 | 2 → 1 |
| diary-local（子集） | 1,110 → 979 | 4 → 4 | 0.5 → 0.2 | 5 → 4 |
| diary-ready | 2,017 → 1,545 | 4 → 4 | 1.0 → 0.5 | 9 → 4 |
| vault-done | 460 → 203 | 2 → 1 | 0.1 → <0.05 | 3 → 0 |
| unchanged | 527 → 477 | 4 → 4 | 0.2 → 0.1 | 0 → 0 |
| edit | 805 → 763 | 4 → 4 | 0.4 → 0.2 | 5 → 5 |
| merge-config | 197 → 162 | 2 → 2 | <0.05 → <0.05 | 2 → 1 |
| merge-ready | 1,855 → 1,533 | 4 → 4 | 0.7 → 0.3 | 16 → 10 |
| merge-done | 439 → 167 | 3 → 2 | 0.1 → <0.05 | 4 → 0 |

## 请求变化

下表按请求所属目录归类。D 为日记和共享根，A 为记账，V 为保险库。列内顺序为 **GET / PROPFIND / MKCOL / PUT / HEAD**。所有场景 DELETE 为 0。箭头左侧是基线，右侧为 P2-A。相同时只写一次。

| 阶段 | D | A | V | 小计 |
| --- | --- | --- | --- | --- |
| 空设备配置 | 3/0/0/0/0 → 2/0/0/0/0 | — | — | 3 → 2 |
| 日记本地可用（下一行子集） | 47/2/2/1/0 → 46/2/2/1/0 | — | — | 52 → 51 |
| 空设备确认日记到保险库提示 | 49/3/3/1/1 → 46/2/2/1/1 | 14/3/4/13/0 → 14/2/1/13/0 | 1/1/0/0/0 | 93 → 84 |
| 空设备确认保险库 | 0/0/1/0/0 → 0 | — | 4/2/3/1/0 → 2/1/0/1/0 | 11 → 4 |
| 无变化 | 2/1/0/0/1 | 14/3/0/0/0 | 2/1/0/0/0 | 24 |
| 单篇修改 | 6/2/3/2/1 | 14/3/0/0/0 | 2/1/0/0/0 | 34 |
| 同钥配置 | 5/1/0/0/0 → 4/1/0/0/0 | — | — | 6 → 5 |
| 同钥确认到保险库提示 | 56/4/3/1/1 → 52/3/2/1/1 | 27/4/4/13/0 → 27/3/1/13/0 | 2/1/0/0/0 | 116 → 106 |
| 同钥确认保险库 | 0/0/1/0/0 → 0 | — | 6/2/3/1/0 → 3/1/0/1/0 | 13 → 5 |

### 各项收益

1. 快速探测仍读一次标记。设置页把加入判定放到披露确认后，省一次标记 GET。空本密码确认中的判定和取材料共享本次读取，再省一次 GET。移除跨操作的 60 秒缓存。同钥在合并前重新读取设备集合，样本多付一次 PROPFIND 和两次分片 GET，以检查复制身份。
2. 成功加入已完成正式日记轮次，不再立即跑第二轮。空设备省一次列目录和两次分片 GET，同钥省一次列目录和三次分片 GET。保留时钟 HEAD。延期或失败仍走原重试和退避路径。
3. 记账父目录列举成功且本机不在列表时，省一次本机目录 PROPFIND 和四次祖先 MKCOL，其中一次共享根归在 D。已有设备仍列本机桶，防止服务器文件消失后误跳过上传。
4. 保险库列目录成功后省四次 MKCOL，包含共享根。采用密钥触发的解锁事件不再额外排队一次已由加入覆盖的同步，空设备省一次 PROPFIND 和两次 GET，同钥省一次 PROPFIND 和三次 GET。跨密码的发现和验证仍分开。
5. 滚动调度和三线只读重叠本身不减少 HTTP 次数。阻塞第一项时原 FIFO 在第四项后停住，新调度可以启动第八项。上传第五项能在第一项返回前开始。统一同步允许一个记账清单 GET 和一个保险库目录 PROPFIND 与日记重叠，后续下载和写入等前序业务线完成。

### 启动顺序对普通同步的影响

中间版本先启动日记准备，再启动另外两线。在一次无变化采样中，日记第一次 PROPFIND 从基线的第 40 ms 推迟到第 205 ms，门等待不足 1 ms。记账、保险库读取本地状态与日记准备共用 SQLite 数据库。改为先启动两次受限只读操作，再放行日记准备，避免在本地事务期间才发起这两次查询。预读可以等日记，但日记无需等预读返回。三线在同一轮全部结束后再汇总状态。

### 故障验收入口

| 场景 | 测试与观察点 |
| --- | --- |
| 队首阻塞、附件取消、上传中断 | `SyncEngineB2Tests.SlowHead_RefillsButAppliesInOrder` 用信号阻塞首项，比较 SQLite 插入顺序。`NestedAttachments_CancellationDrainsAndRetryRestoresAll` 和 `SlowUpload_RefillsAndDrainsWithoutPublishingOnFailure` 检查清空在途、保留原错误和重试。 |
| 密码或配置改变 | `SyncB3Tests.PasswordChangedWhileWizardWaits_RejectsStaleGeneration` 要求旧密码失败且新密码可用。`JoinVaultSyncTests.ThreeLines_OnlyTwoSpeculativeReads_RecheckBinding` 卡住三线各一个请求，再清除配置，验证不能当作完整成功。 |
| 目录异常 | `AccountingTests.DeviceDirectory_OnlyMissingParentRebuildsOnce` 和 `VaultSyncEngineTests.ListedDirectory_PutFailureOnlyRebuildsMissingParent` 覆盖 404、409、403、429，记账另测 503。 |
| 发布和限流 | `SyncPublishOrderTests`、`SyncShardedTests`、`SyncB4GateTests`、`WebDavCustodyPolicyGateAdapterTests` 覆盖断点、分片回滚、退避、预算和请求门。 |
| 界面与部分成功 | `UnifiedSyncTests`、`JoinVaultSyncTests`、`SyncTriggerUxTests` 覆盖授权、主密码提示、跳过、部分失败和待同步状态。 |

### 2026-12-22 验证记录

- 最终同步专项用上面的过滤条件加 `--no-build`，共 350 项，通过 347 项，跳过 3 项。包含发布顺序、分片、统一同步、加入保险库和请求门。开启宿主开关后分别复跑 `SyncPerfTests` 和 `SyncTriggerUxTests`，5 项和 21 项全部通过，覆盖前述 3 项。
- 最终全量命令 `dotnet test Shiguang.Tests/Shiguang.Tests.csproj` 共 1,586 项，通过 1,490 项，跳过 74 项，失败 22 项。上一轮全量失败 21 项。用这 22 个测试名在基线副本复跑，有 21 个同名用例失败，涉及阅读、临时 SQLite 文件占用、摘录日期、版本、本地化、记住解锁、SSH 和长按交互。没有修改这些断言。
- 另外一项 `BookGateC2Tests.ProductionDi_ShellGateAndLoginWired_SingletonsShared` 在最终全量测试中因 Avalonia 控件线程归属异常失败。当前代码单独重跑通过，基线选跑也通过。尚未证明其根因，不能将全量结果视为通过。

## 保证与回退

日记最多 4 个传输任务，已发起未落库的对象最多 8 个。乱序缓存按版本和所有附件实际字节计，超过 8 MiB 的结果留在原传输槽，停止补位。下一项始终允许交付，避免因缓存满而死锁。Blob 记账和应用按原 PullOrder 串行完成。失败和取消都收拢在途任务，保留首个错误。上传在 100 个对象或 5 分钟的默认检查点内滚动补位，等已接纳任务完成后才发布并确认。

协议、文件路径、加密格式、发布顺序和合并规则见[协议边界](protocol.md)。未引入数据迁移。回退时整体撤回本阶段代码或换回基线客户端，保留本地数据库、设备身份和云端文件。不要删除分片或重建库。

下一阶段先用获授权的真机测高延迟、弱 ETag、无 ETag、大附件和多设备分布，分别记录用户可交互时间与全量持久化时间。无变化轮次中记账仍有 17 次请求。评估减少分桶往返前，先设计可靠的变化证明、漏列恢复和跨版本兼容性测试。不要把弱 ETag 当作可靠版本，也不要把尚未发布的镜像算作完成。
