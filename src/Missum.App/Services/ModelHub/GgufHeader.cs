using System.Buffers.Binary;
using System.Text;

namespace Missum.App.Services.ModelHub;

/// <summary>
/// Attention layout of a GGUF model, read from the start of its first file before a download.
/// The same for every quantization of a repository.
/// </summary>
public sealed record GgufShape(
    string Architecture, int BlockCount, int AttentionLayers, int KvHeads, int KeyLength, int ValueLength,
    int ExpertCount, int NextnLayers, long RecurrentStateBytes)
{
    /// <summary>q8_0 KV bytes per token: 32 values and a 2-byte scale in each 34-byte block (as catalog.py).</summary>
    public long KvBytesPerToken =>
        AttentionLayers * ((KeyLength * (long)KvHeads + 31) / 32 * 34 + (ValueLength * (long)KvHeads + 31) / 32 * 34);

    /// <summary>The physical batch the native runtime uses: 2048 for mixture-of-experts models, else llama's 512.</summary>
    public int MicroBatch => ExpertCount > 1 ? 2048 : 512;
}

/// <summary>
/// Reads the metadata section of a GGUF header (version 2 or 3) until the model's attention keys are known.
/// Writers put the architecture keys before the large tokenizer arrays, so the first megabyte is enough;
/// a cut-off or unknown header gives null and the estimate falls back to the parameter count.
/// </summary>
public static class GgufHeader
{
    public const int ProbeBytes = 1 << 20;

    public static GgufShape? TryRead(ReadOnlySpan<byte> data)
    {
        try { return Read(data); }
        catch (Exception exception) when (exception is ArgumentOutOfRangeException or IndexOutOfRangeException or FormatException or OverflowException)
        {
            return null;
        }
    }

    private static GgufShape? Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < 24 || !data[..4].SequenceEqual("GGUF"u8)) return null;
        var version = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (version is < 2 or > 3) return null;
        var count = BinaryPrimitives.ReadInt64LittleEndian(data[16..]);
        var position = 24;
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        string? architecture = null;
        for (long index = 0; index < count && position < data.Length; index++)
        {
            var name = ReadString(data, ref position);
            if (name.StartsWith("tokenizer.", StringComparison.Ordinal)) break;
            var type = BinaryPrimitives.ReadUInt32LittleEndian(data[position..]);
            position += 4;
            var value = ReadValue(data, ref position, type);
            if (name == "general.architecture") architecture = value as string;
            else if (value is not null) values[name] = value;
        }
        if (architecture is null) return null;
        long Number(string suffix) => values.TryGetValue(architecture + "." + suffix, out var value) && value is long number && number > 0 ? number : 0;
        var blocks = (int)Number("block_count");
        var heads = (int)Number("attention.head_count");
        var embedding = Number("embedding_length");
        // Per-layer KV head counts mark recurrent layers with 0; otherwise one value for all layers.
        var perLayer = values.TryGetValue(architecture + ".attention.head_count_kv", out var kv) && kv is long[] array ? array : null;
        var kvHeads = perLayer is { Length: > 0 } ? (int)perLayer.Max() : (int)(Number("attention.head_count_kv") is > 0 and var scalar ? scalar : heads);
        var key = (int)(Number("attention.key_length") is > 0 and var k ? k : heads > 0 && embedding % heads == 0 ? embedding / heads : 0);
        var valueLength = (int)(Number("attention.value_length") is > 0 and var v ? v : key);
        if (blocks <= 0 || kvHeads <= 0 || key <= 0 || valueLength <= 0) return null;
        var nextn = (int)Math.Min(Number("nextn_predict_layers"), blocks - 1);
        var interval = (int)Number("full_attention_interval");
        var attention = perLayer is { Length: > 0 } ? perLayer.Count(heads => heads > 0)
            : interval > 1 ? Math.Max(1, (blocks - nextn + interval - 1) / interval) : blocks;
        // Recurrent (SSM) state per layer, as catalog.recurrent_state_bytes.
        long state = Number("ssm.state_size"), inner = Number("ssm.inner_size");
        var recurrent = state > 0 && inner > 0
            ? (blocks - attention) * (state * inner + Math.Max(0, (Number("ssm.conv_kernel") is > 0 and var kernel ? kernel : 1) - 1)
                * (inner + 2 * (Number("ssm.group_count") is > 0 and var groups ? groups : 1) * state)) * 4 * 2
            : 0;
        return new GgufShape(architecture, blocks, attention, kvHeads, key, valueLength, (int)Number("expert_count"), nextn, recurrent);
    }

    private static string ReadString(ReadOnlySpan<byte> data, ref int position)
    {
        var length = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(data[position..]));
        position += 8;
        var text = Encoding.UTF8.GetString(data.Slice(position, length));
        position += length;
        return text;
    }

    // Integers come back as long (and integer arrays as long[]), strings as string; everything else is skipped.
    private static object? ReadValue(ReadOnlySpan<byte> data, ref int position, uint type)
    {
        switch (type)
        {
            case 0: position += 1; return (long)data[position - 1];
            case 1: position += 1; return (long)(sbyte)data[position - 1];
            case 7: position += 1; return null;
            case 2: position += 2; return (long)BinaryPrimitives.ReadUInt16LittleEndian(data[(position - 2)..]);
            case 3: position += 2; return (long)BinaryPrimitives.ReadInt16LittleEndian(data[(position - 2)..]);
            case 4: position += 4; return (long)BinaryPrimitives.ReadUInt32LittleEndian(data[(position - 4)..]);
            case 5: position += 4; return (long)BinaryPrimitives.ReadInt32LittleEndian(data[(position - 4)..]);
            case 6: position += 4; return null;
            case 8: return ReadString(data, ref position);
            case 10: position += 8; return checked((long)BinaryPrimitives.ReadUInt64LittleEndian(data[(position - 8)..]));
            case 11: position += 8; return BinaryPrimitives.ReadInt64LittleEndian(data[(position - 8)..]);
            case 12: position += 8; return null;
            case 9:
                var element = BinaryPrimitives.ReadUInt32LittleEndian(data[position..]);
                var length = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(data[(position + 4)..]));
                position += 12;
                var integers = element is 0 or 1 or 2 or 3 or 4 or 5 or 10 or 11 ? new long[length] : null;
                for (var item = 0; item < length; item++)
                {
                    var value = ReadValue(data, ref position, element);
                    if (integers is not null) integers[item] = value is long number ? number : 0;
                }
                return integers;
            default: throw new FormatException("Unknown GGUF value type " + type);
        }
    }
}
