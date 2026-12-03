using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CapybaraHome.Application.Homes;
using CapybaraHome.Domain.Homes;
using CapybaraHome.Web;
using CapybaraHome.Web.Mcp;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace CapybaraHome.Tests;

/// <summary>
/// Covers the default utilities: the lines set on the home search settings that every new
/// property starts with, whether it is added from the editor, the connector or the API.
/// </summary>
public class DefaultUtilitiesTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    [Fact]
    public async Task With_no_defaults_set_a_new_property_has_no_utilities()
    {
        await using var db = await TestDatabase.CreateAsync();
        var search = new HomeSearchService(db.Context, db.Clock);
        var properties = new PropertyService(db.Context, db.Clock);

        Assert.Empty(await search.ListDefaultUtilitiesAsync());
        Assert.Empty((await properties.CreateAsync(new CreatePropertyRequest("Bare"))).Utilities);
    }

    [Fact]
    public async Task The_defaults_are_replaced_whole_and_kept_in_the_order_given()
    {
        await using var db = await TestDatabase.CreateAsync();
        var search = new HomeSearchService(db.Context, db.Clock);

        await search.SaveDefaultUtilitiesAsync([new PropertyUtilityInput(UtilityKind.Gas, 30m)]);
        var saved = await search.SaveDefaultUtilitiesAsync(
        [
            new PropertyUtilityInput(UtilityKind.Water, 45m, "  "),
            new PropertyUtilityInput(UtilityKind.Other, 15m, "  Valet trash  "),
            new PropertyUtilityInput(UtilityKind.Electricity, 80.5m),
        ]);

        Assert.Equal([UtilityKind.Water, UtilityKind.Other, UtilityKind.Electricity], saved.Select(u => u.Kind));
        Assert.Null(saved[0].Label);
        Assert.Equal("Valet trash", saved[1].Label);
        Assert.Equal(80.5m, saved[2].MonthlyCost);
        Assert.Equal(saved, await search.ListDefaultUtilitiesAsync());

        Assert.Empty(await search.SaveDefaultUtilitiesAsync([]));
    }

    [Fact]
    public async Task A_new_property_that_leaves_the_utilities_out_gets_a_copy_of_the_defaults()
    {
        await using var db = await TestDatabase.CreateAsync();
        var search = new HomeSearchService(db.Context, db.Clock);
        var properties = new PropertyService(db.Context, db.Clock);

        await search.SaveDefaultUtilitiesAsync(
        [
            new PropertyUtilityInput(UtilityKind.Electricity, 80m),
            new PropertyUtilityInput(UtilityKind.Other, 15m, "Valet trash"),
        ]);

        var defaulted = await properties.CreateAsync(new CreatePropertyRequest("Defaulted", Rent: 2000m));
        Assert.Equal([UtilityKind.Electricity, UtilityKind.Other], defaulted.Utilities.Select(u => u.Kind));
        Assert.Equal("Valet trash", defaulted.Utilities[1].Label);
        Assert.Equal(2095m, defaulted.MonthlyTotal);

        var given = await properties.CreateAsync(new CreatePropertyRequest(
            "Given", Utilities: [new PropertyUtilityInput(UtilityKind.Gas, 20m)]));
        Assert.Equal(UtilityKind.Gas, given.Utilities.Single().Kind);

        var none = await properties.CreateAsync(new CreatePropertyRequest("None", Utilities: []));
        Assert.Empty(none.Utilities);

        await search.SaveDefaultUtilitiesAsync([new PropertyUtilityInput(UtilityKind.Water, 50m)]);
        Assert.Equal(95m, (await properties.GetAsync(defaulted.Id))!.UtilitiesTotal);

        await properties.UpdateAsync(defaulted.Id, new UpdatePropertyRequest(
            Utilities: [new PropertyUtilityInput(UtilityKind.Electricity, 95m)]));
        Assert.Equal(95m, (await properties.GetAsync(defaulted.Id))!.UtilitiesTotal);
        Assert.Equal(50m, (await search.ListDefaultUtilitiesAsync()).Single().MonthlyCost);
    }

    [Fact]
    public async Task A_property_added_through_the_connector_starts_with_the_defaults()
    {
        await using var db = await TestDatabase.CreateAsync();
        var search = new HomeSearchService(db.Context, db.Clock);
        var properties = new PropertyService(db.Context, db.Clock);
        await search.SaveDefaultUtilitiesAsync(
        [
            new PropertyUtilityInput(UtilityKind.Electricity, 80m),
            new PropertyUtilityInput(UtilityKind.Trash, 20m),
        ]);

        var added = await HomeSearchTools.AddPropertyAsync(
            properties,
            new McpAuditLog<HomeSearchTools>(),
            McpAuditLog<HomeSearchTools>.RequestFrom("first"),
            "Maple Court",
            rent: 2400m);

        Assert.Equal([UtilityKind.Electricity, UtilityKind.Trash], added.Utilities.Select(u => u.Kind));
        Assert.Equal(100m, added.UtilitiesTotal);
    }

    [Fact]
    public async Task A_property_posted_to_the_api_without_utilities_starts_with_the_defaults()
    {
        await using var app = await AppFactory.CreateAsync();
        await SaveDefaultsAsync(app, [new PropertyUtilityInput(UtilityKind.Internet, 60m)]);
        var client = app.CreateClient();

        var defaulted = await client.PostAsJsonAsync("/api/properties", new CreatePropertyRequest("Defaulted"), Json);
        Assert.Equal(60m, (await defaulted.Content.ReadFromJsonAsync<PropertyView>(Json))!.UtilitiesTotal);

        var none = await client.PostAsJsonAsync("/api/properties", new CreatePropertyRequest("None", Utilities: []), Json);
        Assert.Empty((await none.Content.ReadFromJsonAsync<PropertyView>(Json))!.Utilities);
    }

    [Fact]
    public async Task The_settings_page_says_there_are_none_until_one_is_added()
    {
        await using var app = await AppFactory.CreateAsync();
        var page = await Client(app).GetStringAsync("/homes/settings");

        Assert.Contains("Default utilities", page);
        Assert.Contains("No utilities yet.", page);
    }

    [Fact]
    public async Task A_line_is_added_kept_while_more_are_added_and_removed_then_saved()
    {
        await using var app = await AppFactory.CreateAsync();
        var client = Client(app);

        var grown = await PostAsync(client, [new("action", PropertyRows.AddAction("utility"))]);
        Assert.Equal(1, Inputs(await grown.Content.ReadAsStringAsync(), PropertyRows.UtilityCostField));
        Assert.Empty(await DefaultsAsync(app));

        var again = await PostAsync(client,
        [
            .. Line(UtilityKind.Electricity, "80"),
            .. Line(UtilityKind.Water, "45"),
            new("action", PropertyRows.AddAction("utility")),
        ]);
        var html = await again.Content.ReadAsStringAsync();
        Assert.Equal(3, Inputs(html, PropertyRows.UtilityCostField));
        Assert.Contains("value=\"80\"", html);
        Assert.Contains("value=\"45\"", html);

        var cut = await PostAsync(client,
        [
            .. Line(UtilityKind.Electricity, "80"),
            .. Line(UtilityKind.Water, "45"),
            new("action", PropertyRows.RemoveAction("utility", 0)),
        ]);
        html = await cut.Content.ReadAsStringAsync();
        Assert.Equal(1, Inputs(html, PropertyRows.UtilityCostField));
        Assert.DoesNotContain("value=\"80\"", html);
        Assert.Empty(await DefaultsAsync(app));

        var outOfRange = await PostAsync(client,
        [
            .. Line(UtilityKind.Water, "45"),
            new("action", PropertyRows.RemoveAction("utility", 5)),
        ]);
        Assert.Equal(1, Inputs(await outOfRange.Content.ReadAsStringAsync(), PropertyRows.UtilityCostField));

        var saved = await PostAsync(client,
        [
            .. Line(UtilityKind.Water, "45"),
            .. Line(UtilityKind.Electricity, string.Empty),
            new("action", "save"),
        ]);
        html = await saved.Content.ReadAsStringAsync();
        Assert.Contains("Saved the default utilities.", html);
        Assert.Equal(1, Inputs(html, PropertyRows.UtilityCostField));

        var held = Assert.Single(await DefaultsAsync(app));
        Assert.Equal(UtilityKind.Water, held.Kind);
        Assert.Equal(45m, held.MonthlyCost);
    }

    [Fact]
    public async Task Removing_every_line_and_saving_clears_the_defaults()
    {
        await using var app = await AppFactory.CreateAsync();
        await SaveDefaultsAsync(app, [new PropertyUtilityInput(UtilityKind.Gas, 30m)]);
        var client = Client(app);

        Assert.Contains("value=\"30\"", await client.GetStringAsync("/homes/settings"));

        var saved = await PostAsync(client, [new("action", "save")]);

        Assert.Contains("No utilities yet.", await saved.Content.ReadAsStringAsync());
        Assert.Empty(await DefaultsAsync(app));
    }

    [Theory]
    [MemberData(nameof(UtilityKinds))]
    public async Task Every_kind_of_utility_can_be_a_default_and_reaches_a_new_property(UtilityKind kind)
    {
        await using var app = await AppFactory.CreateAsync();
        var client = Client(app);
        var label = kind == UtilityKind.Other ? "Valet trash" : string.Empty;

        await PostAsync(client,
        [
            new(PropertyRows.UtilityKindField, kind.ToString()),
            new(PropertyRows.UtilityLabelField, label),
            new(PropertyRows.UtilityCostField, "42"),
            new("action", "save"),
        ]);

        var settings = await client.GetStringAsync("/homes/settings");
        Assert.Contains($"<option value=\"{kind}\" selected", settings);

        var editor = await client.GetStringAsync("/homes/new");
        Assert.Contains($"<option value=\"{kind}\" selected", editor);
        Assert.Contains("value=\"42\"", editor);
        if (kind == UtilityKind.Other)
        {
            Assert.Contains("value=\"Valet trash\"", editor);
        }
    }

    [Fact]
    public async Task The_new_property_editor_starts_with_the_defaults_and_saves_what_is_left_of_them()
    {
        await using var app = await AppFactory.CreateAsync();
        await SaveDefaultsAsync(app,
        [
            new PropertyUtilityInput(UtilityKind.Electricity, 80m),
            new PropertyUtilityInput(UtilityKind.Water, 45m),
        ]);
        var client = Client(app);

        var editor = await client.GetStringAsync("/homes/new");
        Assert.Equal(2, Inputs(editor, PropertyRows.UtilityCostField));
        Assert.Contains("value=\"80\"", editor);
        Assert.Contains("value=\"45\"", editor);

        await PostManyAsync(client, "/homes/new", "property-editor",
        [
            new("name", "Changed"),
            .. Line(UtilityKind.Electricity, "95"),
            new("action", "save"),
        ]);

        await PostManyAsync(client, "/homes/new", "property-editor", [new("name", "Cleared"), new("action", "save")]);

        var properties = await PropertiesAsync(app);
        var changed = properties.Single(p => p.Name == "Changed");
        Assert.Equal(95m, changed.Utilities.Single().MonthlyCost);
        Assert.Empty(properties.Single(p => p.Name == "Cleared").Utilities);
        Assert.Equal(2, (await DefaultsAsync(app)).Count);
    }

    [Fact]
    public async Task Editing_a_property_shows_its_own_utilities_rather_than_the_defaults()
    {
        await using var app = await AppFactory.CreateAsync();
        int id;
        using (var scope = app.Services.CreateScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<PropertyService>()
                .CreateAsync(new CreatePropertyRequest("Older"));
            id = created.Id;
        }

        await SaveDefaultsAsync(app, [new PropertyUtilityInput(UtilityKind.Electricity, 80m)]);

        var editor = await Client(app).GetStringAsync($"/homes/{id}/edit");
        Assert.Contains("No utilities yet.", editor);
        Assert.DoesNotContain("value=\"80\"", editor);
    }

    /// <summary>Every utility kind the picker offers, so a kind added later cannot ship untested.</summary>
    public static TheoryData<UtilityKind> UtilityKinds()
    {
        var data = new TheoryData<UtilityKind>();
        foreach (var kind in UtilityKindNames.All)
        {
            data.Add(kind);
        }

        return data;
    }

    private static IEnumerable<KeyValuePair<string, string>> Line(UtilityKind kind, string cost) =>
    [
        new(PropertyRows.UtilityKindField, kind.ToString()),
        new(PropertyRows.UtilityLabelField, string.Empty),
        new(PropertyRows.UtilityCostField, cost),
    ];

    private static async Task SaveDefaultsAsync(AppFactory app, IReadOnlyList<PropertyUtilityInput> lines)
    {
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<HomeSearchService>().SaveDefaultUtilitiesAsync(lines);
    }

    private static async Task<IReadOnlyList<PropertyUtilityView>> DefaultsAsync(AppFactory app)
    {
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HomeSearchService>().ListDefaultUtilitiesAsync();
    }

    private static async Task<IReadOnlyList<PropertyView>> PropertiesAsync(AppFactory app)
    {
        using var scope = app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PropertyService>().ListAsync();
    }

    private static HttpClient Client(AppFactory app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = true });

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, List<KeyValuePair<string, string>> fields) =>
        PostManyAsync(client, "/homes/settings", "default-utilities", fields);

    private static async Task<HttpResponseMessage> PostManyAsync(
        HttpClient client,
        string path,
        string handler,
        List<KeyValuePair<string, string>> fields)
    {
        fields.Add(new("_handler", handler));
        fields.Add(new("__RequestVerificationToken", FormPost.Hidden(await client.GetStringAsync(path), "__RequestVerificationToken")));

        return await client.PostAsync(path, new FormUrlEncodedContent(fields));
    }

    private static int Inputs(string html, string name) => Regex.Matches(html, $"name=\"{name}\"").Count;
}
