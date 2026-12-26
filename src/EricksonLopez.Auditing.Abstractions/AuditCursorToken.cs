// Copyright © Erickson Lopez. MIT License.
using System;
using System.Globalization;
using System.Text;

namespace EricksonLopez.Auditing;

/// <summary>
/// Provides methods for encoding and decoding composite pagination cursor tokens with full UTC tick precision.
/// </summary>
public static class AuditCursorToken
{
    private const string _v2Prefix = "v2";
    private const long _minUnixMs = -62135596800000L;
    private const long _maxUnixMs = 253402300799999L;

    /// <summary>
    /// Creates a base64-encoded continuation token containing the UTC ticks of <paramref name="occurredAt"/> and unique identifier.
    /// </summary>
    /// <param name="occurredAt">The occurrence timestamp of the record.</param>
    /// <param name="id">The unique identifier of the record.</param>
    /// <returns>A base64-encoded continuation token string.</returns>
    public static string Create(DateTimeOffset occurredAt, Guid id)
    {
        var utcTicks = occurredAt.UtcTicks;
        var raw = string.Create(CultureInfo.InvariantCulture, $"{_v2Prefix}:{utcTicks}:{id:N}");
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
    }

    /// <summary>
    /// Attempts to parse a base64-encoded continuation token (v2 tick-precise or legacy v1 millisecond-precise)
    /// into its timestamp and identifier components.
    /// </summary>
    /// <param name="token">The continuation token to parse.</param>
    /// <param name="occurredAt">When this method returns, contains the parsed UTC occurrence timestamp if parsing succeeded; otherwise, the default value.</param>
    /// <param name="id">When this method returns, contains the parsed record identifier if parsing succeeded; otherwise, an empty identifier.</param>
    /// <returns><see langword="true"/> if the token was parsed successfully; otherwise, <see langword="false"/>.</returns>
    public static bool TryParse(string? token, out DateTimeOffset occurredAt, out Guid id)
    {
        occurredAt = default;
        id = Guid.Empty;

        if (string.IsNullOrWhiteSpace(token))
            return false;

        try
        {
            var rawBytes = Convert.FromBase64String(token);
            var rawStr = Encoding.UTF8.GetString(rawBytes);
            var parts = rawStr.Split(':');

            if (parts.Length == 3 && string.Equals(parts[0], _v2Prefix, StringComparison.Ordinal))
            {
                if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var utcTicks))
                    return false;

                if (utcTicks < DateTimeOffset.MinValue.UtcTicks || utcTicks > DateTimeOffset.MaxValue.UtcTicks)
                    return false;

                if (!Guid.TryParse(parts[2], out id))
                    return false;

                occurredAt = new DateTimeOffset(utcTicks, TimeSpan.Zero);
                return true;
            }

            if (parts.Length == 2)
            {
                if (!long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixMs))
                    return false;

                if (unixMs < _minUnixMs || unixMs > _maxUnixMs)
                    return false;

                if (!Guid.TryParse(parts[1], out id))
                    return false;

                occurredAt = DateTimeOffset.FromUnixTimeMilliseconds(unixMs);
                return true;
            }

            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
