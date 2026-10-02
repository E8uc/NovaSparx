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

        sound.Decode(
            true,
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
}
