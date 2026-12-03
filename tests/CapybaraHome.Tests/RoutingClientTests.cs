using System.Net;
using System.Net.Http.Headers;
using CapybaraHome.Application.Homes;

namespace CapybaraHome.Tests;

/// <summary>Covers the calls to OpenRouteService and what the app does with the answers.</summary>
public class RoutingClientTests
{
    private const string OnePlace = """
    { "features": [ { "geometry": { "type": "Point", "coordinates": [-122.33, 47.61] },
                      "properties": { "label": "400 Broad St, Seattle, WA" } } ] }
    """;

    private const string Limited = """{ "error": "Rate Limit Exceeded" }""";

    private const string OneRoute = """
    { "routes": [ { "summary": { "distance": 12400.0, "duration": 1110.0 } } ] }
    """;

    [Fact]
    public async Task An_address_comes_back_as_coordinates_the_right_way_round()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, http) = await ClientAsync(db, OnePlace);

        var placed = await client.PlaceAsync("400 Broad St");

        Assert.Equal(47.61d, placed!.Latitude);
        Assert.Equal(-122.33d, placed.Longitude);
        Assert.Equal("400 Broad St, Seattle, WA", placed.Label);
        Assert.Contains(
            "https://api.heigit.org/pelias/v1/search?text=400%20Broad%20St",
            http.Requests[0].RequestUri!.AbsoluteUri);
        Assert.Equal("a-key", http.Requests[0].Headers.GetValues("Authorization").Single());
    }

    [Theory]
    [InlineData("address", true)]
    [InlineData("venue", true)]
    [InlineData("street", true)]
    [InlineData("locality", false)]
    [InlineData("postalcode", false)]
    public async Task What_the_geocoder_matched_says_whether_a_drive_can_be_measured_from_it(string layer, bool streetLevel)
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, _) = await ClientAsync(db, $$"""
            { "features": [ { "geometry": { "coordinates": [-122.2, 47.7] },
                              "properties": { "label": "Bothell, WA, USA", "layer": "{{layer}}" } } ] }
            """);

        var placed = await client.PlaceAsync("1 Filbert Dr, Bothell");

        Assert.Equal(layer, placed!.Layer);
        Assert.Equal(streetLevel, placed.IsStreetLevel);
    }

    [Fact]
    public async Task A_geocoder_that_does_not_say_what_it_matched_is_taken_at_its_word()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, _) = await ClientAsync(db, OnePlace);

        Assert.True((await client.PlaceAsync("400 Broad St"))!.IsStreetLevel);
    }

    [Fact]
    public async Task An_address_the_geocoder_does_not_know_comes_back_as_nothing()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, _) = await ClientAsync(db, """{ "features": [] }""");

        Assert.Null(await client.PlaceAsync("Nowhere at all"));
    }

    [Fact]
    public async Task A_place_with_no_coordinates_on_it_is_an_error_rather_than_a_silent_zero()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, _) = await ClientAsync(db, """{ "features": [ { "properties": { "label": "Somewhere" } } ] }""");

        var thrown = await Assert.ThrowsAsync<RoutingException>(() => client.PlaceAsync("Somewhere"));
        Assert.Contains("coordinates", thrown.Message);
    }

    [Fact]
    public async Task Looking_up_nothing_is_refused_before_the_call_is_made()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, http) = await ClientAsync(db, OnePlace);

        await Assert.ThrowsAsync<RoutingException>(() => client.PlaceAsync("   "));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_route_comes_back_as_minutes_and_miles()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, http) = await ClientAsync(db, OneRoute);

        var drive = await client.MeasureAsync(47.6d, -122.3d, 47.7d, -122.4d);

        Assert.Equal(18.5d, drive!.Minutes);
        Assert.Equal(7.705d, drive.Miles, 3);
        Assert.Equal(HttpMethod.Post, http.Requests[0].Method);
        Assert.Equal(
            "https://api.heigit.org/openrouteservice/v2/directions/driving-car",
            http.Requests[0].RequestUri!.ToString());

        var body = System.Text.Encoding.UTF8.GetString(http.Bodies[0]);
        Assert.Contains("[-122.3,47.6]", body);
        Assert.Contains("\"extra_info\":[\"tollways\"]", body);
        Assert.Empty(drive.TolledRoads);
    }

    [Fact]
    public async Task A_route_names_the_roads_that_run_over_a_tolled_stretch()
    {
        const string Tolled = """
        {
          "routes": [ {
            "summary": { "distance": 16093.44, "duration": 1200.0 },
            "segments": [
              { "steps": [
                { "name": "1st Avenue", "way_points": [0, 4] },
                { "name": "WA 520", "way_points": [4, 9] },
                { "name": "WA 520", "way_points": [9, 12] }
              ] },
              { "steps": [
                { "name": "-", "way_points": [12, 14] },
                { "name": "", "way_points": [14, 15] },
                { "name": "Bellevue Way", "way_points": [15, 20] },
                { "name": "Unnamed shape" },
                { "way_points": [20, 21] }
              ] }
            ],
            "extras": { "tollways": { "values": [ [0, 4, 0], [4, 15, 1], [15, 20, 0], "bad" ] } }
          } ]
        }
        """;

        await using var db = await TestDatabase.CreateAsync();
        var (client, _) = await ClientAsync(db, Tolled);

        var drive = await client.MeasureAsync(47.6d, -122.3d, 47.7d, -122.4d);

        // The unnamed steps over the tolled stretch name nothing, and a road is named once.
        Assert.Equal(["WA 520"], drive!.TolledRoads);
        Assert.Equal(10d, drive.Miles, 3);
    }

    [Fact]
    public async Task A_route_with_no_steps_names_no_tolled_road_even_when_one_is_tolled()
    {
        const string Stepless = """
        {
          "routes": [ {
            "summary": { "distance": 1000.0, "duration": 60.0 },
            "extras": { "tollways": { "values": [ [0, 4, 1] ] } }
          } ]
        }
        """;

        await using var db = await TestDatabase.CreateAsync();
        var (client, _) = await ClientAsync(db, Stepless);

        Assert.Empty((await client.MeasureAsync(47.6d, -122.3d, 47.7d, -122.4d))!.TolledRoads);
    }

    [Theory]
    [InlineData("""{ "routes": [] }""")]
    [InlineData("""{ "routes": [ { } ] }""")]
    [InlineData("""{ "error": "no route" }""")]
    public async Task A_pair_of_points_with_no_road_between_them_comes_back_as_nothing(string payload)
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, _) = await ClientAsync(db, payload);

        Assert.Null(await client.MeasureAsync(47.6d, -122.3d, 0d, 0d));
    }

    [Fact]
    public async Task A_refusal_from_the_service_is_reported_with_its_status_and_body()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, _) = await ClientAsync(db, """{ "error": "Forbidden" }""", HttpStatusCode.Forbidden);

        var thrown = await Assert.ThrowsAsync<RoutingException>(() => client.MeasureAsync(1d, 2d, 3d, 4d));

        Assert.Contains("403", thrown.Message);
        Assert.Contains("Forbidden", thrown.Message);
    }

    [Fact]
    public async Task A_call_refused_for_coming_too_soon_is_made_again_a_minute_later()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, http) = await ClientAsync(db, Limited, HttpStatusCode.TooManyRequests);
        http.Reply(OneRoute);
        var started = db.Clock.GetUtcNow();

        var drive = await db.WaitOutAsync(client.MeasureAsync(47.6d, -122.3d, 47.7d, -122.4d));

        Assert.Equal(18.5d, drive!.Minutes);
        Assert.Equal(2, http.Requests.Count);
        Assert.Equal(http.Bodies[0], http.Bodies[1]);
        Assert.Equal("a-key", http.Requests[1].Headers.GetValues("Authorization").Single());
        Assert.InRange(db.Clock.GetUtcNow() - started, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(65));
    }

    [Fact]
    public async Task The_wait_the_service_asks_for_is_the_wait_taken()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, http) = await ClientAsync(
            db, Limited, HttpStatusCode.TooManyRequests, new RetryConditionHeaderValue(TimeSpan.FromSeconds(5)));
        http.Reply(OnePlace);
        var started = db.Clock.GetUtcNow();

        var placed = await db.WaitOutAsync(client.PlaceAsync("400 Broad St"));

        Assert.Equal(47.61d, placed!.Latitude);
        Assert.InRange(db.Clock.GetUtcNow() - started, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task A_wait_asked_for_as_a_time_is_waited_until_that_time()
    {
        await using var db = await TestDatabase.CreateAsync();
        var until = db.Clock.GetUtcNow().AddSeconds(30);
        var (client, http) = await ClientAsync(
            db, Limited, HttpStatusCode.TooManyRequests, new RetryConditionHeaderValue(until));
        http.Reply(OneRoute);

        await db.WaitOutAsync(client.MeasureAsync(1d, 2d, 3d, 4d));

        Assert.True(db.Clock.GetUtcNow() >= until);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task A_time_already_past_is_tried_again_straight_away()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, http) = await ClientAsync(
            db, Limited, HttpStatusCode.TooManyRequests, new RetryConditionHeaderValue(db.Clock.GetUtcNow().AddSeconds(-30)));
        http.Reply(OneRoute);

        Assert.NotNull(await client.MeasureAsync(1d, 2d, 3d, 4d));
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task A_wait_too_long_to_hold_a_page_for_is_reported_at_once()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, http) = await ClientAsync(
            db, Limited, HttpStatusCode.TooManyRequests, new RetryConditionHeaderValue(TimeSpan.FromHours(1)));

        var thrown = await Assert.ThrowsAsync<RoutingException>(() => client.MeasureAsync(1d, 2d, 3d, 4d));

        Assert.Contains("429", thrown.Message);
        Assert.Contains("Rate Limit Exceeded", thrown.Message);
        Assert.Single(http.Requests);
    }

    [Fact]
    public async Task A_service_that_keeps_refusing_is_given_up_on_after_three_waits()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, http) = await ClientAsync(db, Limited, HttpStatusCode.TooManyRequests);

        var thrown = await Assert.ThrowsAsync<RoutingException>(
            () => db.WaitOutAsync(client.MeasureAsync(1d, 2d, 3d, 4d)));

        Assert.Contains("429", thrown.Message);
        Assert.Contains("Rate Limit Exceeded", thrown.Message);
        Assert.Equal(4, http.Requests.Count);
    }

    [Fact]
    public async Task An_answer_that_is_not_json_is_reported_rather_than_thrown_raw()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, _) = await ClientAsync(db, "<html>a proxy page</html>");

        var thrown = await Assert.ThrowsAsync<RoutingException>(() => client.MeasureAsync(1d, 2d, 3d, 4d));
        Assert.Contains("not JSON", thrown.Message);
    }

    [Fact]
    public async Task A_long_refusal_is_cut_short_before_it_goes_on_a_page()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (client, _) = await ClientAsync(db, new string('x', 900), HttpStatusCode.BadGateway);

        var thrown = await Assert.ThrowsAsync<RoutingException>(() => client.MeasureAsync(1d, 2d, 3d, 4d));

        Assert.EndsWith("…", thrown.Message);
        Assert.True(thrown.Message.Length < 400);
    }

    [Fact]
    public async Task With_no_service_set_up_nothing_is_called_at_all()
    {
        await using var db = await TestDatabase.CreateAsync();
        var search = new HomeSearchService(db.Context, db.Clock);
        var http = new FakeHttp().Reply(OnePlace);
        var client = new RoutingClient(http.Client(), search, db.Clock);

        await Assert.ThrowsAsync<RoutingException>(() => client.PlaceAsync("400 Broad St"));
        await Assert.ThrowsAsync<RoutingException>(() => client.MeasureAsync(1d, 2d, 3d, 4d));
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_self_hosted_instance_is_called_without_a_key()
    {
        await using var db = await TestDatabase.CreateAsync();
        var search = new HomeSearchService(db.Context, db.Clock);
        await search.SaveSettingsAsync(new HomeSearchSettingsRequest(RoutingBaseUrl: "http://ors.local:8080/ors/"));

        var http = new FakeHttp().Reply(OnePlace);
        var client = new RoutingClient(http.Client(), search, db.Clock);

        await client.PlaceAsync("400 Broad St");

        Assert.StartsWith("http://ors.local:8080/ors/geocode/search", http.Requests[0].RequestUri!.ToString());
        Assert.False(http.Requests[0].Headers.Contains("Authorization"));
    }

    [Fact]
    public async Task An_address_saved_under_the_retired_host_is_called_at_the_one_that_answers()
    {
        await using var db = await TestDatabase.CreateAsync();
        var search = new HomeSearchService(db.Context, db.Clock);

        // Saved straight through the context, the way a database written before the move holds it.
        db.Context.HomeSearchSettings.Add(new CapybaraHome.Domain.Homes.HomeSearchSettings
        {
            RoutingBaseUrl = "https://api.openrouteservice.org",
            RoutingApiKey = "a-key",
        });
        await db.Context.SaveChangesAsync();

        var http = new FakeHttp().Reply(OnePlace).Reply(OneRoute);
        var client = new RoutingClient(http.Client(), search, db.Clock);

        await client.PlaceAsync("400 Broad St");
        await client.MeasureAsync(47.6d, -122.3d, 47.7d, -122.4d);

        Assert.StartsWith("https://api.heigit.org/pelias/v1/search", http.Requests[0].RequestUri!.ToString());
        Assert.Equal(
            "https://api.heigit.org/openrouteservice/v2/directions/driving-car",
            http.Requests[1].RequestUri!.ToString());
    }

    private static async Task<(RoutingClient Client, FakeHttp Http)> ClientAsync(
        TestDatabase db,
        string payload,
        HttpStatusCode status = HttpStatusCode.OK,
        RetryConditionHeaderValue? retryAfter = null)
    {
        var search = new HomeSearchService(db.Context, db.Clock);
        await search.SaveSettingsAsync(new HomeSearchSettingsRequest(
            RoutingBaseUrl: RoutingEndpoints.HostedBaseUrl, RoutingApiKey: "a-key"));

        var http = new FakeHttp().Reply(payload, status, retryAfter);
        return (new RoutingClient(http.Client(), search, db.Clock), http);
    }

}
