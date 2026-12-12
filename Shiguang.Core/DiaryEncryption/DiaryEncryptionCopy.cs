namespace Shiguang.Core.DiaryEncryption;

/// <summary>
/// The frozen Chinese copy for the diary-encryption password flows
/// (Phase 3 B3, plan §四.1/§四.3/§六.4). The three "forget = unrecoverable"
/// wordings must appear together — setup page, confirmation checkbox,
/// sync-settings page — so they live in exactly one place instead of
/// being re-typed (and drifted) in each view.
/// </summary>
public static class DiaryEncryptionCopy
{
    /// <summary>Setup page main copy (§四.3 item 1) — also repeated on the sync-settings page (§四.3 item 3).</summary>
    public const string ForgetIsUnrecoverable =
        "忘记日记口令后，已加密的日记将永久无法打开，没有任何找回方式。";

    /// <summary>Second-confirmation checkbox (§四.3 item 2): the user must tick this by hand before setup continues.</summary>
    public const string ForgetConfirmationCheckbox =
        "我已理解，忘记口令 = 已加密内容永久丢失。";

    /// <summary>
    /// Reuse-vault-password option (§四.1): the same password string is
    /// NOT the same key — the two KEKs differ because the salts are
    /// independently random (plus each key is itself randomly generated);
    /// changing one password never affects the other.
    /// </summary>
    public const string ReuseIsNotSameKey =
        "口令相同不等于密钥相同，改其中一个口令不影响另一个。";

    /// <summary>Scope disclosure, shown next to the title on the book-creation / setup page (§一.1/§六.4, M14): titles, attachment names and the attachment files themselves stay plaintext — only entry bodies are encrypted.</summary>
    public const string TitleAndAttachmentNamesNotEncrypted =
        "加密只保护日记正文。标题与附件名不加密：标题保持明文以便列表可用，附件文件名（如“体检报告.pdf”）与附件文件本身也不会被加密。";

    /// <summary>
    /// Two-locks explanation (C1, alignment plan §2.4 / D3): shown on the
    /// diary-password pages so the PIN app lock and the diary password
    /// are never mistaken for one another. The PIN is only a gate and
    /// never participates in encryption.
    /// </summary>
    public const string PinAndDiaryPasswordAreDifferentLocks =
        "应用锁 PIN 与日记口令是两把不同的锁：PIN 只管能不能进应用，日记口令才管正文能不能解密。";

    /// <summary>Plaintext-backup export warning (§四.3): the only export the app offers is unencrypted, and the user owns its safekeeping. No back door exists.</summary>
    public const string PlaintextExportWarning =
        "导出的文件是明文，请自行保管。忘记口令没有任何找回方式，导出备份是唯一的自救出口。";

    /// <summary>List / timeline snippet for a locked encrypted row (§五.3).</summary>
    public const string EncryptedSnippet = "已加密";

    /// <summary>Placeholder for a row whose ciphertext fails authentication (§二.5).</summary>
    public const string UndecryptableSnippet = "无法解密";

    /// <summary>Auto-lock deferral notice (§六.5/R9): shown while a dirty editor postpones locking.</summary>
    public const string LockDeferredForUnsavedContent = "有未保存内容，锁定已推迟";

    /// <summary>
    /// Sync-settings placeholder (§四.2/§四.3 item 3): sync itself is a
    /// later batch, but the page already states the rule — sync requires
    /// a diary password first, and plaintext sync is opt-in only.
    /// </summary>
    public const string SyncSettingsPlaceholder =
        "同步须先设置日记口令；未设口令时不同步上传。明文同步默认关闭，开启须二次确认：明文将上传至你自己的 WebDAV 服务端，服务端可读。";
}
