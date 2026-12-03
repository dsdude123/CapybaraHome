using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace CapybaraHome.Application.Homes;

/// <summary>A call to the routing service that did not come back with what was asked for.</summary>
/// <param name="message">What to tell whoever pressed the button.</param>
public class RoutingException(string message) : Exception(message);

/// <summary>Where an address is.</summary>
/// <param name="Label">The address as the service resolved it.</param>
/// <param name="Latitude">Its latitude.</param>
/// <param name="Longitude">Its longitude.</param>
/// <param name="Layer">
/// What the geocoder matched: an address, a venue or a street, or something as broad as a town
/// when it could not find the street. Null when the geocoder does not say.
/// </param>
public record GeocodedPlace(string Label, double Latitude, double Longitude, string? Layer = null)
{
    /// <summary>The matches precise enough to measure a drive from.</summary>
    private static readonly string[] StreetLevel = ["address", "venue", "street"];

    /// <summary>
    /// Whether the geocoder found the address itself rather than falling back to the area around
    /// it, whose middle is no place to measure a drive from.
    /// </summary>
    public bool IsStreetLevel => Layer is null || StreetLevel.Contains(Layer, StringComparer.OrdinalIgnoreCase);
}

/// <summary>How long a drive takes and how far it is.</summary>
/// <param name="Minutes">The drive in minutes.</param>
/// <param name="Miles">The drive in miles.</param>
/// <param name="TolledRoads">Names of the roads on the route that are tolled, in route order.</param>
public record MeasuredDrive(double Minutes, double Miles, IReadOnlyList<string> TolledRoads);

/// <summary>
/// Places addresses and measures drives through OpenRouteService. HeiGIT's hosted service and a
/// self-hosted instance speak the same API under different paths, which <see cref="RoutingEndpoints"/>
/// works out from the base address; the address and the key are read from the settings on every
/// call, so no key is held in memory. A call refused for coming too soon after the others is
/// waited out and made again, so a run of calls such as Remeasure all finishes rather than
/// failing part way through.
/// </summary>
public class RoutingClient(HttpClient http, HomeSearchService search, TimeProvider clock)
{
    /// <summary>Metres in a mile, which the service's distances are turned into.</summary>
    private const double MetresPerMile = 1609.344d;

    /// <summary>How many times a call refused for coming too soon is made again before giving up.</summary>
    private const int RateLimitRetries = 3;

    /// <summary>
    /// The wait before a refused call is made again when the service does not say how long. The
    /// hosted service counts its per-minute limit over any sixty seconds, so a full minute is
    /// always enough.
    /// </summary>
    private static readonly TimeSpan RateLimitWait = TimeSpan.FromMinutes(1);

    /// <summary>The longest the service may ask for before the call is given up on rather than waited out.</summary>
    private static readonly TimeSpan LongestRateLimitWait = TimeSpan.FromMinutes(2);

    /// <summary>Turns an address into coordinates, or returns null when the service found nothing.</summary>
    /// <param name="address">The address to look up.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <exception cref="RoutingException">No service is configured, or it did not answer.</exception>
    public async Task<GeocodedPlace?> PlaceAsync(string address, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            throw new RoutingException("There is no address to look up.");
        }

        var (baseUrl, key) = await ConnectionAsync(cancellationToken);

        using var document = await ReadAsync(
            HttpMethod.Get, baseUrl, RoutingEndpoints.Geocode(baseUrl, address), key, null, cancellationToken);

        if (!document.RootElement.TryGetProperty("features", out var features)
            || features.ValueKind != JsonValueKind.Array
            || features.GetArrayLength() == 0)
        {
            return null;
        }

        var feature = features[0];
        if (!feature.TryGetProperty("geometry", out var geometry)
            || !geometry.TryGetProperty("coordinates", out var coordinates)
            || coordinates.ValueKind != JsonValueKind.Array
            || coordinates.GetArrayLength() < 2)
        {
            throw new RoutingException("The geocoder answered without any coordinates.");
        }

        var hasProperties = feature.TryGetProperty("properties", out var properties);
        var label = hasProperties && properties.TryGetProperty("label", out var node) ? node.GetString() : null;
        var layer = hasProperties && properties.TryGetProperty("layer", out var layerNode) ? layerNode.GetString() : null;

        // GeoJSON orders a position longitude first, which is the opposite of how they are written.
        return new GeocodedPlace(label ?? address, coordinates[1].GetDouble(), coordinates[0].GetDouble(), layer);
    }

    /// <summary>Measures the drive between two points, or returns null when the service found no route.</summary>
    /// <param name="fromLatitude">Latitude driven from.</param>
    /// <param name="fromLongitude">Longitude driven from.</param>
    /// <param name="toLatitude">Latitude driven to.</param>
    /// <param name="toLongitude">Longitude driven to.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <exception cref="RoutingException">No service is configured, or it did not answer.</exception>
    public async Task<MeasuredDrive?> MeasureAsync(
        double fromLatitude,
        double fromLongitude,
        double toLatitude,
        double toLongitude,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, key) = await ConnectionAsync(cancellationToken);

        var body = new
        {
            coordinates = new[]
            {
                new[] { fromLongitude, fromLatitude },
                new[] { toLongitude, toLatitude },
            },
            extra_info = new[] { "tollways" },
        };

        using var document = await ReadAsync(
            HttpMethod.Post, baseUrl, RoutingEndpoints.Directions(baseUrl), key, body, cancellationToken);

        if (!document.RootElement.TryGetProperty("routes", out var routes)
            || routes.ValueKind != JsonValueKind.Array
            || routes.GetArrayLength() == 0)
        {
            return null;
        }

        if (!routes[0].TryGetProperty("summary", out var summary)
            || !summary.TryGetProperty("duration", out var duration)
            || !summary.TryGetProperty("distance", out var distance))
        {
            // A pair of points with no road between them comes back as a route with an empty
            // summary rather than as an error.
            return null;
        }

        return new MeasuredDrive(
            duration.GetDouble() / 60d,
            distance.GetDouble() / MetresPerMile,
            TolledRoads(routes[0]));
    }

    /// <summary>
    /// Names the roads of a route that run over a tolled stretch. The service marks the tolled
    /// stretches as ranges of the route's points and names the roads only in the turn-by-turn
    /// steps, which cover ranges of the same points, so a step whose range overlaps a tolled one
    /// is a tolled road.
    /// </summary>
    private static IReadOnlyList<string> TolledRoads(JsonElement route)
    {
        var tolled = new List<(int From, int To)>();

        if (route.TryGetProperty("extras", out var extras)
            && extras.TryGetProperty("tollways", out var tollways)
            && tollways.TryGetProperty("values", out var values)
            && values.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in values.EnumerateArray())
            {
                if (value.ValueKind == JsonValueKind.Array
                    && value.GetArrayLength() == 3
                    && value[2].GetInt32() != 0)
                {
                    tolled.Add((value[0].GetInt32(), value[1].GetInt32()));
                }
            }
        }

        var names = new List<string>();
        if (tolled.Count == 0 || !route.TryGetProperty("segments", out var segments))
        {
            return names;
        }

        foreach (var segment in segments.EnumerateArray())
        {
            if (!segment.TryGetProperty("steps", out var steps))
            {
                continue;
            }

            foreach (var step in steps.EnumerateArray())
            {
                if (!step.TryGetProperty("way_points", out var points)
                    || points.GetArrayLength() != 2
                    || !step.TryGetProperty("name", out var nameNode))
                {
                    continue;
                }

                var name = nameNode.GetString()?.Trim();

                // The service writes "-" for a road it has no name for.
                if (string.IsNullOrEmpty(name) || name == "-" || names.Contains(name))
                {
                    continue;
                }

                var from = points[0].GetInt32();
                var to = points[1].GetInt32();

                if (tolled.Any(range => from < range.To && range.From < to))
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }

    private async Task<(string BaseUrl, string? Key)> ConnectionAsync(CancellationToken cancellationToken)
    {
        var settings = await search.GetSettingsAsync(cancellationToken);

        // Normalized here as well as on the way in, so an address saved before the hosted service
        // moved hosts is called at the one that answers without being re-typed.
        if (RoutingEndpoints.Normalize(settings.RoutingBaseUrl) is not { } baseUrl)
        {
            throw new RoutingException("No routing service is set up yet, so drive times have to be typed in.");
        }

        return (baseUrl, await search.GetRoutingKeyAsync(cancellationToken));
    }

    private async Task<JsonDocument> ReadAsync(
        HttpMethod method,
        string baseUrl,
        string path,
        string? key,
        object? body,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, $"{baseUrl}/{path}");

            // OpenRouteService takes the key as a bare Authorization value rather than as a scheme,
            // and a self-hosted instance takes no key at all.
            if (!string.IsNullOrWhiteSpace(key))
            {
                request.Headers.TryAddWithoutValidation("Authorization", key);
            }

            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                throw new RoutingException($"The routing service at {baseUrl} did not answer: {ex.Message}");
            }

            using (response)
            {
                var payload = await response.Content.ReadAsStringAsync(cancellationToken);

                if (response.StatusCode == HttpStatusCode.TooManyRequests
                    && attempt < RateLimitRetries
                    && WaitAsked(response) is { } wait)
                {
                    await Task.Delay(wait, clock, cancellationToken);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new RoutingException(
                        $"The routing service answered {(int)response.StatusCode}: {Shorten(payload)}");
                }

                try
                {
                    return JsonDocument.Parse(payload);
                }
                catch (JsonException ex)
                {
                    throw new RoutingException($"The routing service answered something that is not JSON: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// How long to wait before making a refused call again: what the service asked for, or a
    /// minute when it did not say. Null when it asked for longer than is worth holding a page for.
    /// </summary>
    private TimeSpan? WaitAsked(HttpResponseMessage response)
    {
        var asked = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - clock.GetUtcNow(),
            _ => RateLimitWait,
        };

        if (asked > LongestRateLimitWait)
        {
            return null;
        }

        return asked < TimeSpan.Zero ? TimeSpan.Zero : asked;
    }

    // The message goes on a page, so a service that answers with a wall of HTML is cut short.
    private static string Shorten(string payload)
    {
        var text = payload.Trim().ReplaceLineEndings(" ");
        return text.Length <= 300 ? text : text[..300] + "…";
    }
}
