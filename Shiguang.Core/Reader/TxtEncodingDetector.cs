using System.Text;

namespace Shiguang.Core.Reader;

/// <summary>
/// Encoding detection for novel TXT files (spike pipeline, hardened):
/// BOM wins; otherwise the head of the file is validated as strict
/// UTF-8 with a non-flushing decoder (so a multi-byte character cut by
/// the sample boundary cannot produce a false negative) and anything
/// that fails validation is treated as GBK — the encodings Chinese
/// web-novel TXT realistically uses. UTF-16 only ever arrives via BOM
/// or the import screen's explicit override (review ruling 4.2).
/// </summary>
public static class TxtEncodingDetector
{
    private static bool _providersRegistered;

    public static void RegisterProviders()
    {
        if (_providersRegistered)
        {
            return;
        }

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        _providersRegistered = true;
    }

    /// <summary>The result of resolving which encoding a TXT run decodes with.</summary>
    public sealed record ResolvedEncoding(Encoding Encoding, int BomLength)
    {
        /// <summary>
        /// Canonical web name stored on the book record. .NET reports
        /// the GBK encoding's web name as "gb2312" (same code page);
        /// the library normalizes it to "gbk" so stored values, the UI
        /// and user overrides all speak one name.
        /// </summary>
        public string WebName => Encoding.WebName == "gb2312" ? "gbk" : Encoding.WebName;
    }

    /// <summary>
    /// Resolves the encoding for a stream positioned anywhere (it is
    /// read from the start and left rewound). When
    /// <paramref name="overrideWebName"/> is set, that encoding is used
    /// and only its BOM (if present) is skipped.
    /// </summary>
    public static ResolvedEncoding Resolve(Stream stream, string? overrideWebName)
    {
        RegisterProviders();
        var head = ReadHead(stream, 256 * 1024);

        if (!string.IsNullOrWhiteSpace(overrideWebName))
        {
            var forced = Encoding.GetEncoding(overrideWebName);
            return new ResolvedEncoding(forced, BomLengthFor(head, forced));
        }

        if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
        {
            return new ResolvedEncoding(new UTF8Encoding(false), 3);
        }

        if (head.Length >= 2 && head[0] == 0xFF && head[1] == 0xFE)
        {
            return new ResolvedEncoding(Encoding.Unicode, 2);
        }

        if (head.Length >= 2 && head[0] == 0xFE && head[1] == 0xFF)
        {
            return new ResolvedEncoding(Encoding.BigEndianUnicode, 2);
        }

        return IsStrictUtf8(head, stream.Length <= head.Length)
            ? new ResolvedEncoding(new UTF8Encoding(false), 0)
            : new ResolvedEncoding(Encoding.GetEncoding("GBK"), 0);
    }

    private static int BomLengthFor(ReadOnlySpan<byte> head, Encoding encoding)
    {
        return encoding.WebName switch
        {
            "utf-8" when head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF => 3,
            "utf-16" when head.Length >= 2 && head[0] == 0xFF && head[1] == 0xFE => 2,
            "utf-16BE" when head.Length >= 2 && head[0] == 0xFE && head[1] == 0xFF => 2,
            _ => 0,
        };
    }

    private static byte[] ReadHead(Stream stream, int maxBytes)
    {
        var length = (int)Math.Min(stream.Length, maxBytes);
        var buffer = new byte[length];
        stream.Seek(0, SeekOrigin.Begin);
        var read = 0;
        while (read < length)
        {
            var n = stream.Read(buffer, read, length - read);
            if (n == 0)
            {
                break;
            }

            read += n;
        }

        stream.Seek(0, SeekOrigin.Begin);
        return buffer[..read];
    }

    private static bool IsStrictUtf8(byte[] sample, bool sampleIsWholeFile)
    {
        var strictUtf8 = new UTF8Encoding(false, true);
        try
        {
            var decoder = strictUtf8.GetDecoder();
            decoder.Fallback = DecoderFallback.ExceptionFallback;
            var chars = new char[4096];
            var offset = 0;
            while (offset < sample.Length)
            {
                var flush = sampleIsWholeFile && offset + chars.Length >= sample.Length;
                decoder.Convert(sample, offset, sample.Length - offset, chars, 0, chars.Length,
                    flush, out var used, out _, out _);
                if (used == 0)
                {
                    break;
                }

                offset += used;
            }

            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
