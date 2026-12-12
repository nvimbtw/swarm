using System.Globalization;

namespace Swarm.Server.Digest;

/// <summary>
/// When the daily digest is posted. SWARM_DIGEST_ENABLED (default true), SWARM_DIGEST_TIME (HH:mm, default 18:00)
/// and SWARM_DIGEST_TIMEZONE (IANA id, default Europe/Ljubljana) come from the environment or .env;
/// Swarm:Digest:Enabled, Swarm:Digest:Time and Swarm:Digest:TimeZone in appsettings are the fallback.
/// </summary>
public sealed record DigestOptions(bool Enabled, TimeOnly Time, TimeZoneInfo TimeZone)
{
    public const string DefaultTime = "18:00", DefaultTimeZone = "Europe/Ljubljana";

    public DigestSchedule Schedule => new(Time, TimeZone);

    public static DigestOptions From(IConfiguration configuration)
    {
        string? Read(string env, string key) =>
            configuration[env] is { Length: > 0 } value ? value.Trim() : configuration[key]?.Trim();

        string? enabled = Read("SWARM_DIGEST_ENABLED", "Swarm:Digest:Enabled");
        bool on = enabled is null or "" || enabled.ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => throw new InvalidOperationException("SWARM_DIGEST_ENABLED must be true or false.")
        };

        string time = Read("SWARM_DIGEST_TIME", "Swarm:Digest:Time") is { Length: > 0 } t ? t : DefaultTime;
        if (!TimeOnly.TryParseExact(time, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var at))
            throw new InvalidOperationException("SWARM_DIGEST_TIME must be a 24-hour time such as 18:00.");

        string? zoneId = Read("SWARM_DIGEST_TIMEZONE", "Swarm:Digest:TimeZone");
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId is { Length: > 0 } ? zoneId : DefaultTimeZone); }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // An explicit but unknown zone is a configuration mistake; a host without tz data falls back to UTC.
            if (zoneId is { Length: > 0 })
                throw new InvalidOperationException($"SWARM_DIGEST_TIMEZONE '{zoneId}' is not a known time zone.");
            zone = TimeZoneInfo.Utc;
        }
        return new DigestOptions(on, at, zone);
    }
}

/// <summary>
/// The digest for local date D is posted at D's digest time and covers the 24 hours before it, from the previous
/// day's digest time. Consecutive digests therefore never overlap or leave a gap, whatever time is configured.
/// </summary>
public sealed record DigestSchedule(TimeOnly Time, TimeZoneInfo TimeZone)
{
    public DateOnly LocalDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, TimeZone).DateTime);

    /// <summary>D's digest time as an instant. A time skipped by a daylight-saving change moves one hour later.</summary>
    public DateTimeOffset DueAt(DateOnly date)
    {
        var local = date.ToDateTime(Time, DateTimeKind.Unspecified);
        if (TimeZone.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, TimeZone), TimeSpan.Zero);
    }

    /// <summary>The activity window of D's digest: [previous digest time, D's digest time).</summary>
    public (DateTimeOffset From, DateTimeOffset To) Window(DateOnly date) => (DueAt(date.AddDays(-1)), DueAt(date));

    /// <summary>The most recent day whose digest time has passed at <paramref name="now"/>.</summary>
    public DateOnly LatestDue(DateTimeOffset now)
    {
        var today = LocalDate(now);
        return now >= DueAt(today) ? today : today.AddDays(-1);
    }

    /// <summary>The first digest time strictly after <paramref name="now"/>.</summary>
    public DateTimeOffset NextDue(DateTimeOffset now)
    {
        var today = LocalDate(now);
        for (var date = today.AddDays(-1); ; date = date.AddDays(1))
            if (DueAt(date) > now) return DueAt(date);
    }
}
