using System.Buffers.Binary;
using System.Text;

namespace GalaxyWearable.Windows.Services;

/// <summary>
/// Narrow Fit3 Health transport implementation for genuine pedometer intervals.
/// Incoming records are committed to Samsung Health through the Android Health Connect
/// bridge before the Fit3 SYNC_DATA response is acknowledged.
/// </summary>
public static class Fit3HealthProtocol
{
    public const int HealthServiceId = 10;
    private const int WearableCapabilityCommand = 32;
    private const int GeneralCapabilityCommand = 34;
    private const int SyncDataCommand = 2;
    private const int RequestDataCommand = 3;
    private const int SequenceParameter = 0xE0;
    private const int ProtocolParameter = 0xE1;
    private const long SamsungEpochOffsetSeconds = 631_152_000L;

    public sealed record StepInterval(long StartUnixTimeMilliseconds, long EndUnixTimeMilliseconds, int Count);

    public static byte[] MobileCapabilityRequest => new byte[] { 0x34 };

    public static bool TryCreateCapabilityResponse(
        byte[] message,
        out byte[] response,
        out bool requestData,
        out string diagnostic)
    {
        response = Array.Empty<byte>();
        requestData = false;
        diagnostic = string.Empty;

        if (message.Length < 2)
            return false;

        var header = message[0];
        var format = (header >> 7) & 1;
        var type = (header >> 6) & 1;
        var id = header & 0x3F;
        if (format != 1 || type != 0)
            return false;

        if (id == GeneralCapabilityCommand)
        {
            if (!TryReadParameter(message, 0xE0, 3, 2, out var sequence)
                || !TryReadParameter(message, ProtocolParameter, 6, 2, out var protocolVersion))
            {
                diagnostic = "Fit3 Health GM capability request had an invalid sequence or protocol field.";
                return true;
            }

            response = BuildGeneralCapabilityResponse(sequence, protocolVersion);
            diagnostic = $"Answered Fit3 Health general capability request (sequence {sequence}).";
            return true;
        }

        if (id == WearableCapabilityCommand)
        {
            if (!TryFindSequence(message, out var capabilitySequence))
            {
                diagnostic = "Fit3 Health wearable capability request did not contain a valid sequence.";
                return true;
            }

            response = BuildWearableCapabilityResponse(capabilitySequence);
            requestData = true;
            diagnostic = $"Answered Fit3 Health wearable capability request (sequence {capabilitySequence}).";
            return true;
        }

        return false;
    }

    public static byte[]? TryCreateEmptyRequestDataResponse(byte[] message)
    {
        // Samsung's companion returns a sequence-numbered empty response when the
        // band requests phone-originated records. Our initial bridge is band -> Health Connect.
        if (message.Length < 4 || message[0] != RequestDataCommand || message[1] != SequenceParameter)
            return null;

        var sequence = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(2, 2));
        if (sequence == 0)
            return null;

        return new byte[]
        {
            0x43, 0xE0,
            (byte)(sequence & 0xFF), (byte)(sequence >> 8),
            0x04, 0x02, 0x01, 0x01
        };
    }

    public static bool IsSyncDataRequest(byte[] message)
    {
        return message.Length >= 6
            && message[0] == 0x82
            && message[2] == SequenceParameter
            && (message[5] & 0xFF) == 7;
    }

    public static bool TryParseStepIntervals(
        byte[] message,
        out int sequence,
        out IReadOnlyList<StepInterval> intervals,
        out string diagnostic)
    {
        sequence = 0;
        intervals = Array.Empty<StepInterval>();
        diagnostic = string.Empty;

        if (!IsSyncDataRequest(message) || !TryReadSequence(message, out sequence))
        {
            diagnostic = "Health SYNC_DATA packet is not a recognised Fit3 pedometer interval batch.";
            return false;
        }

        var parsed = new SortedDictionary<long, StepInterval>();
        var offset = 6;
        var recordsRead = 0;
        var finished = false;

        // Each type-7 PedometerStepCount record has a continuation byte followed by
        // a fixed, ordered set of twelve typed fields. Reject unknown layouts.
        int[] fieldIds = { 5, 1, 2, 3, 16, 17, 18, 19, 20, 21, 22, 23 };
        while (offset < message.Length && recordsRead < 128)
        {
            var continuation = message[offset++];
            if (continuation is not 0 and not 1)
            {
                diagnostic = "Fit3 step batch contains an unknown continuation marker.";
                return false;
            }

            uint? startSeconds = null;
            int? count = null;
            double distanceMeters = 0;
            double calories = 0;
            int walk = 0;
            int run = 0;
            int durationMilliseconds = 0;

            foreach (var fieldId in fieldIds)
            {
                if (offset >= message.Length || (message[offset++] & 0xFF) != fieldId)
                {
                    diagnostic = $"Fit3 step record field order was unexpected at field {fieldId}.";
                    return false;
                }

                var width = fieldId == 23 ? 1 : 4;
                if (offset + width > message.Length)
                {
                    diagnostic = "Fit3 step record ended before all fields were received.";
                    return false;
                }

                if (width == 1)
                {
                    offset++;
                    continue;
                }

                var raw = BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(offset, 4));
                offset += 4;
                switch (fieldId)
                {
                    case 1:
                        startSeconds = unchecked((uint)raw);
                        break;
                    case 16:
                        count = raw;
                        break;
                    case 17:
                        distanceMeters = BitConverter.Int32BitsToSingle(raw);
                        break;
                    case 19:
                        calories = BitConverter.Int32BitsToSingle(raw);
                        break;
                    case 20:
                        run = raw;
                        break;
                    case 21:
                        walk = raw;
                        break;
                    case 22:
                        durationMilliseconds = raw;
                        break;
                }
            }

            if (startSeconds is null || count is null
                || count.Value is < 0 or > 100_000
                || walk < 0 || walk > count.Value
                || run < 0 || run > count.Value
                || !double.IsFinite(distanceMeters) || distanceMeters is < 0 or > 100_000
                || !double.IsFinite(calories) || calories is < 0 or > 10_000
                || durationMilliseconds is < 0 or > 86_400_000)
            {
                diagnostic = "Fit3 step record contained an out-of-range value.";
                return false;
            }

            var unixSeconds = (long)startSeconds.Value + SamsungEpochOffsetSeconds;
            var startMilliseconds = checked(unixSeconds * 1000L);
            if (startMilliseconds < DateTimeOffset.UnixEpoch.ToUnixTimeMilliseconds()
                || startMilliseconds > DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds())
            {
                diagnostic = "Fit3 step record timestamp was outside the accepted time range.";
                return false;
            }

            if (count.Value > 0)
            {
                // Fit3 pedometer records are minute bins. Canonicalise their timestamps so
                // replayed/corrected packets for the same minute upsert one Health Connect row.
                var minuteStart = startMilliseconds / 60_000L * 60_000L;
                var duration = durationMilliseconds is > 0 and <= 60_000
                    ? durationMilliseconds
                    : 60_000;
                var item = new StepInterval(minuteStart, checked(minuteStart + duration), count.Value);
                if (!parsed.TryGetValue(minuteStart, out var previous) || item.Count > previous.Count)
                    parsed[minuteStart] = item;
            }

            recordsRead++;
            if (continuation == 0)
            {
                finished = true;
                break;
            }
        }

        if (!finished || offset != message.Length)
        {
            diagnostic = "Fit3 step batch was incomplete or contained trailing bytes.";
            return false;
        }

        intervals = parsed.Values.ToArray();
        diagnostic = $"Decoded {intervals.Count} Fit3 pedometer intervals from Health sequence {sequence}.";
        return true;
    }

    public static byte[] BuildSyncDataSuccessResponse(int sequence)
    {
        if (sequence is < 1 or > 0xFFFF)
            throw new ArgumentOutOfRangeException(nameof(sequence));

        return new byte[]
        {
            0x42, 0x02, 0xE0,
            (byte)(sequence & 0xFF), (byte)(sequence >> 8),
            0x04, 0x02, 0x01, 0x01
        };
    }

    public static byte[] BuildLargeDataAcknowledgement(int chunkCount, bool accepted)
    {
        if (chunkCount is < 0 or > 256)
            throw new ArgumentOutOfRangeException(nameof(chunkCount));

        return new byte[]
        {
            0x3E, accepted ? (byte)0x09 : (byte)0x08,
            (byte)(chunkCount & 0xFF),
            (byte)((chunkCount >> 8) & 0xFF),
            (byte)((chunkCount >> 16) & 0xFF),
            (byte)((chunkCount >> 24) & 0xFF)
        };
    }

    public static byte[] BuildRequestData(int sequence, DateTimeOffset now)
    {
        if (sequence is < 1 or > 0xFFFF)
            throw new ArgumentOutOfRangeException(nameof(sequence));

        var endSeconds = (uint)Math.Clamp(
            now.ToUnixTimeSeconds() - SamsungEpochOffsetSeconds,
            0,
            uint.MaxValue);

        using var stream = new MemoryStream();
        stream.WriteByte(RequestDataCommand);
        WriteShortParameter(stream, SequenceParameter, sequence);
        stream.Write(new byte[] { 5, 25, 1, 0, 2, 0, 0, 3, 4, 51 });
        WriteIntParameter(stream, 4, 0);
        WriteIntParameter(stream, 5, 0);
        WriteIntParameter(stream, 6, unchecked((int)endSeconds));
        stream.Write(new byte[] { 7, 1 });
        return stream.ToArray();
    }

    private static byte[] BuildGeneralCapabilityResponse(int sequence, int protocolVersion)
    {
        using var stream = new MemoryStream();
        stream.WriteByte(0xE2);
        stream.WriteByte(6);
        WriteByteParameter(stream, 0xD0, 2);
        WriteByteParameter(stream, 0xD1, 0);
        WriteIntParameter(stream, 0xD2, 7_006_011);
        WriteIntParameter(stream, 0xD3, 6_040_000);
        WriteShortParameter(stream, SequenceParameter, sequence);
        WriteShortParameter(stream, ProtocolParameter, protocolVersion);
        return stream.ToArray();
    }

    private static byte[] BuildWearableCapabilityResponse(int sequence)
    {
        var parameters = new List<byte[]>
        {
            ShortParameter(SequenceParameter, sequence),
            new byte[] { 0xA1, 0x04, 0x51 },
            IntParameter(0xA2, 7_006_011),
            StringParameter(0xC0, "com.samsung.android.app.shealth.RESPONSE_CAPABILITY"),
            StringParameter(0xC1, "shealth"),
            StringParameter(0xC2, "wearable"),
            StringParameter(0xAE, "{\"pedometer\":\"4\"}"),
            StringParameter(0xAF, "{\"wearable_messaging\":\"true\",\"compression\":\"true\",\"wm_chunk_size\":\"10000\",\"sync_duration\":\"30\",\"blob_compression\":\"true\"}"),
            StringParameter(0xB1, "{\"common_sync\":\"com.samsung.android.app.shealth.wearable.syncmanager\"}"),
            StringParameter(0xB3, "{\"pedometer_sync\":{\"support_wearable_all_step\":\"true\"},\"goal_support\":{\"pedometer\":\"1\",\"floor\":\"1\",\"water\":\"0\"},\"daily_activity\":{\"support\":\"false\"},\"dashboard_config_sync\":{\"version\":\"1000\",\"is_support\":\"true\"}}"),
            StringParameter(0xAC, "{\"os\":\"android\",\"os_version\":\"16\",\"country_iso\":\"\",\"one_ui_version\":-1}"),
            StringParameter(0xC3, "{\"message_version\":\"5.18\",\"message_support\":\"true\",\"message_compression\":\"true\",\"message_compression_format\":\"gzip\",\"message_size\":\"10000\"}"),
            StringParameter(0xAD, "{\"support\":\"false\",\"target_list\":\"settings.band.manage_exercises\"}")
        };

        using var stream = new MemoryStream();
        stream.WriteByte(0xE0);
        stream.WriteByte((byte)parameters.Count);
        foreach (var parameter in parameters)
            stream.Write(parameter);
        return stream.ToArray();
    }

    private static bool TryReadSequence(byte[] message, out int sequence)
    {
        sequence = 0;
        if (message.Length < 5 || message[2] != SequenceParameter)
            return false;
        sequence = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(3, 2));
        return sequence != 0;
    }

    private static bool TryFindSequence(byte[] message, out int sequence)
    {
        sequence = 0;
        var count = message[1];
        var offset = 2;
        for (var index = 0; index < count && offset < message.Length; index++)
        {
            var id = message[offset++];
            if (id == SequenceParameter)
            {
                if (offset + 2 > message.Length)
                    return false;
                sequence = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(offset, 2));
                return sequence != 0;
            }

            var width = id switch
            {
                0xA1 or 0xE1 => 2,
                0xA2 or 0xD2 or 0xD3 => 4,
                0xD0 or 0xD1 => 1,
                >= 0xC0 => offset < message.Length ? 1 + message[offset] : 0,
                _ => 0
            };
            if (width <= 0 || offset + width > message.Length)
                return false;
            offset += width;
        }
        return false;
    }

    private static bool TryReadParameter(byte[] message, int id, int offset, int width, out int value)
    {
        value = 0;
        if (offset < 0 || offset + width > message.Length || (message[offset - 1] & 0xFF) != id)
            return false;
        value = width switch
        {
            1 => message[offset],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(offset, 2)),
            4 => BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(offset, 4)),
            _ => 0
        };
        return true;
    }

    private static byte[] ByteParameter(int id, int value) => new byte[] { (byte)id, (byte)value };
    private static byte[] ShortParameter(int id, int value) => new byte[]
    {
        (byte)id, (byte)(value & 0xFF), (byte)(value >> 8)
    };
    private static byte[] IntParameter(int id, int value) => new byte[]
    {
        (byte)id,
        (byte)value,
        (byte)(value >> 8),
        (byte)(value >> 16),
        (byte)(value >> 24)
    };
    private static byte[] StringParameter(int id, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > 255)
            throw new ArgumentOutOfRangeException(nameof(value));
        return new[] { (byte)id, (byte)bytes.Length }.Concat(bytes).ToArray();
    }

    private static void WriteByteParameter(Stream stream, int id, int value) =>
        stream.Write(ByteParameter(id, value));
    private static void WriteShortParameter(Stream stream, int id, int value) =>
        stream.Write(ShortParameter(id, value));
    private static void WriteIntParameter(Stream stream, int id, int value) =>
        stream.Write(IntParameter(id, value));
}
