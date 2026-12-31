using System.Text;

namespace MacExplorer.Services.Plugins;

/// <summary>Reads line-oriented subprocess protocols without allowing an unbounded string allocation.</summary>
internal sealed class BoundedLineReader
{
    private readonly Stream _stream;
    private readonly Decoder _decoder;
    private readonly bool _stripLeadingBom;
    private readonly int _maxChars;
    private readonly bool _truncateOverflow;
    private readonly byte[] _byteBuffer = new byte[4096];
    private readonly char[] _charBuffer;
    private int _offset;
    private int _count;
    private bool _seenAnyChar;
    private bool _eof;

    internal BoundedLineReader(StreamReader reader, int maxChars, bool truncateOverflow = false)
    {
        _stream = reader.BaseStream;
        var encoding = reader.CurrentEncoding;
        _decoder = encoding.GetDecoder();
        _stripLeadingBom = encoding.GetPreamble().Length > 0;
        _charBuffer = new char[encoding.GetMaxCharCount(_byteBuffer.Length) + 2];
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
            while (_offset == _count)
            {
                if (_eof)
                {
                    if (pendingCarriageReturn) Append('\r');
                    return line == null ? null : Finish();
                }

                // Read directly from BaseStream so an exact 4096-byte UTF-8 pipe chunk with
                // multi-byte characters is decoded immediately instead of blocking inside
                // StreamReader.ReadAsync waiting to fill a 4096-char buffer.
                var bytesRead = await _stream.ReadAsync(_byteBuffer.AsMemory(), token).ConfigureAwait(false);
                _offset = 0;
                if (bytesRead == 0)
                {
                    _eof = true;
                    _count = _decoder.GetChars(Array.Empty<byte>(), 0, 0, _charBuffer, 0, flush: true);
                    if (_count == 0)
                    {
                        if (pendingCarriageReturn) Append('\r');
                        return line == null ? null : Finish();
                    }
                }
                else
                {
                    _count = _decoder.GetChars(_byteBuffer, 0, bytesRead, _charBuffer, 0, flush: false);
                }

                if (!_seenAnyChar && _count > 0)
                {
                    _seenAnyChar = true;
                    if (_stripLeadingBom && _charBuffer[0] == '\uFEFF')
                        _offset = 1;
                }
            }

            while (_offset < _count)
            {
                var ch = _charBuffer[_offset++];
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
