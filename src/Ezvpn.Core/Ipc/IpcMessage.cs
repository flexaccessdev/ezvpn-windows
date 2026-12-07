using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ezvpn.Core.Ipc;

/// <summary>
/// One line of the app/service protocol: a JSON object and a newline, UTF-8.
///
/// The app sends requests, each with an <c>id</c> the reply repeats:
/// <code>
/// {"id":1,"op":"hello","ipc":1}
/// {"id":2,"op":"start","name":"work","config":"{…ezvpn_start config…}"}
/// {"id":3,"op":"status"}
/// {"id":4,"op":"conn_path"}
/// {"id":5,"op":"stop"}
/// </code>
/// The service answers <c>{"id":…,"ok":true}</c> (with the status or
/// connection-path document in <c>json</c>, or its own version in
/// <c>message</c> for <c>hello</c>) or <c>{"id":…,"ok":false,"error":"…"}</c>,
/// and reports the tunnel's state changes as they happen:
/// <code>
/// {"event":"connected"}
/// {"event":"reconnecting","message":"…"}
/// {"event":"ended","message":"…"}
/// </code>
/// A connection carries one tunnel: closing it stops the tunnel.
/// </summary>
internal sealed class IpcMessage
{
    public const string OpHello = "hello";
    public const string OpStart = "start";
    public const string OpStatus = "status";
    public const string OpConnPath = "conn_path";
    public const string OpStop = "stop";

    public const string EventReconnecting = "reconnecting";
    public const string EventConnected = "connected";
    public const string EventEnded = "ended";

    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [JsonPropertyName("id")]
    public long? Id { get; set; }

    [JsonPropertyName("op")]
    public string? Op { get; set; }

    /// <summary><c>hello</c>: the sender's <see cref="ServicePipe.ProtocolVersion"/>.</summary>
    [JsonPropertyName("ipc")]
    public int? Ipc { get; set; }

    /// <summary><c>start</c>: the profile's name, for the service's log only.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary><c>start</c>: the <c>ezvpn_start</c> config JSON, secrets included.</summary>
    [JsonPropertyName("config")]
    public string? Config { get; set; }

    [JsonPropertyName("ok")]
    public bool? Ok { get; set; }

    /// <summary>A reply's document: the status or connection-path JSON.</summary>
    [JsonPropertyName("json")]
    public string? Json { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("event")]
    public string? Event { get; set; }

    /// <summary>An event's error or reason; the service version in a <c>hello</c> reply.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    /// <summary>The line to send, newline included. The serializer escapes any newline inside a value.</summary>
    public byte[] ToLine() => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this, Options) + "\n");

    /// <summary>Parse a received line, or null when it is not a JSON object of this shape.</summary>
    public static IpcMessage? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<IpcMessage>(line, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Reads newline-terminated UTF-8 lines from a stream, refusing a line longer
/// than a limit: the service reads what any local user sends it, and must not
/// buffer without bound.
/// </summary>
internal sealed class LineReader
{
    private readonly Stream _stream;
    private readonly int _maxBytes;
    private byte[] _buffer = new byte[8192];
    private int _length;
    private int _scanned;

    public LineReader(Stream stream, int maxBytes)
    {
        _stream = stream;
        _maxBytes = maxBytes;
    }

    /// <summary>
    /// The next line without its newline, or null at the end of the stream (an
    /// unterminated tail is dropped). Throws <see cref="InvalidDataException"/>
    /// for a line over the limit.
    /// </summary>
    public async Task<string?> ReadLineAsync(CancellationToken cancel)
    {
        while (true)
        {
            var newline = Array.IndexOf(_buffer, (byte)'\n', _scanned, _length - _scanned);
            if (newline >= 0)
            {
                // One read can bring in the rest of a line that is over the
                // limit together with its newline.
                if (newline > _maxBytes)
                {
                    throw new InvalidDataException($"A line is longer than {_maxBytes} bytes.");
                }
                var line = Encoding.UTF8.GetString(_buffer, 0, newline);
                var rest = _length - newline - 1;
                Buffer.BlockCopy(_buffer, newline + 1, _buffer, 0, rest);
                _length = rest;
                _scanned = 0;
                return line;
            }
            _scanned = _length;
            if (_length > _maxBytes)
            {
                throw new InvalidDataException($"A line is longer than {_maxBytes} bytes.");
            }
            if (_length == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }
            var read = await _stream.ReadAsync(_buffer.AsMemory(_length), cancel).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }
            _length += read;
        }
    }
}
