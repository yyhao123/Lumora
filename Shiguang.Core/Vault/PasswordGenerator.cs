using System.Security.Cryptography;

namespace Shiguang.Core.Vault;

/// <summary>
/// Password generator with the two modes every major vault ships
/// (plan doc §1): random passwords from selectable character classes,
/// and passphrases from a built-in word list. All randomness comes from
/// the OS CSPRNG — never from <see cref="Random"/>.
/// </summary>
public static class PasswordGenerator
{
    public const string Lowercase = "abcdefghijkmnopqrstuvwxyz"; // no 'l' (looks like 1)
    public const string Uppercase = "ABCDEFGHJKLMNPQRSTUVWXYZ"; // no 'I'/'O' (look like 1/0)
    public const string Digits = "23456789"; // no 0/1 lookalikes
    public const string Symbols = "!@#$%^&*()-_=+[]{}<>?";

    public const int MinLength = 8;
    public const int MaxLength = 64;
    public const int MinWordCount = 3;
    public const int MaxWordCount = 8;

    /// <summary>
    /// Generates a random password guaranteeing at least one character
    /// from every enabled class, then shuffles so the guaranteed
    /// characters are not predictably placed.
    /// </summary>
    public static string GeneratePassword(
        int length,
        bool includeUppercase = true,
        bool includeLowercase = true,
        bool includeDigits = true,
        bool includeSymbols = true)
    {
        var classes = new List<string>(4);
        if (includeLowercase)
        {
            classes.Add(Lowercase);
        }

        if (includeUppercase)
        {
            classes.Add(Uppercase);
        }

        if (includeDigits)
        {
            classes.Add(Digits);
        }

        if (includeSymbols)
        {
            classes.Add(Symbols);
        }

        if (classes.Count == 0)
        {
            throw new ArgumentException("At least one character class must be enabled.");
        }

        length = Math.Clamp(length, Math.Max(MinLength, classes.Count), MaxLength);
        var pool = string.Concat(classes);
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            // One guaranteed character per enabled class first…
            chars[i] = i < classes.Count
                ? classes[i][RandomNumberGenerator.GetInt32(classes[i].Length)]
                : pool[RandomNumberGenerator.GetInt32(pool.Length)];
        }

        // …then a Fisher–Yates shuffle so they can land anywhere.
        for (var i = length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);
    }

    /// <summary>
    /// Generates a passphrase of <paramref name="wordCount"/> words from
    /// the built-in list, joined by <paramref name="separator"/>,
    /// optionally capitalized and with a random two-digit number
    /// appended (the shape password policies most often demand).
    /// </summary>
    public static string GeneratePassphrase(
        int wordCount,
        string separator = "-",
        bool capitalize = false,
        bool includeNumber = false)
    {
        wordCount = Math.Clamp(wordCount, MinWordCount, MaxWordCount);
        var words = new string[wordCount];
        for (var i = 0; i < wordCount; i++)
        {
            var word = WordList[RandomNumberGenerator.GetInt32(WordList.Length)];
            words[i] = capitalize ? char.ToUpperInvariant(word[0]) + word[1..] : word;
        }

        var passphrase = string.Join(separator, words);
        return includeNumber ? $"{passphrase}{separator}{RandomNumberGenerator.GetInt32(10, 100)}" : passphrase;
    }

    /// <summary>
    /// Built-in passphrase vocabulary (256 common, easy-to-type words;
    /// 8 bits of entropy per word before separator/number options).
    /// </summary>
    private static readonly string[] WordList =
    [
        "apple", "anchor", "animal", "answer", "april", "arch", "army", "arrow",
        "artist", "aspect", "atom", "author", "auto", "autumn", "avenue", "axis",
        "baby", "baker", "balance", "banana", "banner", "basic", "basket", "battle",
        "beach", "beam", "bean", "bear", "beauty", "beef", "beer", "bell",
        "belt", "bench", "berry", "bicycle", "bird", "birth", "blade", "blanket",
        "blast", "blend", "bless", "blind", "block", "bloom", "blue", "board",
        "boat", "bonus", "book", "boost", "border", "boring", "borrow", "boss",
        "bottom", "bounce", "box", "brain", "branch", "brave", "bread", "breeze",
        "brick", "bridge", "brief", "bright", "brook", "broom", "brother", "brown",
        "brush", "bubble", "bucket", "budget", "buffer", "build", "bulb", "bulk",
        "bullet", "bundle", "burger", "burst", "bus", "business", "butter", "button",
        "buyer", "cabin", "cable", "cage", "cake", "call", "calm", "camera",
        "camp", "canal", "cancel", "candy", "canvas", "canyon", "capable", "capital",
        "captain", "car", "carbon", "card", "cargo", "carpet", "carry", "cart",
        "case", "cash", "castle", "casual", "cat", "catalog", "catch", "category",
        "cattle", "caught", "cause", "caution", "cave", "ceiling", "celery", "cement",
        "census", "century", "cereal", "certain", "chair", "chalk", "champion", "chaos",
        "chapter", "charge", "chase", "chat", "cheap", "check", "cheese", "chef",
        "cherry", "chest", "chicken", "chief", "child", "chimney", "choice", "chronic",
        "chuckle", "church", "cinnamon", "circle", "citizen", "city", "civil", "claim",
        "clap", "clarify", "claw", "clay", "clean", "clerk", "clever", "click",
        "client", "cliff", "climb", "clinic", "clip", "clock", "closet", "cloud",
        "clown", "club", "clump", "cluster", "clutch", "coach", "coast", "coconut",
        "code", "coffee", "coil", "coin", "collect", "color", "column", "combine",
        "come", "comfort", "comic", "common", "company", "meadow", "copper", "copy",
        "coral", "core", "corn", "correct", "cost", "cotton", "couch", "country",
        "couple", "course", "cousin", "cover", "coyote", "crack", "cradle", "craft",
        "cram", "crane", "crash", "crater", "crawl", "crazy", "cream", "credit",
        "creek", "crew", "cricket", "crime", "crisp", "critic", "crop", "cross",
        "crouch", "crowd", "crucial", "cruel", "cruise", "crumble", "crunch", "crush",
        "cry", "crystal", "cube", "culture", "cup", "cupboard", "curious", "current",
        "curtain", "curve", "cushion", "custom", "cute", "cycle", "dad", "damage",
        "damp", "dance", "danger", "daring", "dash", "daughter", "dawn", "day",
        "deal", "debate", "debris", "decade", "december", "decide", "decline", "decorate",
        "decrease", "deer", "defense", "defy", "degree", "delay", "deliver", "demand",
        "demise", "denial", "dentist", "deny", "depart", "depend", "deposit", "depth",
        "deputy", "derive", "describe", "desert", "design", "desk", "despair", "destroy",
        "detail", "detect", "develop", "device", "devote", "diagram", "dial", "diamond",
    ];
}
