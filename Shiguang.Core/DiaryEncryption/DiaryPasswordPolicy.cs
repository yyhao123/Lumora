using Shiguang.Core.Vault;

namespace Shiguang.Core.DiaryEncryption;

/// <summary>
/// The diary-password policy (Phase 3 B3, plan §四.4 / M7): the vault's
/// rule, reused verbatim — at least 8 characters, with a strength hint
/// at creation time; shorter passwords are refused. The password is fed
/// to Argon2id as raw UTF-8, exactly as typed, with no Unicode
/// normalization (same as the vault); both shells use this one
/// code path, so the two ends can never disagree.
/// </summary>
public static class DiaryPasswordPolicy
{
    /// <summary>Minimum diary-password length, shared with the vault (M7).</summary>
    public const int MinLength = PasswordStrength.MinMasterPasswordLength;

    /// <summary>True when the password meets the minimum length (null/empty never does).</summary>
    public static bool IsLongEnough(string? password)
    {
        return password is not null && password.Length >= MinLength;
    }

    /// <summary>
    /// The strength hint shown while the user types (the vault's
    /// entropy estimator — a guide, not a security proof; the real
    /// defense is the Argon2id cost).
    /// </summary>
    public static PasswordStrengthResult EvaluateStrength(string? password)
    {
        return PasswordStrength.Evaluate(password);
    }

    /// <summary>
    /// Validates a setup/change candidate: length first, then
    /// confirmation match. Returns null when the candidate is usable.
    /// </summary>
    public static string? ValidateNewPassword(string? password, string? confirmation)
    {
        if (!IsLongEnough(password))
        {
            return $"口令至少 {MinLength} 位。";
        }

        if (!string.Equals(password, confirmation, StringComparison.Ordinal))
        {
            return "两次输入的口令不一致。";
        }

        return null;
    }
}
