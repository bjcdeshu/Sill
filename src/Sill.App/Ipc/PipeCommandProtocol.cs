#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Sill.Contracts;

namespace Sill.App.Ipc;

public static class PipeCommandProtocol
{
    public const int MaxPayloadBytes = 4096;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed record WireEnvelope(
        int Version,
        AppCommandKind Kind,
        long? ArgumentMs,
        double? NormalizedX = null,
        double? NormalizedY = null,
        string? MonitorId = null);

    public static byte[] SerializeToFrame(AppCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var envelope = new WireEnvelope(
            1,
            command.Kind,
            command.ArgumentMs,
            command.NormalizedX,
            command.NormalizedY,
            command.MonitorId);
        string json = JsonSerializer.Serialize(envelope, SerializerOptions) + "\n";
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        if (bytes.Length > MaxPayloadBytes)
        {
            throw new InvalidOperationException($"Serialized IPC frame ({bytes.Length} bytes) exceeds {MaxPayloadBytes} limit.");
        }
        return bytes;
    }

    public static bool TryDeserializeFrame(ReadOnlySpan<byte> utf8Payload, out AppCommand? command)
    {
        command = null;
        if (utf8Payload.IsEmpty || utf8Payload.Length > MaxPayloadBytes)
        {
            return false;
        }

        // Trim trailing CR/LF/whitespace
        int end = utf8Payload.Length;
        while (end > 0 && (utf8Payload[end - 1] == (byte)'\n' || utf8Payload[end - 1] == (byte)'\r' || utf8Payload[end - 1] == (byte)' '))
        {
            end--;
        }

        int start = 0;
        while (start < end && (utf8Payload[start] == (byte)' ' || utf8Payload[start] == (byte)'\t'))
        {
            start++;
        }

        if (end <= start)
        {
            return false;
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<WireEnvelope>(utf8Payload.Slice(start, end - start), SerializerOptions);
            if (envelope is null || envelope.Version != 1 || !Enum.IsDefined(envelope.Kind))
            {
                return false;
            }

            command = new AppCommand(
                envelope.Kind,
                envelope.ArgumentMs,
                envelope.NormalizedX,
                envelope.NormalizedY,
                envelope.MonitorId);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static async Task<AppCommand?> ReadBoundedFrameAsync(Stream stream, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxPayloadBytes + 1);
        try
        {
            int totalRead = 0;
            while (totalRead <= MaxPayloadBytes)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(totalRead, (MaxPayloadBytes + 1) - totalRead), cancel).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                int newlineIdx = Array.IndexOf(buffer, (byte)'\n', totalRead, read);
                totalRead += read;
                if (newlineIdx >= 0)
                {
                    return TryDeserializeFrame(buffer.AsSpan(0, newlineIdx + 1), out AppCommand? cmd) ? cmd : null;
                }
            }

            if (totalRead > MaxPayloadBytes || totalRead == 0)
            {
                return null;
            }

            return TryDeserializeFrame(buffer.AsSpan(0, totalRead), out AppCommand? finalCmd) ? finalCmd : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
