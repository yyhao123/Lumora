# WebDAV 同步协议边界

同步根目录为 `shiguang-sync/`。开发期各设备统一升级，读写版本及迁移恢复步骤见 [P2-D 同步性能与协议](sync-performance.md)。

| 业务线 | 相对位置 | 写入与校验 |
| --- | --- | --- |
| 日记 | `library.json`、`manifest.json` 或 `manifests/`、`entries/`、`templates/`、`attachments/` | 标记决定模式。中央清单使用条件写，分片模式各设备只写自己的分片。先上传附件和版本，后发布清单。保留发布顺序、祖先、冲突、删除及回滚校验。 |
| 日记快照 | `bootstrap/{deviceId}/` | 可丢弃的版本缓存。按权威描述符命中，校验索引、包及载荷，失效后逐对象读取。 |
| 记账 | `accounting/v2/manifest.json`、`accounting/v2/devices/{deviceId}.json` | V2 为唯一格式，清单 schema 3（旧清单的 legacySource 字段忽略，有效清单+镜像可直接加入）。每台设备只发布自己的完整镜像。`accounting/v1/` 残留不读、不写、不回收；仅 V1 无有效 V2 不迁移。未知格式/schema 明确诊断停线。 |
| 保险库 | `vault/v1/shards/` | 使用独立密钥，验证主密码、分片和代次。条目级合并，本机分片上传后读回校验。 |

目录通过 PROPFIND 列举。确认父目录存在后只创建缺少的子目录。创建子目录或写入文件遇到父目录消失的 404 或 409 时，重建目录链并重试一次。403、限流和网络异常不触发建目录。没有强 ETag 时仍须能走分片路径。详细路径和序列化定义见 `SyncLayout`、`AccountingSyncLayout`、`VaultSyncLayout` 及对应编解码器。
