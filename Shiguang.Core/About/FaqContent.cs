namespace Shiguang.Core.About;

/// <summary>One question/answer pair of the About page's FAQ.</summary>
public sealed record FaqEntry(string Question, string Answer);

/// <summary>
/// The FAQ shipped with the About page (plan §3 item 4): the director's
/// first-batch list of eight, every one drawn from a feature that has
/// actually shipped, with the security-sensitive answers checked against
/// the vault / SSH designs as implemented. Wording rule inherited from
/// the plan: state the current truth, including where a capability does
/// NOT exist yet (vault reset, WebDAV sync) — never write the roadmap as
/// if it were a feature.
/// </summary>
public static class FaqContent
{
    public static IReadOnlyList<FaqEntry> Entries { get; } =
    [
        new("保险库的主密码忘了怎么办？",
            "无法找回——这是有意的设计决定。主密码经 Argon2id 派生出加密密钥，开发者与任何服务器都不持有它，保险库条目只能由主密码解开。当前版本没有提供单独重置保险库的入口，忘记主密码后，保险库中的条目将无法再被解密打开，请务必牢记主密码。\n另外请区分两个概念：应用锁的 PIN 只是进入应用的门锁，忘记 PIN 不影响数据本身；主密码才是保险库加密的钥匙，两者完全独立。"),
        new("SSH 连接时弹出「主机指纹」确认是什么意思？",
            "这是 SSH 的首次信任（TOFU）机制。每台服务器都有一把主机密钥，它的 SHA256 指纹就像服务器的身份证号。首次连接时，时光还没有记录过这台服务器的指纹，需要你核对后确认信任；确认后指纹会保存在本机，之后每次连接都会自动比对，指纹对不上就拦截连接，防止你连到冒充的服务器。"),
        new("提示「主机指纹已变更」该怎么办？",
            "先不要急着点信任。指纹变更可能来自正当原因——服务器重装系统、管理员更换了主机密钥；也可能是连接被劫持。建议先通过其他渠道（服务商控制台、管理员、或在服务器本机执行 ssh-keygen 查看指纹）核实新指纹确实属于你的服务器，确认是本人或管理员的操作之后，再接受新指纹。无法核实时不要接受。"),
        new("我的日记和密码都存在哪儿？",
            "都保存在这台设备的应用数据目录里，不经过任何服务器。日记以本地数据库形式存储；保险库中的条目更进一步，是经 AES-256-GCM 加密后的密文，没有主密码解不开。卸载应用或清除应用数据会一并删除这些数据，重要内容请用「我」页的导出功能自行备份。"),
        new("换手机了，数据怎么迁移？",
            "当前版本可以用「我」页的备份导出，把全部日记导成一个 Markdown 文件，在新设备上留存查阅。需要如实说明：WebDAV 同步尚未上线，应用内还没有一键迁入新设备的功能——同步功能上线后，这条说明会随版本更新。"),
        new("删除的日记能恢复吗？",
            "可以，在回收站里恢复。日记删除后先进入回收站，恢复后回到原位置；一旦在回收站里彻底删除或清空回收站，条目即永久删除、无法恢复。目前版本中，条目引用的附件文件不会随条目一同清理，这一点会在后续版本完善。"),
        new("SSH 的密码和私钥存在哪里？",
            "只存在保险库的密文里，和其他保险库条目一样经 AES-256-GCM 加密保存。每次连接时才在内存中临时解密出凭据供本次连接使用，连接流程结束后即从内存抹除；保险库上锁时，服务器列表不可见，也不能发起新连接。"),
        new("为什么连接服务器失败、提示认证被拒绝？",
            "可以按这个顺序自查：① 确认服务器地址、端口填写无误，手机网络能到达这台服务器；② 确认账号、密码无误（注意大小写与多余空格）；③ 使用私钥登录时，确认私钥格式受支持（OpenSSH / PKCS#8 / PEM，PuTTY 的 .ppk 需先导出转换）、加密私钥的口令填写正确；④ 留意错误提示的类别——网络不可达、认证被拒绝、主机指纹变更是三种完全不同的问题；⑤ 用同一账号在电脑上试连一次，能连通说明服务器与凭据无误，问题多半出在手机端的填写上。"),
    ];
}
