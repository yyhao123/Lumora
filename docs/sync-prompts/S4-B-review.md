# S4-B 生产组件评审修复与 S4-C 准入验证

请在当前 Lumora 仓库直接修复 V4 正文存储与快照生产组件，编写复现测试、运行回归并更新中文文档。先验证每条评审意见。对成立的问题先保存失败证据，再修复根因；若不成立，给出代码和测试证据。不得只输出分析、接口或后续计划。完成本阶段后停止，等待评审。

## 范围与准备

先检查工作区指引及 git status。阅读 [S4-B 原任务](S4-B-content-pack-store.md)、[V4 规范](../modules/content-sync-protocol.md)、[验收矩阵](../modules/content-sync-acceptance.md)和[现行协议](../protocol.md)。重点检查 Shiguang.Core/Sync/ContentPackV4Codec.cs、ContentSnapshotV4.cs、SyncJsonContext.cs、WebDavTransport.cs、Shiguang.Infrastructure/Sync/WebDavClientAdapter.cs 及 Shiguang.Tests/ContentV4。已有未跟踪文件也是本次工作基础，保留所有现有改动。先运行当前 V4 专项测试取得基线。

只修改必要的 V4 生产组件、相关自动化测试及文档。保持现有入口和 V1–V3 文件字节、默认布局、版本能力与行为不变，不默认启用 V4。不实施 S4-C 增量清单、SQLite 迁移、真实库迁移或云端 GC。不操作真实数据、凭据或云盘。使用隔离临时目录、合成载荷和模拟 WebDAV。不重跑 S3 长期实验。

## 1. P0　上传确认必须逐条对应实际文件

检查 ContentPackStoreV4.UploadAndConfirmAsync。构造合法的 A、B 文件，把第三条指向不存在的 C 的定位混入 Items；另测从两个合法批次交换 Items、篡改包内切片、空 Artifacts 配非空 Items。证明旧实现能否错误返回 Confirmed。

修复要求：

- 在任何 MKCOL、PUT、GET 之前，冻结或以等价方式保护本轮输入，验证整个批次的文件、条目和定位关系。不能只校验 Artifacts 后直接把调用方传入的 Items 全部标为 Confirmed。考虑公开 record、可变集合和 byte[] 在异步等待期间被修改的情况。返回结果只能来自已校验且与实际上传一致的记录。
- 每个包只解析一次建立查找索引，核对物理路径、文件摘要、条目类型、ID、语义哈希、绝对偏移、真实载荷长度及摘要。禁止指向相邻帧、帧头、摘要区、其他包或未上传文件。不允许逐条重新解析整包。
- 独立文件核对路径、摘要、长度和定位类型。明确裸密文字节能验证到什么程度。对于无法仅凭裸字节证明的 ID 和语义归属，使用可信准备结果或验证后的暂存绑定，并明确 S4-C 恢复接口的前置条件，不得伪称已完成语义验证。不要为校验重新加密。
- 明确合法去重与重复冲突的区别。拒绝缺少来源、矛盾、无法解释的多余文件或条目，保留合法空批次语义。整批校验失败时零远端请求、零确认。远端中途失败时不得返回虚假成功，重试可复用原密文，不能依赖服务器执行条件写。
- 覆盖正确混合批次、暂存重放、无效定位、传入伪造 Confirmed、网络响应丢失、回读不符以及请求途中修改原集合。断言真实请求计数及最终确认集合。验证万篇同包解析性能未退回逐条解析。

## 2. P1　修复跨桶失效与快照发布一致性

在 ContentSnapshotV4Store.PublishSnapshotAsync 和 PublishIndexAndHeadAsync 复现至少四桶场景。桶 0 原有 A/B，桶 3 新增内容达到发布条件，同时 A 被删除或不再是有效版本。旧实现可能只标记桶 3，继续复用桶 0 旧引用，导致 head.coveredCount 与分块条目数之和不一致。

- 以旧索引和最终有效集合的真实差异决定受影响桶，覆盖新增、删除、版本替换、仅定位改变、整桶清空和重分桶。只复用内容确实相同的索引。明确 authoritativeWinners 是完整快照还是局部信息，禁止把未提供的局部记录当作已删除。低于生成阈值时，区分暂缓新增快照与历史引用失效，不得使过期内容被认定为有效覆盖。
- 发布根之前，复用接收端严格校验并核对桶归属、记录唯一性、引用集合、分块条数之和、去重后的包数量和有效覆盖总数。失败不得发布错误 head。只在回读与本次确切提交相符后更新覆盖状态。
- 新实例从远端恢复，验证根可读、A 不再被覆盖、B 和所有其他有效条目完整，未变化桶和历史包不重传。覆盖仅删除无新增、最后一条失效、跨桶同时更新、压实期间新增及失败重试。快照始终可丢弃，不得修改权威正文或业务基线。

## 3. P1　保证新实例首次发布不会覆盖历史快照

在不手动调用 ReconcileOwnHeadAsync 的情况下，用新实例直接发布下一批。验证组件内部先协调已有远端状态，或通过强制的初始化状态拒绝发布。不能依赖调用者记住隐含调用顺序。

- 区分未初始化、已确认不存在、已验证、损坏或不完整、读取失败。读取异常不得当作空库。遇到损坏或暂时漏读，允许跳过维护并保留权威同步，明确后续重建边界。已有可信本地历史时，不得因一次 404 就自动重置修订并覆盖旧 head。
- 覆盖旧 head 回滚、同修订不同摘要、两实例交错追加、压实任务重启后遇到更新的 head、上传后响应丢失。检测到过期前驱时停止并重新协调，不宣称无条件写的 WebDAV 提供跨设备锁。保证同一绑定和设备的本地维护不会并发覆盖，明确组件与外层调度各自责任。
- 状态缓存须隔离绑定、库、设备与密钥上下文。保留 S4-C 持久化接入边界，本轮仅用序列化记录和新实例验证。检查锁定、取消和切换上下文后的异步续写行为。

## 4. P1　收紧目录创建错误分类

对照 WebDavClientAdapter.CreateCollectionAsync 与 WebDavSyncException.ClassifyStatus。生产适配器已经处理 MKCOL 405。检查正文和快照的 EnsureCollectionChainAsync，禁止无条件吞掉所有 ClientError 或 PreconditionFailed。只有确实代表目录已存在的情况可继续；不确定时停止或按既有契约核实。不要改变 V1–V3 的通用行为。

用贴近生产映射的测试覆盖目录已存在、400、401、403、404/409、412、429、网络异常和取消。断言错误分类、后续请求、无错误确认及无重复扣费。不要只靠与生产语义不同的假客户端证明正确性。

## 5. P1　补齐真实快照索引扩桶验证

原十万条测试中的桶号分布统计不足以证明索引自动扩桶。新增调用生产发布和恢复路径的专项测试。从 1 桶开始，通过可控测试阈值或足够的数据实际触发扩桶，保留生产默认上限。覆盖压缩与解压限制、条目路由、snapGeneration、未变正文包复用、head 发布中断和新实例恢复。对照独立预期逐条核对键、语义版本及定位。验证扩桶失败不会提交不完整的根。

快测可缩小阈值，但必须明确哪些上限实跑、哪些只是常量断言。补做一次十万条真实索引构建、编码、验证和重新读取，允许分批生成合成记录，无需十万次逐篇同步。记录桶数、分块体积、索引读写次数、峰值内存和耗时，区分组件实测与端到端测量。

## 6. P2　明确内存上限与代码职责

检查 ReadObjectsAsync 同时创建大量 Task.Run、长期保留所有返回字节的问题。优先采用有界工作队列、分批消费或流式结果接口，保持同一批中物理包去重、取消和错误语义。若保留一次性返回全部结果的 API，明确其条数和字节预算，给 S4-C 提供真正可分批消费的路径。用大量独立版本和混合包验证最大在途数、缓存与返回载荷的边界。不能用并发数代替内存上限证明。

正确性修复完成后，按职责适度拆分过长文件。可将模型、路径、编解码、远端读写和压实逻辑分离。保持兼容命名空间和清晰的对外契约，不增加空壳项目或无用途接口。避免在修复逻辑的同时做大范围重命名。若确需调整尚未上线的 V4 接口，给出理由及下游接入说明。

## 7. 验证与交付

新增测试名称包含 ContentPackV4 或 ContentSnapshotV4，确保下面的过滤器覆盖新用例。执行并核对发现、通过、失败和跳过数量。若存在显式规模开关，另行实际运行并提供命令。

```powershell
dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --filter "FullyQualifiedName~ContentPackV4|FullyQualifiedName~ContentSnapshotV4"
dotnet test Shiguang.Tests/Shiguang.Tests.csproj -c Release --filter "FullyQualifiedName~DiaryRemoteLayoutTests|FullyQualifiedName~DiarySnapshotTests|FullyQualifiedName~SyncPublishOrderTests|FullyQualifiedName~SyncShardedTests|FullyQualifiedName~SyncB4GateTests|FullyQualifiedName~WebDav"
dotnet test Shiguang.Sync.Tests/Shiguang.Sync.Tests.csproj -c Release
dotnet build Shiguang.Core/Shiguang.Core.csproj -c Release
dotnet build Shiguang.Desktop/Shiguang.Desktop.csproj -c Release
git diff --check
git status --short
```

修复本轮引入的失败，不删减或放宽断言。核查新增和未跟踪文件，git diff --check 不覆盖全部未跟踪内容。原始统计写入 artifacts/s4b-review/，避免覆盖旧报告。按需更新 docs/modules/content-sync-protocol.md、content-sync-acceptance.md、sync-engine.md，保留 S4-C 已登记的两个断点恢复约束。明确现有默认协议仍未切换。

最终用中文汇报每条评审意见的核实结果、修复前复现和修复后证据、文件改动、测试与构建、内存与性能、旧协议隔离、剩余风险及 S4-C 接口前提。第 1–5 项全部通过才能建议进入 S4-C，未通过则明确阻塞点。不得把模拟组件验证写成生产上线验收。完成后停止。
