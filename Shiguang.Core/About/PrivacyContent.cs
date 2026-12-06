namespace Shiguang.Core.About;

/// <summary>
/// The privacy statement shown on the About page (plan §3 item 6). Only
/// statements the current build can keep: local-first storage, no
/// account system, no usage statistics, the vault's real cryptography.
/// Release-checklist rule from the plan: when WebDAV sync ships, this
/// text must be revised in the same release to say entries sync only to
/// the user's own configured server — the statement must never run ahead
/// of, or behind, the feature.
/// </summary>
public static class PrivacyContent
{
    public static IReadOnlyList<string> Paragraphs { get; } =
    [
        "本地优先。你的日记、设置与保险库数据都保存在这台设备的应用数据目录中，时光没有服务器端存储，不经手你的内容。",
        "无账号、不收集。当前版本没有账号体系，不收集使用统计，不包含行为分析组件，你的使用过程不会被上报到任何地方。",
        "保险库的加密方式。主密码经 Argon2id 算法派生密钥，保险库条目以 AES-256-GCM 加密存储。主密码不以任何形式离开这台设备，我们无法读取、也无法替你找回。",
        "SSH 凭据。服务器的密码与私钥只保存在保险库的密文中，连接时才在内存中临时解密、使用后抹除；服务器的主机指纹保存在本机，仅用于连接时的身份比对。",
        "同步现状。当前版本尚未提供云同步（WebDAV 在规划中）。「我」页的备份导出由你手动完成、手动保管，导出文件不经过我们。",
    ];
}
