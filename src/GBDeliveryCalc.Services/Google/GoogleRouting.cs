using System.Globalization;
using System.Text.Json;
using GBDeliveryCalc.Core.Integrations;
using GBDeliveryCalc.Core.Model;

namespace GBDeliveryCalc.Services.Google;

/// <summary>Driving miles and time with the Routes API (computeRoutes). Round trips make a second call for the return leg; multi-stop trips are one call.</summary>
public sealed class GoogleRouting(GoogleApiClient client) : IRoutingProvider
{
    public const string Url = "https://routes.googleapis.com/directions/v2:computeRoutes";
    public const string FieldMask = "routes.distanceMeters,routes.duration";
    public const string MultiStopFieldMask = "routes.legs.distanceMeters,routes.legs.duration";
    public const string ProviderName = "Google Routes API";
    private const decimal MetersPerMile = 1609.344m;

    public ProviderInfo Info { get; } = new(ProviderName, ProviderStatus.Available,
        "Driving miles and time with your Google Maps Platform key.", PermitsRetention: false);

    public async Task<RouteLookupResult> GetRouteAsync(string origin, string destination, TripType tripType, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(destination))
            throw new ProviderUnavailableException("Route lookup: enter both a starting address and a destination.");

        var outbound = await LegAsync(origin, destination, ct).ConfigureAwait(false)
            ?? throw new ProviderUnavailableException("Route lookup: Google found no driving route between these addresses. Check both addresses.");

        RouteLeg? back = null;
        if (tripType == TripType.RoundTrip)
        {
            // A failed return leg is not fatal: the caller doubles the outbound leg and labels it.
            try { back = await LegAsync(destination, origin, ct).ConfigureAwait(false); }
            catch (ProviderUnavailableException) { back = null; }
        }

        return new RouteLookupResult { Outbound = outbound, Return = back, ProviderName = ProviderName, PermitsRetention = false };
    }

    public async Task<MultiStopRouteResult> GetMultiStopRouteAsync(string origin, IReadOnlyList<string> stops, TripType tripType, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stops);
        if (string.IsNullOrWhiteSpace(origin) || stops.Count == 0 || stops.Any(string.IsNullOrWhiteSpace))
            throw new ProviderUnavailableException("Route lookup: enter a starting address and an address for every stop.");
        if (stops.Count > EstimateInput.MaxStops)
            throw new ProviderUnavailableException($"Route lookup: a trip can have at most {EstimateInput.MaxStops} stops.");

        // A round trip ends back at the origin, so every job stop is an intermediate stop.
        var roundTrip = tripType == TripType.RoundTrip;
        var body = new
        {
            origin = new { address = origin.Trim() },
            destination = new { address = (roundTrip ? origin : stops[^1]).Trim() },
            intermediates = stops.Take(roundTrip ? stops.Count : stops.Count - 1).Select(s => new { address = s.Trim() }).ToArray(),
            travelMode = "DRIVE",
            routingPreference = "TRAFFIC_UNAWARE",
        };
        using var doc = await client.PostAsync(Url, MultiStopFieldMask, body, "Route lookup", ct).ConfigureAwait(false);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ProviderUnavailableException("Route lookup: Google sent a response the app could not read.");
        if (!root.TryGetProperty("routes", out var routes) || routes.ValueKind != JsonValueKind.Array || routes.GetArrayLength() == 0)
            throw new ProviderUnavailableException("Route lookup: Google found no driving route through these stops. Check every address.");

        var expected = stops.Count + (roundTrip ? 1 : 0);
        if (routes[0].ValueKind != JsonValueKind.Object || !routes[0].TryGetProperty("legs", out var legsJson) ||
            legsJson.ValueKind != JsonValueKind.Array || legsJson.GetArrayLength() != expected)
            throw new ProviderUnavailableException("Route lookup: Google's route did not cover every stop.");

        var legs = legsJson.EnumerateArray().Select(ReadStopLeg).ToList();
        return new MultiStopRouteResult
        {
            StopLegs = legs.Take(stops.Count).ToList(),
            Return = roundTrip ? legs[^1] : null,
            ProviderName = ProviderName,
            PermitsRetention = false,
        };
    }

    /// <summary>Google leaves distanceMeters out when it is zero (two stops at the same address), so only the duration is required.</summary>
    private static RouteLeg ReadStopLeg(JsonElement leg)
    {
        var seconds = leg.ValueKind == JsonValueKind.Object && leg.TryGetProperty("duration", out var t) && t.ValueKind == JsonValueKind.String
            ? ParseSeconds(t.GetString()) : null;
        if (seconds is null) throw new ProviderUnavailableException("Route lookup: part of Google's route had no duration.");
        var meters = leg.TryGetProperty("distanceMeters", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDecimal() : 0m;
        return new RouteLeg(MetersToMiles(meters), SecondsToMinutes(seconds.Value));
    }

    private async Task<RouteLeg?> LegAsync(string from, string to, CancellationToken ct)
    {
        var body = new
        {
            origin = new { address = from.Trim() },
            destination = new { address = to.Trim() },
            travelMode = "DRIVE",
            routingPreference = "TRAFFIC_UNAWARE",
        };
        using var doc = await client.PostAsync(Url, FieldMask, body, "Route lookup", ct).ConfigureAwait(false);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new ProviderUnavailableException("Route lookup: Google sent a response the app could not read.");
        // Google returns {} when it cannot route between the two places.
        if (!root.TryGetProperty("routes", out var routes) || routes.ValueKind != JsonValueKind.Array || routes.GetArrayLength() == 0)
            return null;

        var route = routes[0];
        var meters = route.ValueKind == JsonValueKind.Object && route.TryGetProperty("distanceMeters", out var d) && d.ValueKind == JsonValueKind.Number
            ? d.GetDecimal() : 0m;
        var seconds = route.ValueKind == JsonValueKind.Object && route.TryGetProperty("duration", out var t) && t.ValueKind == JsonValueKind.String
            ? ParseSeconds(t.GetString()) : null;
        if (meters <= 0 || seconds is null)
            throw new ProviderUnavailableException("Route lookup: Google's route had no distance or duration.");
        return new RouteLeg(MetersToMiles(meters), SecondsToMinutes(seconds.Value));
    }

    /// <summary>Meters to miles, rounded to 0.1 mile.</summary>
    public static decimal MetersToMiles(decimal meters) => Math.Round(meters / MetersPerMile, 1, MidpointRounding.AwayFromZero);

    /// <summary>Seconds to the nearest whole minute.</summary>
    public static int SecondsToMinutes(decimal seconds) => (int)Math.Round(seconds / 60m, 0, MidpointRounding.AwayFromZero);

    /// <summary>Parses Google's duration format, e.g. "8040s" or "8040.5s".</summary>
    public static decimal? ParseSeconds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.EndsWith('s')) return null;
        return decimal.TryParse(value[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var s) && s >= 0 ? s : null;
    }
}
