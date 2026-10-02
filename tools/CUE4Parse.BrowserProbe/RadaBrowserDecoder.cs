using System.Buffers.Binary;
using System.Runtime.InteropServices;

internal static unsafe class RadaBrowserDecoder
{
    private const int MaxDecodedPcmBytes =
        24 * 1024 * 1024;

    [DllImport(
        "rada_bridge",
        EntryPoint =
            "novasparx_rada_probe")]
    private static extern int Probe(
        byte* data,
        uint dataLength,
        uint* sampleRate,
        uint* channels,
        ulong* frames,
        uint* pcmBytes);

    [DllImport(
        "rada_bridge",
        EntryPoint =
            "novasparx_rada_decode_pcm16")]
    private static extern int DecodePcm16(
        byte* data,
        uint dataLength,
        short* output,
        uint outputBytes,
        uint* producedBytes);

    public static byte[] DecodeToWav(
        byte[] rada,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(
            rada);

        token.ThrowIfCancellationRequested();

        if (
            rada.Length < 16 ||
            rada.Length >
                12 * 1024 * 1024)
        {
            throw new InvalidDataException(
                "RADA payload is outside the browser audio byte budget.");
        }

        uint sampleRate = 0;
        uint channels = 0;
        ulong frames = 0;
        uint pcmBytes = 0;

        int probeCode;

        fixed (byte* input = rada)
        {
            probeCode =
                Probe(
                    input,
                    checked(
                        (uint)rada.Length),
                    &sampleRate,
                    &channels,
                    &frames,
                    &pcmBytes);
        }

        if (probeCode != 0)
        {
            throw new InvalidDataException(
                $"RADA header probe failed ({probeCode}).");
        }

        if (
            sampleRate is not
                (24000 or
                 32000 or
                 44100 or
                 48000) ||
            channels is < 1 or > 32 ||
            frames == 0 ||
            pcmBytes == 0 ||
            pcmBytes >
                MaxDecodedPcmBytes ||
            (pcmBytes & 1) != 0)
        {
            throw new InvalidDataException(
                $"RADA decoded PCM exceeds the browser budget or has invalid metadata: {channels}ch {sampleRate}Hz {pcmBytes} bytes.");
        }

        token.ThrowIfCancellationRequested();

        var pcm =
            new short[
                checked(
                    (int)(pcmBytes / 2))];

        uint producedBytes = 0;
        int decodeCode;

        fixed (
            byte* input = rada)
        fixed (
            short* output = pcm)
        {
            decodeCode =
                DecodePcm16(
                    input,
                    checked(
                        (uint)rada.Length),
                    output,
                    pcmBytes,
                    &producedBytes);
        }

        token.ThrowIfCancellationRequested();

        if (
            decodeCode != 0 ||
            producedBytes == 0 ||
            producedBytes > pcmBytes ||
            (producedBytes & 1) != 0)
        {
            throw new InvalidDataException(
                $"RADA browser decode failed ({decodeCode}, {producedBytes} bytes).");
        }

        return BuildWav(
            pcm,
            checked(
                (int)producedBytes),
            checked(
                (int)sampleRate),
            checked(
                (int)channels));
    }

    private static byte[] BuildWav(
        short[] pcm,
        int pcmBytes,
        int sampleRate,
        int channels)
    {
        const int headerBytes = 44;

        var wav =
            new byte[
                checked(
                    headerBytes +
                    pcmBytes)];

        var span =
            wav.AsSpan();

        "RIFF"u8.CopyTo(
            span.Slice(0, 4));

        BinaryPrimitives
            .WriteUInt32LittleEndian(
                span.Slice(4, 4),
                checked(
                    (uint)(36 +
                        pcmBytes)));

        "WAVE"u8.CopyTo(
            span.Slice(8, 4));

        "fmt "u8.CopyTo(
            span.Slice(12, 4));

        BinaryPrimitives
            .WriteUInt32LittleEndian(
                span.Slice(16, 4),
                16);

        BinaryPrimitives
            .WriteUInt16LittleEndian(
                span.Slice(20, 2),
                1);

        BinaryPrimitives
            .WriteUInt16LittleEndian(
                span.Slice(22, 2),
                checked(
                    (ushort)channels));

        BinaryPrimitives
            .WriteUInt32LittleEndian(
                span.Slice(24, 4),
                checked(
                    (uint)sampleRate));

        var blockAlign =
            checked(
                (ushort)(
                    channels *
                    sizeof(short)));

        BinaryPrimitives
            .WriteUInt32LittleEndian(
                span.Slice(28, 4),
                checked(
                    (uint)(
                        sampleRate *
                        blockAlign)));

        BinaryPrimitives
            .WriteUInt16LittleEndian(
                span.Slice(32, 2),
                blockAlign);

        BinaryPrimitives
            .WriteUInt16LittleEndian(
                span.Slice(34, 2),
                16);

        "data"u8.CopyTo(
            span.Slice(36, 4));

        BinaryPrimitives
            .WriteUInt32LittleEndian(
                span.Slice(40, 4),
                checked(
                    (uint)pcmBytes));

        MemoryMarshal
            .AsBytes(
                pcm.AsSpan())
            .Slice(
                0,
                pcmBytes)
            .CopyTo(
                span.Slice(
                    headerBytes,
                    pcmBytes));

        return wav;
    }
}
