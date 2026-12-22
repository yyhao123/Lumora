# 正式发版与签名

用户裁定（2026-12-21）：正式签名现在落地，正式版本号从 **V1.0.0.0** 开始。
正式上线预计半个月后；此前的验收包（1.0.x / versionCode ≤ 90）全部是
debug 签名，不属于正式线。

## 版本规则

唯一改动点：`Directory.Build.props`，发版时只改这两处（同一 PR 提交）：

| 属性 | 含义 | 规则 |
| --- | --- | --- |
| `<Version>` | 四段版本号，如 `1.0.0.0` | 全栈统一四段（用户裁定 2026-12-21）：桌面端 About 页原样显示（assembly informational version）；Android `versionName` 在 `Shiguang.Android.csproj` 直接绑定 `$(Version)` 原样使用，不要手改 |
| `<AndroidVersionCode>` | Android `versionCode` | 正式线从 1 起，每次发版 +1 |

更新检查上报的 `current`：双端均为四段（Android 为 versionName，桌面为
informational version）。客户端版本比较（`UpdateCheckService.IsNewer`）
按数值逐段比较（如 `1.0.0.1` > `1.0.0.0`）。官网后台发布时版本号填
四段，与 versionName 一致；后台校验（NuGetVersion）与官网显示均按
四段走。

## 正式签名

- Keystore：RSA 4096，alias `shiguang`，有效期 10000 天（至 2054-05-09）。
- 证书 SHA-256 指纹：
  `EE:25:19:78:55:AA:EB:28:98:BA:32:90:D8:C7:C6:48:63:F8:0E:70:CA:5D:C4:3F:2E:1B:F0:7C:85:E4:7A:36`
- Keystore 文件与密码**绝不入仓**，由项目所有者离线多处备份保管；
  丢失即无法再为已安装用户提供可覆盖升级的包。
- 正式包与旧 debug 包签名不同：已装 debug 包的设备必须先卸载旧版
  才能安装正式包（卸载会删除 `Android/data/com.shiguang.app` 下的
  数据目录，装前先同步/导出备份）。

正式 APK 打包（干净克隆、单 ABI arm64 + 裁剪；签名参数发布时传入，
密码不写进任何文件或命令历史之外的仓库内容）：

```text
dotnet publish Shiguang.Android -c Release -r android-arm64 \
  -p:PublishTrimmed=true -p:RunAOTCompilation=false \
  -p:AndroidKeyStore=true \
  -p:AndroidSigningKeyStore=<keystore 路径> \
  -p:AndroidSigningKeyAlias=shiguang \
  -p:AndroidSigningKeyPass=<密码> -p:AndroidSigningStorePass=<密码>
```

交付前三检：`libxamarin-app.so` 的 `Java_*` 导出含
`AndroidApp_n_1onCreate`；`apksigner verify --print-certs` 指纹与上表
一致；`aapt2 dump badging` 的 versionName/versionCode 与 props 一致且
权限含 INTERNET。
