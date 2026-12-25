# S4-B 最终收尾与 S4-C 准入复核

请在时光仓库中直接完成以下小范围修复、测试和报告。先读 docs/sync-prompts/S4-B-review.md 第 3 节、docs/modules/content-sync-protocol.md 和 docs/modules/content-sync-acceptance.md 的快照条款。检查 git status，保留已有修改及未跟踪文件。主要检查 Shiguang.Core/Sync/ContentSnapshotV4.cs 和 Shiguang.Tests/ContentV4/，按需扩展 FakeV4Helpers.cs。

本轮只处理本设备快照历史与发布一致性。保持 V4 未启用，不改变 V1–V3、权威正文、业务仲裁和远端文件格式，不新增数据库表，不访问真实数据库、云盘或用户数据。不重跑 S3 大矩阵，不开发 S4-C。若源码已修复某项，给出验证证据，避免重复修改。

## 一、先用失败测试证明问题

先添加测试并在本次生产代码修改前运行，记录用例名、实际失败断言与触发步骤。不要把编译失败或原测试全绿当作缺陷复现。使用真实 V4 编解码和测试密钥生成签名有效、分块完整的快照。通过保存与还原模拟远端文件制造旧版本，通过分支发布制造同修订不同摘要。并发用可控钩子或屏障，禁止依赖 Sleep 碰运气。

## 二、保护可信快照历史

检查 ReconcileOwnHeadInternalAsync 从远端读取到 SaveCoverageState 的路径，以及发布、压实、重启恢复等所有更新可信历史的入口。核对 headRevision 在扩桶和压实时的递增约定。比较依据必须来自接受远端结果之前的可信状态，避免先写入再比较。

- 同一服务器绑定、库、设备、密钥上下文内，远端修订低于本地可信修订时拒绝回滚。同修订不同 head 摘要时拒绝覆盖。同修订同摘要允许幂等恢复。较新版本须完整通过既有校验后才能推进。
- 同时考虑本实例最近验证的状态和可用的持久化记录。检查缺失或不匹配的上下文字段，不允许借用其他上下文的历史。验证持久化读取失败不会被当成首次空库。
- 拒绝时保留原可信修订、摘要和覆盖记录，不把可疑版本安装到内存，不基于旧缓存继续发布或压实。已有可信历史时遇到 404 仍须拒绝重置。后续远端恢复正常时允许重新协调，不永久卡死。
- 快照仅用于加速。出现异常时允许跳过维护并回退权威正文读取，不改写权威对象，不自动删除或重建远端历史。没有可用可信历史时如实说明检测边界。

## 三、缩小首次创建与更新时的覆盖风险

检查 PublishSnapshotAsync、压实路径、PublishIndexAndHeadAsync 和 UploadHeadWithReadBackAsync。重点核查首次确认 404 后长期复用空状态、仅在 previousHeadSha256 非空时校验前驱、校验后仍需上传多个分块等情况。

- 将最终前驱复核放在新分块全部上传并验证完成之后、可变 head 写入之前。已有前驱必须仍与预期摘要相同。预期不存在时必须重新确认不存在，发现远端已创建即停止本次发布。复核失败、读取异常、取消、锁定或上下文变化时禁止继续写 head。
- 发现前驱变化后丢弃过期发布计划，要求重新协调并基于最新历史重算。禁止直接重试覆盖。已上传但未引用的不可变块不得被误认作提交成功。
- 保证同一进程、同一上下文和设备的多个实例不会交错覆盖。优先复用现有串行机制，若需新增同步措施，保持作用域最小，覆盖发布、压实与可信记录更新，避免重入死锁、取消泄漏和不同库互相阻塞。仅实例级锁无法证明跨实例安全。
- 保留响应丢失后的回读对账。仅当远端与本次预期提交完全一致时确认成功。明确无条件 WebDAV 写入在最终 GET 与 PUT 之间仍有跨进程竞态，不宣称具备原子条件写。不要新增远端锁文件或更改服务端能力要求。

## 四、必须提供的回归证据

| 场景 | 关键断言 |
|---|---|
| 本地可信修订 3，远端还原有效修订 2 | 新实例协调、发布、压实均不能降低可信历史，零 head PUT |
| 同修订不同摘要 | 拒绝分叉，持久化记录不变，重新启动后仍受保护 |
| 同修订同摘要、合法新修订、异常后恢复 | 幂等成功或正常推进，历史条目完整，不误拒绝正常扩桶和压实 |
| 可信历史遇到 404、读取失败、错误上下文 | 不误重置，不污染其他绑定、库、设备或密钥的记录 |
| A 确认空库，B 已创建首版，A 再发布 | A 不覆盖 B，重新协调后能保留两批有效内容。局部输入显式使用 winnersAreComplete: false |
| 新分块上传期间另一个写者替换或移除 head | 最终复核拦截过期发布，覆盖普通追加和压实恢复。用模拟远端外部变更避免与本地串行锁死锁 |
| 两实例同上下文并发、取消等待后重试 | 同进程写入串行，任务可结束，锁正常释放，不丢已提交覆盖 |
| head PUT 成功但响应丢失 | 回读相同才确认，回读不同或失败不误报成功，不盲目再次 PUT |

按路径统计 head PUT 和分块 PUT，区分测试注入写入与被测实例写入。核对远端 head 字节、修订、摘要、本地覆盖记录及新实例恢复后的实际对象集合，不能只断言返回值。若已有等价测试，列出对应测试名即可。

## 五、验证和停止条件

新增测试名包含 ContentSnapshotV4。依次运行并报告实际通过、失败、跳过数和构建结果。

```powershell
dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --filter "FullyQualifiedName~ContentPackV4|FullyQualifiedName~ContentSnapshotV4"
dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --filter "FullyQualifiedName~DiaryRemoteLayoutTests|FullyQualifiedName~DiarySnapshotTests|FullyQualifiedName~SyncPublishOrderTests|FullyQualifiedName~SyncShardedTests|FullyQualifiedName~SyncB4GateTests|FullyQualifiedName~WebDav"
dotnet test Shiguang.Sync.Tests/Shiguang.Sync.Tests.csproj -c Release
dotnet build Shiguang.Core/Shiguang.Core.csproj -c Release
dotnet build Shiguang.Desktop/Shiguang.Desktop.csproj -c Release
git diff --check
git status --short
```

最终中文报告包括修复前后证据、改动文件、关键用例对应关系、额外 WebDAV 请求成本、剩余并发边界以及是否满足 S4-C 准入。不能用测试总数代替场景证据。核心用例未通过或未验证时明确列出阻塞项。完成后停止，不启动 S4-C。

后续仅登记两项提醒，不在本轮实施。S4-C 从 SQLite 分批读取并接入 ReadObjectsStreamingAsync，当前最多 4 个工作任务不等于队列容量固定。S4-D 使用真实序列化与加密链路，补测平均 10、30、50 KiB 的混合内容库，区分正文合包 GET 数与完整冷恢复请求数。
