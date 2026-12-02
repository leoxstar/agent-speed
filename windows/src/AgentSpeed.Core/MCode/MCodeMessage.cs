using System.Globalization;
using System.Text.Json;
using AgentSpeed.Core.Parsing;

namespace AgentSpeed.Core.MCode;

internal enum MCodeRole : byte
{
    Other,
    User,
    Assistant,
}

internal readonly record struct MCodeUsage(
    long Input, long Output, long CacheRead, long CacheWrite, long? RequestDurationMs, long? DecodeDurationMs);

/// <summary>The parts of one <c>local_runtime_message_rows.data_json</c> that METRICS 4.22 reads; never conversation content.</summary>
internal sealed record MCodeMessage(
    MCodeRole Role,
    string? FinishReason,
    bool HasToolCalls,
    string? CanonicalMessageId,
    string? MessageId,
    string? Model,
    string? TelemetryModel,
    MCodeUsage? Usage)
{
    private const double TwoTo63 = 9_223_372_036_854_775_808d;

    public MCodeRole EffectiveRole(string? columnRole)
    {
        if (Trimmed(columnRole) is { } r)
        {
            return r == "user" ? MCodeRole.User : r == "assistant" ? MCodeRole.Assistant : MCodeRole.Other;
        }

        return Role;
    }

    public AgentPhase? Phase(string? columnRole) => EffectiveRole(columnRole) switch
    {
        MCodeRole.User => AgentPhase.Generating,
        MCodeRole.Assistant => FinishReason == "toolUse" || (FinishReason is null && HasToolCalls) ? AgentPhase.Tools : AgentPhase.Idle,
        _ => null,
    };

    public static MCodeMessage? Parse(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, JsonScan.Options);
        var role = MCodeRole.Other;
        string? finishReason = null;
        var hasToolCalls = false;
        string? canonicalId = null;
        string? msgId = null;
        string? model = null;
        string? telemetryModel = null;
        MCodeUsage? usage = null;
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("role"u8))
                {
                    reader.Read();
                    role = ReadRole(ref reader);
                }
                else if (reader.ValueTextEquals("finish_reason"u8))
                {
                    reader.Read();
                    finishReason = Trimmed(JsonScan.ReadToken(ref reader));
                }
                else if (reader.ValueTextEquals("tool_calls"u8))
                {
                    reader.Read();
                    hasToolCalls = NonEmptyArray(ref reader);
                }
                else if (reader.ValueTextEquals("canonical_message_id"u8))
                {
                    reader.Read();
                    canonicalId = Trimmed(JsonScan.ReadToken(ref reader));
                }
                else if (reader.ValueTextEquals("msg_id"u8))
                {
                    reader.Read();
                    msgId = Trimmed(JsonScan.ReadToken(ref reader));
                }
                else if (reader.ValueTextEquals("model"u8))
                {
                    reader.Read();
                    model = Trimmed(JsonScan.ReadToken(ref reader));
                }
                else if (reader.ValueTextEquals("context_usage_telemetry"u8))
                {
                    reader.Read();
                    telemetryModel = ReadTelemetryModel(ref reader);
                }
                else if (reader.ValueTextEquals("usage"u8))
                {
                    reader.Read();
                    usage = ReadUsage(ref reader);
                }
                else
                {
                    reader.Read();
                    JsonScan.SkipValue(ref reader);
                }
            }

            if (reader.Read())
            {
                return null;
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }

        return new MCodeMessage(role, finishReason, hasToolCalls, canonicalId, msgId, model, telemetryModel, usage);
    }

    private static MCodeRole ReadRole(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            JsonScan.SkipValue(ref reader);
            return MCodeRole.Other;
        }

        return reader.ValueTextEquals("assistant"u8) ? MCodeRole.Assistant
            : reader.ValueTextEquals("user"u8) ? MCodeRole.User
            : MCodeRole.Other;
    }

    private static bool NonEmptyArray(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            JsonScan.SkipValue(ref reader);
            return false;
        }

        var any = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            any = true;
            JsonScan.SkipValue(ref reader);
        }

        return any;
    }

    private static string? ReadTelemetryModel(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            JsonScan.SkipValue(ref reader);
            return null;
        }

        string? model = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("model"u8))
            {
                reader.Read();
                model = Trimmed(JsonScan.ReadToken(ref reader));
            }
            else
            {
                reader.Read();
                JsonScan.SkipValue(ref reader);
            }
        }

        return model;
    }

    private static MCodeUsage? ReadUsage(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            JsonScan.SkipValue(ref reader);
            return null;
        }

        long input = 0, output = 0, read = 0, write = 0;
        long? req = null, dec = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("input_tokens"u8))
            {
                reader.Read();
                input = JsonScan.ReadCount(ref reader);
            }
            else if (reader.ValueTextEquals("output_tokens"u8))
            {
                reader.Read();
                output = JsonScan.ReadCount(ref reader);
            }
            else if (reader.ValueTextEquals("cache_read"u8))
            {
                reader.Read();
                read = JsonScan.ReadCount(ref reader);
            }
            else if (reader.ValueTextEquals("cache_write"u8))
            {
                reader.Read();
                write = JsonScan.ReadCount(ref reader);
            }
            else if (reader.ValueTextEquals("request_duration_ms"u8))
            {
                reader.Read();
                req = ReadFiniteMs(ref reader);
            }
            else if (reader.ValueTextEquals("decode_duration_ms"u8))
            {
                reader.Read();
                dec = ReadFiniteMs(ref reader);
            }
            else
            {
                reader.Read();
                JsonScan.SkipValue(ref reader);
            }
        }

        return new MCodeUsage(input, output, read, write, req, dec);
    }

    private static long? ReadFiniteMs(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.Number)
        {
            JsonScan.SkipValue(ref reader);
            return null;
        }

        if (reader.TryGetInt64(out var exact))
        {
            return exact;
        }

        if (!reader.TryGetDouble(out var value) || !double.IsFinite(value))
        {
            return null;
        }

        return value >= TwoTo63 ? long.MaxValue : value <= -TwoTo63 ? long.MinValue : (long)Math.Truncate(value);
    }

    internal static string? Trimmed(string? value) => value?.Trim() is { Length: > 0 } text ? text : null;
}

internal static class MCodeCalls
{
    public static string Key(string session, long rowId, string? columnMsgId, MCodeMessage message)
    {
        if (message.CanonicalMessageId is { } canonical)
        {
            return "mcode:canonical:" + canonical;
        }

        if ((MCodeMessage.Trimmed(columnMsgId) ?? message.MessageId) is { } mid)
        {
            return "mcode:msg:" + mid;
        }

        return "mcode:" + session + ":row:" + rowId.ToString(CultureInfo.InvariantCulture);
    }

    public static ParsedResponse? Response(MCodeMessage message, string session, long rowId, string? columnMsgId,
        string? columnRole, long endMs, string agentId)
    {
        if (message.EffectiveRole(columnRole) != MCodeRole.Assistant || message.Usage is not { } usage)
        {
            return null;
        }

        var input = JsonScan.SaturatingAdd(JsonScan.SaturatingAdd(usage.Input, usage.CacheRead), usage.CacheWrite);
        if (input == 0 && usage.Output == 0)
        {
            return null;
        }

        long? start = null, first = null;
        if (usage.RequestDurationMs is { } req && req > 0)
        {
            start = endMs < long.MinValue + req ? long.MinValue : endMs - req;
            if (usage.DecodeDurationMs is { } dec && dec >= 0 && dec < req)
            {
                first = endMs < long.MinValue + dec ? long.MinValue : endMs - dec;
            }
        }

        var tokens = new TokenCounts(input, usage.CacheRead, usage.CacheWrite, usage.Output);
        return new ParsedResponse(Key(session, rowId, columnMsgId, message), SourceKind.MCode, agentId,
            message.TelemetryModel ?? message.Model, start, endMs, tokens) { FirstMs = first };
    }
}
