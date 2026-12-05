using System.Net;
using CapybaraHome.Application.Homes;
using CapybaraHome.Domain.Homes;

namespace CapybaraHome.Tests;

/// <summary>Covers measuring a property's drives, including what happens when one of them cannot be.</summary>
public class DriveTimeMeasurerTests
{
    private const string OnePlace = """
    { "features": [ { "geometry": { "coordinates": [-122.33, 47.61] }, "properties": { "label": "Somewhere" } } ] }
    """;

    private const string NoPlace = """{ "features": [] }""";

    private const string TownOnly = """
    { "features": [ { "geometry": { "coordinates": [-122.205088, 47.787813] },
                      "properties": { "label": "Bothell, WA, USA", "layer": "locality" } } ] }
    """;

    private const string OneRoute = """
    { "routes": [ { "summary": { "distance": 12400.0, "duration": 1110.0 } } ] }
    """;

    private const string NoTimeRoute = """
    { "routes": [ { "summary": { "distance": 0.0, "duration": 0.0 } } ] }
    """;

    [Fact]
    public async Task A_measurement_places_both_ends_and_records_the_drive()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().Reply(OnePlace).Reply(OnePlace).Reply(OneRoute);
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));

        var outcome = await measurer.MeasureAsync(property.Id);

        Assert.Equal(1, outcome!.Measured);
        Assert.Empty(outcome.Problems);

        var drive = (await properties.GetAsync(property.Id))!.DriveTimes.Single();
        Assert.Equal(18.5d, drive.Minutes);
        Assert.Equal(7.705d, drive.Miles!.Value, 3);
        Assert.Equal(DriveTimeSource.Measured, drive.Source);

        Assert.Equal(47.61d, (await properties.GetAsync(property.Id))!.Latitude);
        Assert.Equal(47.61d, (await search.GetDestinationAsync(destination.Id))!.Latitude);
    }

    [Fact]
    public async Task Somewhere_already_placed_is_not_looked_up_again()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().Reply(OneRoute);
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        await properties.UpdateAsync(property.Id, new UpdatePropertyRequest(Latitude: 47.6d, Longitude: -122.3d));

        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));
        await search.PlaceDestinationAsync(destination.Id, 47.7d, -122.4d);

        var outcome = await measurer.MeasureAsync(property.Id);

        Assert.Equal(1, outcome!.Measured);
        Assert.Single(http.Requests);
        Assert.Contains("directions", http.Requests[0].RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task With_no_destinations_there_is_nothing_to_measure()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().Reply(OneRoute);
        var (measurer, properties, _) = Services(db, http);
        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));

        var outcome = await measurer.MeasureAsync(property.Id);

        Assert.Equal(0, outcome!.Measured);
        Assert.Contains("no destinations", outcome.Problems.Single());
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_property_with_no_address_stops_before_the_destinations_are_touched()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().Reply(OnePlace);
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));

        var outcome = await measurer.MeasureAsync(property.Id);

        Assert.Equal(0, outcome!.Measured);
        Assert.Contains("no address", outcome.Problems.Single());
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task An_address_the_geocoder_does_not_know_is_reported_and_the_rest_carry_on()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().Reply(OnePlace).Reply(NoPlace).Reply(OnePlace).Reply(OneRoute);
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Nowhere", "Not a real place"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));

        var outcome = await measurer.MeasureAsync(property.Id);

        Assert.Equal(1, outcome!.Measured);
        Assert.Contains("did not recognise Nowhere", outcome.Problems.Single());
    }

    [Fact]
    public async Task A_destination_with_no_address_is_reported_without_stopping_the_others()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().Reply(OnePlace).Reply(OnePlace).Reply(OneRoute);
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Unplaced"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));

        var outcome = await measurer.MeasureAsync(property.Id);

        Assert.Equal(1, outcome!.Measured);
        Assert.Contains("Unplaced has no address", outcome.Problems.Single());
    }

    [Fact]
    public async Task A_pair_of_points_with_no_road_between_them_is_reported_as_such()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().Reply(OnePlace).Reply(OnePlace).Reply("""{ "routes": [] }""");
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));

        var outcome = await measurer.MeasureAsync(property.Id);

        Assert.Equal(0, outcome!.Measured);
        Assert.Contains("no road route", outcome.Problems.Single());
    }

    [Fact]
    public async Task A_route_of_no_time_at_all_is_reported_rather_than_saved()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().Reply(OnePlace).Reply(OnePlace).Reply(NoTimeRoute);
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));

        var outcome = await measurer.MeasureAsync(property.Id);

        Assert.Equal(0, outcome!.Measured);
        Assert.Contains("Work: ", outcome.Problems.Single());
        Assert.Contains("no time at all", outcome.Problems.Single());
        Assert.Empty((await properties.GetAsync(property.Id))!.DriveTimes);
    }

    [Fact]
    public async Task A_service_that_refuses_the_route_is_reported_against_that_destination()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp()
            .Reply(OnePlace)
            .Reply(OnePlace)
            .Reply("""{ "error": "upstream down" }""", System.Net.HttpStatusCode.BadGateway);

        var (measurer, properties, search) = Services(db, http);
        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));

        var outcome = await measurer.MeasureAsync(property.Id);

        Assert.Equal(0, outcome!.Measured);
        Assert.Contains("Work: ", outcome.Problems.Single());
        Assert.Contains("502", outcome.Problems.Single());
    }

    [Fact]
    public async Task With_no_routing_service_the_whole_measurement_is_refused()
    {
        await using var db = await TestDatabase.CreateAsync();
        var search = new HomeSearchService(db.Context, db.Clock);
        var properties = new PropertyService(db.Context, db.Clock);
        var routing = new RoutingClient(new FakeHttp().Reply(OnePlace).Client(), search, db.Clock);
        var measurer = new DriveTimeMeasurer(properties, search, routing);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));

        await Assert.ThrowsAsync<RoutingException>(() => measurer.MeasureAsync(property.Id));
    }

    [Fact]
    public async Task Measuring_a_property_that_is_not_there_gives_nothing_back()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (measurer, _, _) = Services(db, new FakeHttp().Reply(OnePlace));

        Assert.Null(await measurer.MeasureAsync(404));
    }

    [Fact]
    public async Task Measuring_again_leaves_the_toll_roads_marked_by_hand_alone()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().Reply(OneRoute);
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        await properties.UpdateAsync(property.Id, new UpdatePropertyRequest(Latitude: 47.6d, Longitude: -122.3d));

        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));
        await search.PlaceDestinationAsync(destination.Id, 47.7d, -122.4d);

        var toll = await search.CreateTollRoadAsync(new TollRoadRequest("520", 4.50m));
        await properties.SetDriveTimeAsync(
            property.Id, destination.Id, 25d, 11d, DriveTimeSource.Manual, null, [toll.Id]);

        Assert.Equal(1, (await measurer.MeasureAsync(property.Id))!.Measured);

        var drive = (await properties.GetAsync(property.Id))!.DriveTimes.Single();
        Assert.Equal(18.5d, drive.Minutes);
        Assert.Equal([toll.Id], drive.TollRoadOverrideIds);
    }

    [Fact]
    public async Task A_sweep_measures_the_drives_from_every_property()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().ReplyTo("search", OnePlace).Reply(OneRoute);
        var (measurer, properties, search) = Services(db, http);

        var first = await properties.CreateAsync(new CreatePropertyRequest("Here", Address: "1221 1st Ave"));
        await properties.UpdateAsync(first.Id, new UpdatePropertyRequest(Latitude: 47.6d, Longitude: -122.3d));

        var second = await properties.CreateAsync(new CreatePropertyRequest("There", Address: "500 Pine St"));
        await properties.UpdateAsync(second.Id, new UpdatePropertyRequest(Latitude: 47.5d, Longitude: -122.2d));

        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));
        await search.PlaceDestinationAsync(destination.Id, 47.7d, -122.4d);

        var sweep = await measurer.MeasureAllAsync();

        Assert.Equal(2, sweep.Measured);
        Assert.Equal(2, sweep.Properties);
        Assert.Empty(sweep.Problems);

        Assert.Equal(18.5d, (await properties.GetAsync(first.Id))!.DriveTimes.Single().Minutes);
        Assert.Equal(18.5d, (await properties.GetAsync(second.Id))!.DriveTimes.Single().Minutes);

        // The sweep places every address again rather than trusting the pins it was given.
        Assert.Equal(47.61d, (await properties.GetAsync(first.Id))!.Latitude);
        Assert.Equal(47.61d, (await search.ListDestinationsAsync()).Single().Latitude);
    }

    [Fact]
    public async Task A_sweep_that_runs_into_the_rate_limit_waits_and_finishes_every_drive()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp()
            .ReplyTo("search", OnePlace)
            .Reply(OneRoute)
            .Reply("""{ "error": "Rate Limit Exceeded" }""", HttpStatusCode.TooManyRequests)
            .Reply(OneRoute);
        var (measurer, properties, search) = Services(db, http);

        var first = await properties.CreateAsync(new CreatePropertyRequest("Here", Address: "1221 1st Ave"));
        await properties.UpdateAsync(first.Id, new UpdatePropertyRequest(Latitude: 47.6d, Longitude: -122.3d));

        var second = await properties.CreateAsync(new CreatePropertyRequest("Meridian Shoreline", Address: "500 Pine St"));
        await properties.UpdateAsync(second.Id, new UpdatePropertyRequest(Latitude: 47.5d, Longitude: -122.2d));

        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));
        await search.PlaceDestinationAsync(destination.Id, 47.7d, -122.4d);

        var sweep = await db.WaitOutAsync(measurer.MeasureAllAsync());

        Assert.Empty(sweep.Problems);
        Assert.Equal(2, sweep.Measured);
        Assert.Equal(3, http.Requests.Count(r => r.RequestUri!.AbsolutePath.Contains("directions")));
        Assert.Equal(18.5d, (await properties.GetAsync(second.Id))!.DriveTimes.Single().Minutes);
    }

    [Fact]
    public async Task A_sweep_names_the_property_it_could_not_measure_and_carries_on()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().ReplyTo("search", OnePlace).Reply(OneRoute);
        var (measurer, properties, search) = Services(db, http);

        await properties.CreateAsync(new CreatePropertyRequest("Nowhere"));

        var placed = await properties.CreateAsync(new CreatePropertyRequest("There", Address: "500 Pine St"));
        await properties.UpdateAsync(placed.Id, new UpdatePropertyRequest(Latitude: 47.5d, Longitude: -122.2d));

        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));
        await search.PlaceDestinationAsync(destination.Id, 47.7d, -122.4d);

        var sweep = await measurer.MeasureAllAsync();

        Assert.Equal(1, sweep.Measured);
        Assert.Equal(1, sweep.Properties);
        Assert.Contains("Nowhere", Assert.Single(sweep.Problems));
    }

    [Fact]
    public async Task A_sweep_with_no_destinations_says_so_once()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (measurer, properties, _) = Services(db, new FakeHttp().Reply(OneRoute));

        await properties.CreateAsync(new CreatePropertyRequest("Here", Address: "1221 1st Ave"));
        await properties.CreateAsync(new CreatePropertyRequest("There", Address: "500 Pine St"));

        var sweep = await measurer.MeasureAllAsync();

        Assert.Equal(0, sweep.Measured);
        Assert.Contains("no destinations", Assert.Single(sweep.Problems));
    }

    [Fact]
    public async Task A_sweep_with_no_properties_says_so()
    {
        await using var db = await TestDatabase.CreateAsync();
        var (measurer, _, search) = Services(db, new FakeHttp().ReplyTo("search", OnePlace).Reply(OneRoute));

        await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));

        var sweep = await measurer.MeasureAllAsync();

        Assert.Equal(0, sweep.Properties);
        Assert.Contains("no properties", Assert.Single(sweep.Problems));
    }

    [Fact]
    public async Task A_sweep_with_no_routing_service_is_refused_outright()
    {
        await using var db = await TestDatabase.CreateAsync();
        var search = new HomeSearchService(db.Context, db.Clock);
        var properties = new PropertyService(db.Context, db.Clock);
        var routing = new RoutingClient(new FakeHttp().Reply(OnePlace).Client(), search, db.Clock);
        var measurer = new DriveTimeMeasurer(properties, search, routing);

        await properties.CreateAsync(new CreatePropertyRequest("Here", Address: "1221 1st Ave"));
        await properties.CreateAsync(new CreatePropertyRequest("There", Address: "500 Pine St"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));

        await Assert.ThrowsAsync<RoutingException>(() => measurer.MeasureAllAsync());
    }

    [Fact]
    public async Task A_sweep_reports_the_addresses_the_geocoder_refused_and_carries_on()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().ReplyTo("search", NoPlace).ReplyTo("directions", OneRoute);
        var (measurer, properties, search) = Services(db, http);

        await properties.CreateAsync(new CreatePropertyRequest("Here", Address: "1221 1st Ave"));
        await properties.CreateAsync(new CreatePropertyRequest("There", Address: "500 Pine St"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));

        var sweep = await measurer.MeasureAllAsync();

        Assert.Equal(0, sweep.Measured);
        Assert.Equal(3, sweep.Problems.Count);
        Assert.Single(sweep.Problems, problem => problem.Contains("Work's address", StringComparison.Ordinal));
        Assert.Contains(sweep.Problems, problem => problem.StartsWith("Here", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_property_the_geocoder_only_matched_to_its_town_keeps_the_times_it_had()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp()
            .ReplyTo("Filbert", TownOnly)
            .ReplyTo("search", OnePlace)
            .Reply(OneRoute);
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Bothell Filbert Dr", Address: "1 Filbert Dr"));
        await properties.UpdateAsync(property.Id, new UpdatePropertyRequest(Latitude: 47.787813d, Longitude: -122.205088d));
        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Parents", "17518 Brook Blvd"));
        await properties.SetDriveTimeAsync(property.Id, destination.Id, 6d, null, DriveTimeSource.Manual);

        var sweep = await measurer.MeasureAllAsync();

        Assert.Equal(0, sweep.Measured);
        var problem = Assert.Single(sweep.Problems);
        Assert.StartsWith("Bothell Filbert Dr: ", problem);
        Assert.Contains("only matched the locality \"Bothell, WA, USA\"", problem);
        Assert.Contains("kept", problem);

        var held = (await properties.GetAsync(property.Id))!;
        Assert.Null(held.Latitude);
        Assert.Equal(6d, held.DriveTimes.Single().Minutes);
        Assert.Equal(DriveTimeSource.Manual, held.DriveTimes.Single().Source);
        Assert.DoesNotContain(http.Requests, r => r.RequestUri!.AbsolutePath.Contains("directions"));
    }

    [Fact]
    public async Task A_destination_the_geocoder_only_matched_to_its_town_is_reported_once_and_its_times_kept()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp()
            .ReplyTo("Brook", TownOnly)
            .ReplyTo("search", OnePlace)
            .Reply(OneRoute);
        var (measurer, properties, search) = Services(db, http);

        var first = await properties.CreateAsync(new CreatePropertyRequest("Here", Address: "1221 1st Ave"));
        await properties.CreateAsync(new CreatePropertyRequest("There", Address: "500 Pine St"));
        var parents = await search.CreateDestinationAsync(new SearchDestinationRequest("Parents", "17518 Brook Blvd"));
        await search.PlaceDestinationAsync(parents.Id, 47.787813d, -122.205088d);
        await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));
        await properties.SetDriveTimeAsync(first.Id, parents.Id, 6d, null, DriveTimeSource.Manual);

        var sweep = await measurer.MeasureAllAsync();

        Assert.Equal(2, sweep.Measured);
        Assert.Contains("Parents's address", Assert.Single(sweep.Problems));
        Assert.Null((await search.ListDestinationsAsync()).Single(d => d.Id == parents.Id).Latitude);
        Assert.Equal(6d, (await properties.GetAsync(first.Id))!.DriveTimes.Single(d => d.DestinationId == parents.Id).Minutes);
    }

    [Fact]
    public async Task Measuring_one_property_does_not_pin_a_destination_matched_only_to_its_town()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp()
            .ReplyTo("Brook", TownOnly)
            .ReplyTo("search", OnePlace)
            .Reply(OneRoute);
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        await search.CreateDestinationAsync(new SearchDestinationRequest("Parents", "17518 Brook Blvd"));

        var outcome = await measurer.MeasureAsync(property.Id);

        Assert.Equal(0, outcome!.Measured);
        Assert.Contains("only matched the locality", outcome.Problems.Single());
        Assert.Null((await search.ListDestinationsAsync()).Single().Latitude);
    }

    [Fact]
    public async Task A_drive_measured_as_no_time_keeps_the_time_it_had()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp().ReplyTo("search", OnePlace).Reply(NoTimeRoute);
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Parents", "17518 Brook Blvd"));
        await properties.SetDriveTimeAsync(property.Id, destination.Id, 6d, null, DriveTimeSource.Manual);

        var sweep = await measurer.MeasureAllAsync();

        var problem = Assert.Single(sweep.Problems);
        Assert.Contains("no time at all", problem);
        Assert.DoesNotContain("same spot", problem);
        Assert.Equal(6d, (await properties.GetAsync(property.Id))!.DriveTimes.Single().Minutes);
    }

    [Fact]
    public async Task A_drive_that_keeps_being_refused_keeps_the_time_it_had()
    {
        await using var db = await TestDatabase.CreateAsync();
        var http = new FakeHttp()
            .ReplyTo("search", OnePlace)
            .Reply("""{ "error": "Rate Limit Exceeded" }""", HttpStatusCode.TooManyRequests);
        var (measurer, properties, search) = Services(db, http);

        var property = await properties.CreateAsync(new CreatePropertyRequest("Meridian Shoreline", Address: "1221 1st Ave"));
        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Work", "400 Broad St"));
        await properties.SetDriveTimeAsync(property.Id, destination.Id, 22.2d, 10d, DriveTimeSource.Measured);

        var sweep = await db.WaitOutAsync(measurer.MeasureAllAsync());

        Assert.Contains("Meridian Shoreline: Work: The routing service answered 429", Assert.Single(sweep.Problems));
        Assert.Equal(22.2d, (await properties.GetAsync(property.Id))!.DriveTimes.Single().Minutes);
    }

    [Fact]
    public async Task Placing_a_property_that_is_not_there_is_refused()
    {
        await using var db = await TestDatabase.CreateAsync();
        var properties = new PropertyService(db.Context, db.Clock);

        Assert.False(await properties.PlaceAsync(999, 1d, 2d));
    }

    private static (DriveTimeMeasurer Measurer, PropertyService Properties, HomeSearchService Search) Services(
        TestDatabase db,
        FakeHttp http)
    {
        var search = new HomeSearchService(db.Context, db.Clock);
        search.SaveSettingsAsync(new HomeSearchSettingsRequest(
            RoutingBaseUrl: "https://api.openrouteservice.org", RoutingApiKey: "a-key")).GetAwaiter().GetResult();

        var properties = new PropertyService(db.Context, db.Clock);
        var routing = new RoutingClient(http.Client(), search, db.Clock);

        return (new DriveTimeMeasurer(properties, search, routing), properties, search);
    }
}
