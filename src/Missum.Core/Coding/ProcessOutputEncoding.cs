using System.Buffers;
using System.Globalization;
using System.Text;

namespace Missum.Core.Coding;

/// <summary>
/// Decodes the output of any program: valid UTF-8 as UTF-8, every other byte with the system code page the program
/// writes (cmd and PowerShell the console's, others the Windows one). Decided character by character, so it works on
/// a running stream and for programs that mix both.
/// </summary>
internal sealed class ProcessOutputEncoding : Encoding
{
    private readonly Encoding _legacy;

    public ProcessOutputEncoding(string programName)
    {
        var console = programName.ToLowerInvariant() is "cmd" or "powershell" or "pwsh";
        var culture = CultureInfo.InstalledUICulture.TextInfo;
        _legacy = OperatingSystem.IsWindows() ? SystemPage(console ? culture.OEMCodePage : culture.ANSICodePage) : Latin1;
    }

    internal ProcessOutputEncoding(int legacyCodePage) => _legacy = SystemPage(legacyCodePage);

    private static Encoding SystemPage(int number)
    {
        try { return CodePagesEncodingProvider.Instance.GetEncoding(number) ?? Latin1; }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException) { return Latin1; }
    }

    public override string EncodingName => "UTF-8 oder " + _legacy.WebName;
    public override int GetByteCount(char[] chars, int index, int count) => UTF8.GetByteCount(chars, index, count);
    public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) =>
        UTF8.GetBytes(chars, charIndex, charCount, bytes, byteIndex);
    public override int GetMaxByteCount(int charCount) => UTF8.GetMaxByteCount(charCount);
    public override int GetMaxCharCount(int byteCount) => byteCount + 4;
    public override int GetCharCount(byte[] bytes, int index, int count) => GetDecoder().GetCharCount(bytes, index, count, flush: true);
    public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) =>
        GetDecoder().GetChars(bytes, byteIndex, byteCount, chars, charIndex, flush: true);
    public override Decoder GetDecoder() => new StreamDecoder(_legacy);

    private sealed class StreamDecoder(Encoding legacy) : Decoder
    {
        // The first bytes of a UTF-8 character whose rest has not arrived yet.
        private byte[] _pending = [];

        public override void Reset() => _pending = [];
        public override int GetCharCount(byte[] bytes, int index, int count) => GetCharCount(bytes, index, count, flush: false);
        public override int GetCharCount(byte[] bytes, int index, int count, bool flush) => Decode(bytes.AsSpan(index, count), flush, out _).Length;
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) =>
            GetChars(bytes, byteIndex, byteCount, chars, charIndex, flush: false);

        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex, bool flush)
        {
            var text = Decode(bytes.AsSpan(byteIndex, byteCount), flush, out var rest);
            text.CopyTo(0, chars, charIndex, text.Length);
            _pending = rest;
            return text.Length;
        }

        private string Decode(ReadOnlySpan<byte> bytes, bool flush, out byte[] rest)
        {
            ReadOnlySpan<byte> input = _pending.Length == 0 ? bytes : [.. _pending, .. bytes];
            var text = new StringBuilder(input.Length);
            Span<char> units = stackalloc char[2];
            rest = [];
            while (!input.IsEmpty)
            {
                var status = Rune.DecodeFromUtf8(input, out var rune, out var used);
                if (status == OperationStatus.Done)
                {
                    text.Append(units[..rune.EncodeToUtf16(units)]);
                    input = input[used..];
                    continue;
                }
                if (status == OperationStatus.NeedMoreData && !flush) { rest = input.ToArray(); break; }
                text.Append(legacy.GetString(input[..1]));
                input = input[1..];
            }
            return text.ToString();
        }
    }
}
