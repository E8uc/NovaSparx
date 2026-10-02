using System.Runtime.InteropServices.JavaScript;
using CUE4Parse.UE4.Assets.Exports.Sound;
using CUE4Parse_Conversion.Sounds;

internal static partial class BrowserAudioOutput
{
    private const int MaxExtractedAudioBytes =
        12 * 1024 * 1024;

    private const int MaxRenderedAudioBytes =
        24 * 1024 * 1024 +
        44;

    [JSImport("render", "audio-view")]
    private static partial void Render(
        string format,
        string encoded,
        string path);

    public static void Emit(
        USoundWave sound,
        string path,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        ExtractSound(
            sound,
            token,
            out var format,
            out var data);

        token.ThrowIfCancellationRequested();

        format =
            String.IsNullOrWhiteSpace(format)
                ? String.Empty
                : format
                    .Trim()
                    .ToUpperInvariant();

        if (
            format.Length is < 2 or > 16 ||
            format.Any(
                character =>
                    !Char.IsAsciiLetterOrDigit(
                        character) &&
                    character is not
                        '_' and
                        '-'))
        {
            throw new InvalidDataException(
                "SoundWave returned an invalid audio format.");
        }

        if (
            data is null ||
            data.Length < 4)
        {
            throw new InvalidDataException(
                "SoundWave contains no decodable audio payload.");
        }

        if (
            data.Length >
            MaxExtractedAudioBytes)
        {
            throw new InvalidDataException(
                $"SoundWave exceeds the browser extracted-audio byte budget: {data.Length} bytes.");
        }

        var sourceFormat =
            format;

        if (
            sourceFormat.Equals(
                "RADA",
                StringComparison.OrdinalIgnoreCase))
        {
            data =
                RadaBrowserDecoder
                    .DecodeToWav(
                        data,
                        token);

            format =
                "WAV";
        }

        token.ThrowIfCancellationRequested();

        if (
            data.Length >
            MaxRenderedAudioBytes)
        {
            throw new InvalidDataException(
                $"Decoded SoundWave exceeds the browser rendered-audio byte budget: {data.Length} bytes.");
        }

        Console.WriteLine(
            $"RUNTIME_AUDIO_BROWSER_OK|{path}|{sourceFormat}->{format}|bytes={data.Length}|streaming={sound.bStreaming}");

        Render(
            format,
            Convert.ToBase64String(
                data),
            path);
    }
    private static void ExtractSound(
        USoundWave sound,
        CancellationToken token,
        out string format,
        out byte[]? data)
    {
        token.ThrowIfCancellationRequested();

        if (
            sound.bStreaming &&
            sound.RunningPlatformData?.Chunks is
                { Length: > 0 } chunks)
        {
            var platform =
                sound.RunningPlatformData;

            if (
                platform.NumChunks <= 0 ||
                platform.NumChunks >
                    chunks.Length)
            {
                throw new InvalidDataException(
                    "SoundWave streaming chunk metadata is inconsistent.");
            }

            long totalBytes = 0;

            for (
                var index = 0;
                index < platform.NumChunks;
                index++)
            {
                token.ThrowIfCancellationRequested();

                var chunk =
                    chunks[index];

                if (
                    chunk.AudioDataSize <= 0)
                {
                    throw new InvalidDataException(
                        $"SoundWave streaming chunk {index} has no audio payload.");
                }

                var payload =
                    chunk.BulkData.Data;

                if (
                    payload is null ||
                    payload.Length <
                        chunk.AudioDataSize)
                {
                    throw new InvalidDataException(
                        $"SoundWave streaming chunk {index} is incomplete: expected {chunk.AudioDataSize} bytes, received {payload?.Length ?? 0}.");
                }

                totalBytes +=
                    chunk.AudioDataSize;

                if (
                    totalBytes >
                    MaxExtractedAudioBytes)
                {
                    throw new InvalidDataException(
                        $"SoundWave exceeds the browser extracted-audio byte budget: {totalBytes} bytes.");
                }
            }

            var input =
                new byte[
                    checked(
                        (int)totalBytes)];

            var offset = 0;

            for (
                var index = 0;
                index < platform.NumChunks;
                index++)
            {
                token.ThrowIfCancellationRequested();

                var chunk =
                    chunks[index];

                Buffer.BlockCopy(
                    chunk.BulkData.Data!,
                    0,
                    input,
                    offset,
                    chunk.AudioDataSize);

                offset +=
                    chunk.AudioDataSize;
            }

            format =
                platform.AudioFormat.Text;

            data =
                SoundDecoder.Decompress(
                    true,
                    ref format,
                    input);

            return;
        }

        if (
            !sound.bStreaming &&
            sound.CompressedFormatData?.Formats is
                { Count: > 0 } formats)
        {
            var candidates =
                formats
                    .Where(
                        item =>
                            item.Value.Data is
                                { Length: >= 4 })
                    .Select(
                        item =>
                        {
                            var candidateFormat =
                                (item.Key.Text ?? String.Empty)
                                    .Split(
                                        '_',
                                        2)[0]
                                    .Trim();

                            return new
                            {
                                Format =
                                    candidateFormat,
                                Data =
                                    item.Value.Data!,
                                Score =
                                    AudioFormatScore(
                                        candidateFormat)
                            };
                        })
                    .OrderBy(
                        item =>
                            item.Score)
                    .ThenBy(
                        item =>
                            item.Format,
                        StringComparer.OrdinalIgnoreCase)
                    .ToList();

            foreach (
                var candidate in
                candidates)
            {
                token.ThrowIfCancellationRequested();

                var candidateFormat =
                    candidate.Format;

                var decoded =
                    SoundDecoder.Decompress(
                        true,
                        ref candidateFormat,
                        candidate.Data);

                if (
                    decoded is null ||
                    decoded.Length < 4)
                {
                    continue;
                }

                format =
                    candidateFormat;

                data =
                    decoded;

                return;
            }
        }

        if (
            !sound.bStreaming &&
            sound.RawData?.Data is
                { Length: >= 4 } raw)
        {
            format =
                "WEM";

            data =
                SoundDecoder.Decompress(
                    true,
                    ref format,
                    raw);

            return;
        }

        format =
            String.Empty;

        data =
            null;
    }

    private static int AudioFormatScore(
        string format)
    {
        return format
            .Trim()
            .ToUpperInvariant()
            switch
            {
                "RADA" => 0,
                "PCM" => 1,
                "ADPCM" => 2,
                "OGG" => 3,
                "OPUS" => 4,
                "WEM" => 5,
                "BINKA" => 6,
                "AT9" => 7,
                _ => 100
            };
    }

}
