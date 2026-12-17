using System.Text;

namespace MacExplorer.Services.Plugins;

/// <summary>Reads line-oriented subprocess protocols without allowing an unbounded string allocation.</summary>
internal sealed class BoundedLineReader
{
    private readonly StreamReader _reader;
    private readonly int _maxChars;
    private readonly bool _truncateOverflow;
    private readonly char[] _buffer = new char[4096];
    private int _offset;
    private int _count;
    private bool _eof;

    internal BoundedLineReader(StreamReader reader, int maxChars, bool truncateOverflow = false)
    {
        _reader = reader;
        _maxChars = Math.Max(1, maxChars);
        _truncateOverflow = truncateOverflow;
    }

    internal async ValueTask<string?> ReadLineAsync(CancellationToken token = default)
    {
        StringBuilder? line = null;
        var truncated = false;
        var pendingCarriageReturn = false;

        void Append(char ch)
        {
            if (line == null) line = new StringBuilder(Math.Min(256, _maxChars));
            if (line.Length < _maxChars)
            {
                line.Append(ch);
                return;
            }
            if (!_truncateOverflow)
                throw new InvalidDataException($"单行协议数据超过 {_maxChars} 字符上限。");
            truncated = true;
        }

        string Finish()
        {
            if (line == null) return "";
            if (truncated) line.Append('…');
            return line.ToString();
        }

        while (true)
        {
            if (_offset == _count)
            {
                if (_eof)
                {
                    if (pendingCarriageReturn) Append('\r');
                    return line == null ? null : Finish();
                }
                _offset = 0;
                _count = await _reader.ReadAsync(_buffer.AsMemory(), token).ConfigureAwait(false);
                if (_count == 0)
                {
                    _eof = true;
                    if (pendingCarriageReturn) Append('\r');
                    return line == null ? null : Finish();
                }
            }

            while (_offset < _count)
            {
                var ch = _buffer[_offset++];
                if (pendingCarriageReturn)
                {
                    pendingCarriageReturn = false;
                    if (ch == '\n') return Finish();
                    Append('\r');
                }
                if (ch == '\n')
                {
                    return Finish();
                }
                if (ch == '\r')
                {
                    pendingCarriageReturn = true;
                    continue;
                }
                Append(ch);
            }
        }
    }
}
