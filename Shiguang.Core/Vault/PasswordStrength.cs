namespace Shiguang.Core.Vault;

/// <summary>Coarse strength verdict for a password: 0 （很弱） through 4 （很强）.</summary>
public sealed record PasswordStrengthResult(int Score, string Label, double EntropyBits);

/// <summary>
/// A deliberately simple entropy estimator for UI feedback (create-vault
/// strength hint, generator strength label): pool size from the
/// character classes present, raised to the length. It is a guide for
/// the user, not a security proof — the vault's real defense is the
/// Argon2id cost on whatever password is chosen.
/// </summary>
public static class PasswordStrength
{
    /// <summary>Minimum length the vault accepts for a master password.</summary>
    public const int MinMasterPasswordLength = 8;

    public static PasswordStrengthResult Evaluate(string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return new PasswordStrengthResult(0, "未输入", 0);
        }

        var pool = 0;
        if (password.Any(char.IsLower))
        {
            pool += 26;
        }

        if (password.Any(char.IsUpper))
        {
            pool += 26;
        }

        if (password.Any(char.IsDigit))
        {
            pool += 10;
        }

        if (password.Any(c => !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c)))
        {
            pool += 33;
        }

        if (password.Any(char.IsWhiteSpace))
        {
            pool += 1;
        }

        // Non-ASCII letters (e.g. CJK) widen the pool substantially.
        if (password.Any(c => char.IsLetter(c) && c > 127))
        {
            pool += 100;
        }

        pool = Math.Max(pool, 2);
        var bits = password.Length * Math.Log2(pool);
        return bits switch
        {
            < 28 => new PasswordStrengthResult(0, "很弱", bits),
            < 50 => new PasswordStrengthResult(1, "弱", bits),
            < 75 => new PasswordStrengthResult(2, "中", bits),
            < 100 => new PasswordStrengthResult(3, "强", bits),
            _ => new PasswordStrengthResult(4, "很强", bits),
        };
    }
}
