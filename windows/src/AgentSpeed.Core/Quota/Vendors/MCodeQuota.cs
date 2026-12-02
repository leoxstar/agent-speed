using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSpeed.Core.Quota.Network;

namespace AgentSpeed.Core.Quota.Vendors;

public enum MCodeRegion
{
    Cn,
    En,
}

public static class MCodeRegions
{
    public static string Key(this MCodeRegion region) => region == MCodeRegion.Cn ? "cn" : "en";
    public static string AgentHost(this MCodeRegion region) => region == MCodeRegion.Cn ? QuotaHosts.MCodeAgentCn : QuotaHosts.MCodeAgentEn;
    public static string OpenPlatformHost(this MCodeRegion region) => region == MCodeRegion.Cn ? QuotaHosts.MCodeOpenCn : QuotaHosts.MCodeOpenEn;
    public static string Language(this MCodeRegion region) => region == MCodeRegion.Cn ? "zh" : "en";
}

/// <summary>MiniMax Code (<c>mcode</c>) Coding Plan quota (QUOTAS 9.11).</summary>
public static class MCodeQuota
{
    public readonly record struct BillingContext(bool? HasTokenPlan, string? OpGroupId);
    public readonly record struct Signature(string Timestamp, string Sig, string Yy);

    private const string SigSalt = "I*7Cf%WZ#S&%1RlZJ&C2";

    public static string Md5Hex(string text)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string EncodeUriComponent(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '!' or '~' or '*' or '\'' or '(' or ')'))
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return sb.ToString();
    }

    public static Signature Sign(string pathAndQuery, string body, long unixMs)
    {
        var ts = (unixMs / 1000).ToString(CultureInfo.InvariantCulture);
        var yyBody = string.IsNullOrEmpty(body) ? "{}" : body;
        var encoded = EncodeUriComponent(pathAndQuery);
        var yy = Md5Hex($"{encoded}_{yyBody}{Md5Hex(unixMs.ToString(CultureInfo.InvariantCulture))}ooui");
        var sig = Md5Hex($"{ts}{SigSalt}{body}");
        return new Signature(ts, sig, yy);
    }

    public static string MatrixPathAndQuery(string path, MCodeRegion region, long unixMs, string? userId = null, int? tzOffsetSeconds = null)
    {
        var uid = string.IsNullOrWhiteSpace(userId) ? "0" : userId.Trim();
        var tz = tzOffsetSeconds ?? (int)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(unixMs)).TotalSeconds;
        var lang = region.Language();
        (string Key, string Value)[] pairs =
        [
            ("device_platform", "mcode"),
            ("biz_id", "3"),
            ("app_id", "3001"),
            ("version_code", "22201"),
            ("unix", unixMs.ToString(CultureInfo.InvariantCulture)),
            ("timezone_offset", tz.ToString(CultureInfo.InvariantCulture)),
            ("sys_language", lang),
            ("lang", lang),
            ("device_id", "0"),
            ("os_name", "win32"),
            ("browser_name", "mcode"),
            ("user_id", uid),
            ("client", "mcode"),
        ];
        return path + "?" + string.Join('&', pairs.Select(p => $"{p.Key}={EncodeUriComponent(p.Value)}"));
    }

    private static bool StatusOk(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (VendorValue.StrictNumber(VendorValue.Get(VendorValue.Object(VendorValue.Get(body, "statusInfo")), "code")) is { } sc && sc != 0)
        {
            return false;
        }

        if (VendorValue.StrictNumber(VendorValue.Get(VendorValue.Object(VendorValue.Get(body, "base_resp")), "status_code")) is { } bc && bc != 0)
        {
            return false;
        }

        return true;
    }

    private static string? Trimmed(JsonElement? element) =>
        VendorValue.String(element)?.Trim() is { Length: > 0 } s ? s : null;

    public static string? UserId(JsonElement body)
    {
        if (!StatusOk(body))
        {
            return null;
        }

        var data = VendorValue.Object(VendorValue.Get(body, "data"));
        JsonElement?[] containers =
        [
            VendorValue.Get(data, "userInfo"),
            VendorValue.Get(data, "user_info"),
            VendorValue.Get(body, "userInfo"),
            VendorValue.Get(body, "user_info"),
        ];
        foreach (var container in containers)
        {
            var obj = VendorValue.Object(container);
            if (obj is null)
            {
                continue;
            }

            if ((Trimmed(VendorValue.Get(obj, "realUserID")) ?? Trimmed(VendorValue.Get(obj, "real_user_id"))) is { } uid)
            {
                return uid;
            }
        }

        return null;
    }

    public static BillingContext? Billing(JsonElement body)
    {
        if (!StatusOk(body))
        {
            return null;
        }

        var wsElem = VendorValue.Get(body, "workspaces") is { ValueKind: JsonValueKind.Array } top
            ? top
            : VendorValue.Get(VendorValue.Object(VendorValue.Get(body, "data")), "workspaces");
        if (wsElem is not { ValueKind: JsonValueKind.Array })
        {
            return null;
        }

        foreach (var ws in VendorValue.Items(wsElem))
        {
            if (ws.ValueKind != JsonValueKind.Object || VendorValue.Number(VendorValue.Get(ws, "workspace_type")) != 0)
            {
                continue;
            }

            bool? hasPlan = VendorValue.Get(ws, "has_token_plan") is { ValueKind: JsonValueKind.True } ? true
                : VendorValue.Get(ws, "has_token_plan") is { ValueKind: JsonValueKind.False } ? false
                : null;
            var groupElem = VendorValue.Get(ws, "op_group_id");
            var opGroup = Trimmed(groupElem)
                ?? (VendorValue.StrictNumber(groupElem) is { } n ? ((long)n).ToString(CultureInfo.InvariantCulture) : null);
            return new BillingContext(hasPlan, opGroup);
        }

        return null;
    }

    public static IReadOnlyList<QuotaWindow>? Windows(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (VendorValue.StrictNumber(VendorValue.Get(VendorValue.Object(VendorValue.Get(body, "base_resp")), "status_code")) is { } bc && bc != 0)
        {
            return null;
        }

        var remains = VendorValue.Items(VendorValue.Get(body, "model_remains")).FirstOrDefault(item => item.ValueKind == JsonValueKind.Object);
        if (remains.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var windows = new List<QuotaWindow>();
        (string Prefix, string ResetKey, QuotaWindowKind Kind)[] specs =
        [
            ("current_interval", "end_time", QuotaWindowKind.FiveHour),
            ("current_weekly", "weekly_end_time", QuotaWindowKind.SevenDay),
        ];
        foreach (var (prefix, resetKey, kind) in specs)
        {
            if (VendorValue.Number(VendorValue.Get(remains, prefix + "_status")) == 3)
            {
                continue;
            }

            var remaining = VendorValue.Number(VendorValue.Get(remains, prefix + "_remaining_percent"));
            if (remaining is null
                && VendorValue.Number(VendorValue.Get(remains, prefix + "_total_count")) is { } total && total > 0
                && VendorValue.Number(VendorValue.Get(remains, prefix + "_usage_count")) is { } avail)
            {
                remaining = avail / total * 100.0;
            }

            if (remaining is null)
            {
                continue;
            }

            var used = 100.0 - Math.Min(100.0, Math.Max(0.0, remaining.Value));
            long? resets = VendorValue.Number(VendorValue.Get(remains, resetKey)) is { } raw && raw > 0
                ? VendorValue.EpochMs(raw)
                : null;
            windows.Add(QuotaWindow.Of(kind, used, resets));
        }

        return windows;
    }
}
