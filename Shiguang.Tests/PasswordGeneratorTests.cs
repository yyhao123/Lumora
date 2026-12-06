using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// The generator (stage 4) is the vault's only password source, so its
/// guarantees are pinned here: requested length, at least one character
/// from every enabled class, no lookalike characters ever, passphrase
/// shape, and strength labels that move monotonically with entropy.
/// </summary>
public sealed class PasswordGeneratorTests
{
    private const string Lookalikes = "lIO01|`'\"";

    [Fact]
    public void GeneratedPasswordHasRequestedLengthAndAllEnabledClasses()
    {
        for (var i = 0; i < 50; i++)
        {
            var password = PasswordGenerator.GeneratePassword(20);
            Assert.Equal(20, password.Length);
            Assert.Contains(password, c => PasswordGenerator.Uppercase.Contains(c));
            Assert.Contains(password, c => PasswordGenerator.Lowercase.Contains(c));
            Assert.Contains(password, c => PasswordGenerator.Digits.Contains(c));
            Assert.Contains(password, c => PasswordGenerator.Symbols.Contains(c));
        }
    }

    [Fact]
    public void GeneratedPasswordNeverContainsLookalikeCharacters()
    {
        for (var i = 0; i < 200; i++)
        {
            var password = PasswordGenerator.GeneratePassword(32);
            Assert.DoesNotContain(password, c => Lookalikes.Contains(c));
        }
    }

    [Fact]
    public void GeneratedPasswordRespectsDisabledClasses()
    {
        var password = PasswordGenerator.GeneratePassword(16, includeUppercase: false, includeLowercase: true, includeDigits: false, includeSymbols: false);
        Assert.All(password, c => Assert.Contains(c, PasswordGenerator.Lowercase));
    }

    [Fact]
    public void GeneratedPasswordClampsLength()
    {
        Assert.Equal(PasswordGenerator.MinLength, PasswordGenerator.GeneratePassword(1).Length);
        Assert.Equal(PasswordGenerator.MaxLength, PasswordGenerator.GeneratePassword(500).Length);
    }

    [Fact]
    public void GeneratedPasswordThrowsWhenNoClassEnabled()
    {
        Assert.Throws<ArgumentException>(() =>
            PasswordGenerator.GeneratePassword(16, includeUppercase: false, includeLowercase: false, includeDigits: false, includeSymbols: false));
    }

    [Fact]
    public void GeneratedPasswordsAreNotRepeating()
    {
        var samples = Enumerable.Range(0, 20).Select(_ => PasswordGenerator.GeneratePassword(20)).ToArray();
        Assert.Equal(samples.Length, samples.Distinct().Count());
    }

    [Fact]
    public void PassphraseHasRequestedWordCountAndSeparator()
    {
        var phrase = PasswordGenerator.GeneratePassphrase(5, includeNumber: true);
        var parts = phrase.Split('-');
        // Five words plus the appended two-digit number as its own segment.
        Assert.Equal(6, parts.Length);
        Assert.All(parts.Take(5), part => Assert.Matches("^[a-z]+$", part));
        Assert.Matches("^[0-9]{2}$", parts[^1]);
    }

    [Fact]
    public void PassphraseWithoutNumberIsWordsOnly()
    {
        var phrase = PasswordGenerator.GeneratePassphrase(4, includeNumber: false);
        Assert.All(phrase.Split('-'), part => Assert.Matches("^[a-z]+$", part));
    }

    [Fact]
    public void PassphraseClampsWordCount()
    {
        Assert.Equal(PasswordGenerator.MinWordCount, PasswordGenerator.GeneratePassphrase(1, includeNumber: false).Split('-').Length);
        Assert.Equal(PasswordGenerator.MaxWordCount, PasswordGenerator.GeneratePassphrase(99, includeNumber: false).Split('-').Length);
    }

    [Fact]
    public void StrengthLabelsIncreaseWithEntropy()
    {
        Assert.Equal("很弱", PasswordStrength.Evaluate("abc").Label);
        Assert.Equal("很强", PasswordStrength.Evaluate(PasswordGenerator.GeneratePassword(24)).Label);
        var passphrase = PasswordStrength.Evaluate(PasswordGenerator.GeneratePassphrase(5));
        Assert.True(passphrase.EntropyBits >= 40, $"passphrase bits {passphrase.EntropyBits}");
    }

    [Fact]
    public void StrengthHandlesEmptyInput()
    {
        var result = PasswordStrength.Evaluate(string.Empty);
        Assert.Equal(0, result.EntropyBits);
        Assert.Equal("未输入", result.Label);
    }
}
