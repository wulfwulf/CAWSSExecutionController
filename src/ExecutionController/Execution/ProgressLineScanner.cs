using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ExecutionController.Execution;

/// <summary>
/// A write-only stream that scans text for progress lines ending in CAWSS_PROGRESS=&lt;0-100&gt; and keeps
/// the newest. Uses constant memory, so a workload's whole log can be streamed through it.
/// </summary>
public sealed partial class ProgressLineScanner : Stream
{
    // The token ends its line and is the whole line or follows whitespace, e.g. a logging prefix.
    [GeneratedRegex(@"(?:^|\s)CAWSS_PROGRESS=(\d{1,3}(?:\.\d+)?)\s*$")]
    private static partial Regex ProgressLine();

    // A progress line's token is at its end, so only the tail of a long line is kept.
    private const int MaxKeptLineLength = 256;

    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _line = new();

    /// <summary>0-100 from the newest progress line so far, or null if there was none.</summary>
    public decimal? LatestPercent { get; private set; }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var chars = new char[_decoder.GetCharCount(buffer, offset, count)];
        _decoder.GetChars(buffer, offset, count, chars, 0);
        foreach (var character in chars)
        {
            if (character == '\n')
            {
                EndLine();
            }
            else
            {
                _line.Append(character);
                if (_line.Length > MaxKeptLineLength)
                {
                    _line.Remove(0, _line.Length - MaxKeptLineLength);
                }
            }
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        Write(buffer, offset, count);
        return Task.CompletedTask;
    }

    /// <summary>Scans a last line that has no trailing newline. Call it before reading LatestPercent.</summary>
    public override void Flush() => EndLine();

    private void EndLine()
    {
        var match = ProgressLine().Match(_line.ToString());
        if (match.Success)
        {
            LatestPercent = Math.Clamp(decimal.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), 0m, 100m);
        }

        _line.Clear();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
