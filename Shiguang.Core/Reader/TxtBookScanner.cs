using System.Text;

namespace Shiguang.Core.Reader;

/// <summary>Outcome of a TXT scan, beyond the chapters handed to the sink.</summary>
public sealed record TxtScanResult(
    int TotalChars,
    int ChapterCount,
    bool TilingExact,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Streaming TXT pipeline: decodes the file incrementally in 64 KB
/// chunks and only ever holds the current line plus the current
/// chapter (bounded by the pseudo-chapter threshold) — the whole book
/// is never in memory (spike-verified shape, review condition on IO).
///
/// Byte accounting: every decoded line is re-encoded to count its
/// on-disk bytes (decoding was lossless, so the count is exact), and
/// the run ends with the tiling reconciliation — BOM + Σ line bytes
/// vs. file size (review condition 6). A file with illegal byte
/// sequences decodes through the replacement fallback; the
/// replacement characters re-encode to a different byte count, the
/// tiling check FAILS, and the book is flagged damaged instead of
/// silently drifting offsets (review R9). Line boundaries are '\n',
/// '\r\n' and lone '\r' (the \r-only archival form is a corpus case).
/// </summary>
public static class TxtBookScanner
{
    /// <summary>
    /// Safety valve for pathological files: a single "line" longer
    /// than this is force-emitted in chunks so the line buffer itself
    /// cannot grow unbounded (a file with no line breaks at all). The
    /// paragraph strategy stitches the chunks back together.
    /// </summary>
    private const int MaxLineChars = 262_144;

    public static TxtScanResult Scan(
        Stream stream,
        long fileBytes,
        Encoding encoding,
        int bomLength,
        ReaderImportOptions options,
        ChapterHeadingRules rules,
        Action<ReaderChapterDraft> sink)
    {
        var assembler = new ChapterAssembler(options, rules, sink);
        long accountedBytes = bomLength;

        var countingEncoding = (Encoding)encoding.Clone();
        countingEncoding.DecoderFallback = DecoderFallback.ReplacementFallback;

        void EmitLine(string content, string rawWithTerminator)
        {
            accountedBytes += countingEncoding.GetByteCount(rawWithTerminator);
            assembler.AddLine(content);
        }

        stream.Seek(bomLength, SeekOrigin.Begin);
        var decoder = countingEncoding.GetDecoder();
        var byteBuffer = new byte[1 << 16];
        var charBuffer = new char[(1 << 16) + 16];
        var raw = new StringBuilder(256);
        var contentLength = 0;
        var pendingCr = false;

        void EmitCurrentLine()
        {
            var rawText = raw.ToString();
            EmitLine(rawText[..contentLength], rawText);
            raw.Clear();
            contentLength = 0;
        }

        void Feed(char c)
        {
            if (pendingCr)
            {
                // The previous '\r' ended the line; a following '\n' is
                // part of the same terminator (counted, not content).
                pendingCr = false;
                if (c == '\n')
                {
                    raw.Append(c);
                    EmitCurrentLine();
                    return;
                }

                EmitCurrentLine();
            }

            if (c == '\r')
            {
                raw.Append(c);
                pendingCr = true;
            }
            else if (c == '\n')
            {
                raw.Append(c);
                EmitCurrentLine();
            }
            else
            {
                raw.Append(c);
                contentLength++;
                if (contentLength >= MaxLineChars)
                {
                    EmitCurrentLine();
                }
            }
        }

        int bytesRead;
        var eof = false;
        while (!eof)
        {
            bytesRead = stream.Read(byteBuffer, 0, byteBuffer.Length);
            eof = bytesRead == 0;
            var byteOffset = 0;
            while (byteOffset < bytesRead || eof)
            {
                decoder.Convert(byteBuffer, byteOffset, bytesRead - byteOffset,
                    charBuffer, 0, charBuffer.Length, eof,
                    out var usedBytes, out var usedChars, out _);
                byteOffset += usedBytes;
                for (var i = 0; i < usedChars; i++)
                {
                    Feed(charBuffer[i]);
                }

                if (eof)
                {
                    break;
                }

                if (usedBytes == 0 && usedChars == 0)
                {
                    break;
                }
            }
        }

        if (pendingCr || raw.Length > 0)
        {
            EmitCurrentLine();
        }

        assembler.Finish();

        var tilingExact = accountedBytes == fileBytes;
        var warnings = new List<string>();
        if (!tilingExact)
        {
            warnings.Add("文件包含无法按所选编码解码的字节，可能是文件损坏或编码选择不对；已按最佳努力导入，书内偏移可信度降级。");
        }

        return new TxtScanResult(assembler.TotalChars, assembler.EmittedCount, tilingExact, warnings);
    }

    /// <summary>The encoding instance must be re-derivable from its stored web name.</summary>
    public static Encoding EncodingFromName(string webName)
    {
        TxtEncodingDetector.RegisterProviders();
        return Encoding.GetEncoding(webName);
    }
}
