using System.Text;

namespace Lari.AI.Runtime.Integrations.Mcp;

/// <summary>A server-sent event: its type (<c>message</c> when none was named), its data lines joined by line feeds, and its id.</summary>
internal sealed record McpSseEvent(string Type, string Data, string? Id);

/// <summary>
/// Reads server-sent events from a stream with a bound on the size of one event (all its lines) and, optionally, on the bytes of
/// the whole stream. It reads bytes and splits lines itself (line feed, carriage return or both), so a server that never ends a
/// line cannot make the host buffer without limit. An event that is cut off by the end of the stream is dropped, as the
/// format requires.
/// </summary>
internal sealed class McpSseReader
{
    private readonly Stream _stream;
    private readonly int _maxEventBytes;
    private readonly long _maxTotalBytes;
    private readonly string _serverName;
    private readonly byte[] _buffer = new byte[8192];
    private int _offset;
    private int _count;
    private long _total;
    private bool _afterCarriageReturn;
    private bool _started;

    public McpSseReader(Stream stream, int maxEventBytes, long maxTotalBytes, string serverName)
    {
        _stream = stream;
        _maxEventBytes = maxEventBytes;
        _maxTotalBytes = maxTotalBytes;
        _serverName = serverName;
    }

    /// <summary>Returns the next event, or <c>null</c> at the end of the stream.</summary>
    public async Task<McpSseEvent?> ReadEventAsync(CancellationToken cancellationToken)
    {
        string? type = null;
        string? id = null;
        StringBuilder? data = null;
        var eventBytes = 0;
        var hasData = false;

        while (true)
        {
            var line = await ReadLineAsync(cancellationToken, _maxEventBytes - eventBytes).ConfigureAwait(false);
            if (line is null)
            {
                return null;
            }

            eventBytes += Encoding.UTF8.GetByteCount(line) + 1;
            if (eventBytes > _maxEventBytes)
            {
                throw TooLarge();
            }

            if (line.Length == 0)
            {
                if (hasData)
                {
                    return new McpSseEvent(string.IsNullOrEmpty(type) ? "message" : type, data!.ToString(), id);
                }

                type = null;
                continue;
            }

            if (line[0] == ':')
            {
                continue;
            }

            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? string.Empty : line[(colon + 1)..];
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }

            switch (field)
            {
                case "event":
                    type = value;
                    break;
                case "data":
                    data ??= new StringBuilder();
                    if (hasData)
                    {
                        data.Append('\n');
                    }

                    data.Append(value);
                    hasData = true;
                    break;
                case "id":
                    id = value;
                    break;
            }
        }
    }

    // Reads one line. 'remaining' is what is left of the event budget, so the line is refused before it is held in full.
    private async Task<string?> ReadLineAsync(CancellationToken cancellationToken, int remaining)
    {
        var bytes = new List<byte>();
        while (true)
        {
            if (_offset == _count)
            {
                _count = await _stream.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                _offset = 0;
                if (_count == 0)
                {
                    // The end of the stream: a line that has no terminator is not a complete line.
                    return null;
                }

                _total += _count;
                if (_maxTotalBytes > 0 && _total > _maxTotalBytes)
                {
                    throw new McpRemoteException(
                        $"MCP server '{_serverName}' answered with more than {_maxTotalBytes} bytes.");
                }
            }

            var value = _buffer[_offset++];
            if (_afterCarriageReturn)
            {
                _afterCarriageReturn = false;
                if (value == (byte)'\n')
                {
                    // The line feed of a CRLF pair whose carriage return already ended the line.
                    continue;
                }
            }

            if (value == (byte)'\r')
            {
                _afterCarriageReturn = true;
                return Decode(bytes);
            }

            if (value == (byte)'\n')
            {
                return Decode(bytes);
            }

            bytes.Add(value);
            if (bytes.Count > remaining)
            {
                throw TooLarge();
            }
        }
    }

    private string Decode(List<byte> bytes)
    {
        var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(bytes);
        if (!_started)
        {
            _started = true;
            if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            {
                span = span[3..];
            }
        }

        return Encoding.UTF8.GetString(span);
    }

    private McpRemoteException TooLarge()
        => new($"MCP server '{_serverName}' sent an event larger than {_maxEventBytes} bytes.");
}
