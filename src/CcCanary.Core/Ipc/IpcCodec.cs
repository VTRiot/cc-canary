using System.Buffers.Binary;
using System.Text.Json;

namespace CcCanary.Core.Ipc;

// Wire format: 4-byte little-endian body length, then a UTF-8 JSON body. The length is checked before anything is allocated.
public static class IpcCodec
{
    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken ct, int maxBytes = IpcProtocol.MaxMessageBytes, JsonSerializerOptions? json = null)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value, json ?? IpcProtocol.Json);
        if (body.Length > maxBytes) throw new InvalidDataException($"message too long: {body.Length} > {maxBytes}");
        var buf = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buf, body.Length);
        body.CopyTo(buf, 4);
        await stream.WriteAsync(buf, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken ct, int maxBytes = IpcProtocol.MaxMessageBytes)
    {
        var head = new byte[4];
        await ReadExactAsync(stream, head, ct).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (len < 0 || len > maxBytes) throw new InvalidDataException($"message length refused: {len} (limit {maxBytes})");
        var body = new byte[len];
        await ReadExactAsync(stream, body, ct).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<T>(body, IpcProtocol.Json)
                   ?? throw new InvalidDataException("message body is null");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("message body is not valid", e);
        }
    }

    private static async Task ReadExactAsync(Stream s, byte[] buf, CancellationToken ct)
    {
        var got = 0;
        while (got < buf.Length)
        {
            var n = await s.ReadAsync(buf.AsMemory(got), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("the other side closed the pipe");
            got += n;
        }
    }
}
