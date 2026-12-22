# WebDAV 同步协议边界

同步根目录为 `shiguang-sync/`。P2-A 沿用已有文件布局、字段、加密和签名格式。

| 业务线 | 相对位置 | 写入与校验 |
| --- | --- | --- |
| 日记 | `library.json`、`manifest.json` 或 `manifests/`、`entries/`、`templates/`、`attachments/` | 标记决定模式。中央清单使用条件写，分片模式各设备只写自己的分片。先上传附件和版本，后发布清单。保留发布顺序、祖先、冲突、删除及回滚校验。 |
| 记账 | `accounting/v1/manifest.json`、`accounting/v1/devices/` | 校验格式、版本与指纹，按条目合并。每台设备只发布自己的分桶镜像，合并持久化后再记确认。 |
| 保险库 | `vault/v1/shards/` | 使用独立密钥，验证主密码、分片和代次。条目级合并，本机分片上传后读回校验。 |

目录通过 PROPFIND 列举。确认父目录存在后只创建缺少的子目录。创建子目录或写入文件遇到父目录消失的 404 或 409 时，重建目录链并重试一次。403、限流和网络异常不触发建目录。没有强 ETag 时仍须能走分片路径。详细路径和序列化定义见 `SyncLayout`、`AccountingSyncLayout`、`VaultSyncLayout` 及对应编解码器。
