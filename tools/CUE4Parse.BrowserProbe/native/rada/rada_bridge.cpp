#include <stdint.h>
#include <stddef.h>
#include <stdlib.h>
#include <string.h>

#define RADA_WRAP UERA
#include "rada_decode.h"

#if defined(__GNUC__) || defined(__clang__)
#define NOVASPARX_EXPORT extern "C" __attribute__((visibility("default")))
#else
#define NOVASPARX_EXPORT extern "C"
#endif

static int strip_inline_seek(
    const uint8_t* source,
    uint32_t source_size,
    uint32_t audio_offset,
    uint8_t** out_data,
    uint32_t* out_size)
{
    if (!source || !out_data || !out_size || audio_offset > source_size)
        return -1;

    const uint32_t capacity = source_size - audio_offset;
    uint8_t* clean = (uint8_t*)malloc(capacity ? capacity : 1);
    if (!clean)
        return -2;

    bool skipping = false;
    uint32_t write = 0;

    for (uint32_t i = audio_offset; i < source_size; ++i)
    {
        if (
            !skipping &&
            i + 4 < source_size &&
            source[i] == 'S' &&
            source[i + 1] == 'E' &&
            source[i + 2] == 'E' &&
            source[i + 3] == 'K')
        {
            skipping = true;
            i += 1;
            continue;
        }

        if (skipping)
        {
            if (source[i] == RADA_SYNC_BYTE)
            {
                skipping = false;
                clean[write++] = source[i];
            }
            continue;
        }

        clean[write++] = source[i];
    }

    *out_data = clean;
    *out_size = write;
    return 0;
}

NOVASPARX_EXPORT int novasparx_rada_probe(
    const uint8_t* file_data,
    uint32_t file_size,
    uint32_t* out_sample_rate,
    uint32_t* out_channels,
    uint64_t* out_frames,
    uint32_t* out_pcm_bytes)
{
    if (
        !file_data ||
        !out_sample_rate ||
        !out_channels ||
        !out_frames ||
        !out_pcm_bytes ||
        file_size < sizeof(RadAFileHeader))
    {
        return -1;
    }

    const RadAFileHeader* header =
        RadAGetFileHeader(
            file_data,
            file_size);

    if (!header)
        return -2;

    const uint32_t channels =
        header->channels;
    const uint32_t sample_rate =
        RadASampleRateFromEnum(
            header->sample_rate);

    if (
        channels == 0 ||
        channels > RADA_MAX_CHANNELS ||
        sample_rate == 0)
    {
        return -3;
    }

    const uint32_t output_channels =
        channels > 2
            ? 2
            : channels;

    const uint64_t pcm_bytes =
        header->frame_count *
        (uint64_t)output_channels *
        sizeof(int16_t);

    if (
        pcm_bytes == 0 ||
        pcm_bytes > 0xffffffffULL)
    {
        return -4;
    }

    *out_sample_rate = sample_rate;
    *out_channels = output_channels;
    *out_frames = header->frame_count;
    *out_pcm_bytes = (uint32_t)pcm_bytes;

    return 0;
}

NOVASPARX_EXPORT int novasparx_rada_decode_pcm16(
    const uint8_t* file_data,
    uint32_t file_size,
    int16_t* output,
    uint32_t output_bytes,
    uint32_t* out_produced_bytes)
{
    if (out_produced_bytes)
        *out_produced_bytes = 0;

    if (
        !file_data ||
        !output ||
        !out_produced_bytes ||
        file_size < sizeof(RadAFileHeader))
    {
        return -1;
    }

    const RadAFileHeader* header =
        RadAGetFileHeader(
            file_data,
            file_size);

    if (!header)
        return -2;

    const uint32_t channels =
        header->channels;
    const uint32_t sample_rate =
        RadASampleRateFromEnum(
            header->sample_rate);

    if (
        channels == 0 ||
        channels > RADA_MAX_CHANNELS ||
        sample_rate == 0)
    {
        return -3;
    }

    const uint32_t output_channels =
        channels > 2
            ? 2
            : channels;

    const uint64_t required_bytes_64 =
        header->frame_count *
        (uint64_t)output_channels *
        sizeof(int16_t);

    if (
        required_bytes_64 == 0 ||
        required_bytes_64 >
            output_bytes)
    {
        return -4;
    }

    const uint32_t audio_offset =
        RadAGetBytesToOpen(
            header);

    if (
        audio_offset == 0 ||
        audio_offset > file_size)
    {
        return -5;
    }

    uint32_t decoder_memory_bytes = 0;
    if (
        RadAGetMemoryNeededToOpen(
            file_data,
            file_size,
            &decoder_memory_bytes) != 0 ||
        decoder_memory_bytes == 0)
    {
        return -6;
    }

    uint8_t* decoder_memory =
        (uint8_t*)malloc(
            decoder_memory_bytes);

    if (!decoder_memory)
        return -7;

    memset(
        decoder_memory,
        0,
        decoder_memory_bytes);

    RadAContainer* decoder =
        (RadAContainer*)decoder_memory;

    if (
        RadAOpenDecoder(
            file_data,
            file_size,
            decoder,
            decoder_memory_bytes) == 0)
    {
        free(decoder_memory);
        return -8;
    }

    uint8_t* compressed = nullptr;
    uint32_t compressed_bytes = 0;

    if (
        strip_inline_seek(
            file_data,
            file_size,
            audio_offset,
            &compressed,
            &compressed_bytes) != 0 ||
        !compressed ||
        compressed_bytes == 0)
    {
        free(decoder_memory);
        if (compressed)
            free(compressed);
        return -9;
    }

    const size_t deinterleaved_count =
        (size_t)RadADecodeBlock_MaxOutputFrames *
        channels;

    float* deinterleaved =
        (float*)malloc(
            deinterleaved_count *
            sizeof(float));

    if (!deinterleaved)
    {
        free(compressed);
        free(decoder_memory);
        return -10;
    }

    const uint8_t* cursor =
        compressed;
    uint32_t remaining =
        compressed_bytes;
    uint64_t frames_written = 0;
    const uint64_t frame_limit =
        header->frame_count;

    while (
        remaining > 0 &&
        frames_written < frame_limit)
    {
        uint32_t needed = 0;

        const RadAExamineBlockResult examine =
            RadAExamineBlock(
                decoder,
                cursor,
                remaining,
                &needed);

        if (
            examine !=
            RadAExamineBlockResult::Valid)
        {
            break;
        }

        size_t consumed = 0;

        const int16_t decoded =
            RadADecodeBlock(
                decoder,
                cursor,
                remaining,
                deinterleaved,
                RadADecodeBlock_MaxOutputFrames,
                &consumed);

        if (
            decoded ==
            RadADecodeBlock_Error)
        {
            free(deinterleaved);
            free(compressed);
            free(decoder_memory);
            return -11;
        }

        if (
            decoded ==
            RadADecodeBlock_Done)
        {
            break;
        }

        if (
            consumed == 0 ||
            consumed > remaining)
        {
            free(deinterleaved);
            free(compressed);
            free(decoder_memory);
            return -12;
        }

        cursor += consumed;
        remaining -=
            (uint32_t)consumed;

        if (decoded <= 0)
            continue;

        uint32_t frames_to_write =
            (uint32_t)decoded;

        const uint64_t frames_left =
            frame_limit -
            frames_written;

        if (
            frames_to_write >
            frames_left)
        {
            frames_to_write =
                (uint32_t)frames_left;
        }

        for (
            uint32_t frame = 0;
            frame < frames_to_write;
            ++frame)
        {
            if (channels <= 2)
            {
                for (
                    uint32_t channel = 0;
                    channel < channels;
                    ++channel)
                {
                    const float* input =
                        deinterleaved +
                        (size_t)
                            RadADecodeBlock_MaxOutputFrames *
                            channel;

                    float value =
                        input[frame] *
                        32768.0f;

                    if (value > 32767.0f)
                        value = 32767.0f;
                    else if (value < -32768.0f)
                        value = -32768.0f;

                    output[
                        (frames_written + frame) *
                            output_channels +
                        channel] =
                        (int16_t)value;
                }

                continue;
            }

            float left = 0.0f;
            float right = 0.0f;
            uint32_t left_count = 0;
            uint32_t right_count = 0;

            for (
                uint32_t channel = 0;
                channel < channels;
                ++channel)
            {
                const float* input =
                    deinterleaved +
                    (size_t)
                        RadADecodeBlock_MaxOutputFrames *
                        channel;

                if ((channel & 1U) == 0)
                {
                    left += input[frame];
                    left_count++;
                }
                else
                {
                    right += input[frame];
                    right_count++;
                }
            }

            if (left_count)
                left /= (float)left_count;

            if (right_count)
                right /= (float)right_count;
            else
                right = left;

            float values[2] =
            {
                left * 32768.0f,
                right * 32768.0f
            };

            for (
                uint32_t channel = 0;
                channel < 2;
                ++channel)
            {
                float value =
                    values[channel];

                if (value > 32767.0f)
                    value = 32767.0f;
                else if (value < -32768.0f)
                    value = -32768.0f;

                output[
                    (frames_written + frame) *
                        output_channels +
                    channel] =
                    (int16_t)value;
            }
        }

        frames_written +=
            frames_to_write;
    }

    free(deinterleaved);
    free(compressed);
    free(decoder_memory);

    const uint64_t produced_bytes_64 =
        frames_written *
        output_channels *
        sizeof(int16_t);

    if (
        produced_bytes_64 == 0 ||
        produced_bytes_64 >
            output_bytes)
    {
        return -13;
    }

    *out_produced_bytes =
        (uint32_t)produced_bytes_64;

    return 0;
}
