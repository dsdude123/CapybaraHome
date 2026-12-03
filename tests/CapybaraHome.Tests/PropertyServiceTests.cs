using CapybaraHome.Application.Homes;
using CapybaraHome.Domain.Homes;
using Microsoft.EntityFrameworkCore;

namespace CapybaraHome.Tests;

/// <summary>Covers the properties being tracked and everything hanging off them.</summary>
public class PropertyServiceTests
{
    [Fact]
    public async Task A_property_is_saved_with_its_utilities_amenities_and_points()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);

        var created = await service.CreateAsync(new CreatePropertyRequest(
            "  Harbor Steps  ",
            Address: " 1221 1st Ave ",
            Rent: 2380m,
            ParkingFee: 0m,
            PetRent: 25m,
            Deposit: 300m,
            Internet: "Fibre included",
            Utilities:
            [
                new PropertyUtilityInput(UtilityKind.Electricity, 70m),
                new PropertyUtilityInput(UtilityKind.Other, 15m, "Valet trash"),
            ],
            Amenities: ["Gym", "  ", "Pool"],
            Points:
            [
                new PropertyPointInput(PropertyPointKind.Pro, "Walk to the water"),
                new PropertyPointInput(PropertyPointKind.Con, "Small kitchen"),
            ]));

        Assert.Equal("Harbor Steps", created.Name);
        Assert.Equal("1221 1st Ave", created.Address);
        Assert.Equal(2, created.Utilities.Count);
        Assert.Equal(85m, created.UtilitiesTotal);
        Assert.Equal("Valet trash", created.Utilities.Single(u => u.Kind == UtilityKind.Other).Label);
        Assert.Equal(["Gym", "Pool"], created.Amenities.Select(a => a.Name));
        Assert.Equal("Walk to the water", created.Pros.Single().Text);
        Assert.Equal("Small kitchen", created.Cons.Single().Text);
        Assert.Equal(2490m, created.MonthlyTotal);
    }

    [Fact]
    public async Task A_blank_name_is_refused_on_the_way_in_and_on_the_way_through()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(new CreatePropertyRequest("   ")));

        var created = await service.CreateAsync(new CreatePropertyRequest("Named"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(created.Id, new UpdatePropertyRequest(Name: " ")));
    }

    [Fact]
    public async Task The_lists_are_replaced_whole_rather_than_added_to()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);

        var created = await service.CreateAsync(new CreatePropertyRequest(
            "Replaced",
            Utilities: [new PropertyUtilityInput(UtilityKind.Gas, 40m)],
            Amenities: ["Gym"],
            Points: [new PropertyPointInput(PropertyPointKind.Pro, "Old")]));

        var updated = await service.UpdateAsync(created.Id, new UpdatePropertyRequest(
            Utilities: [new PropertyUtilityInput(UtilityKind.Water, 20m)],
            Amenities: ["Pool", "Lounge"],
            Points: [new PropertyPointInput(PropertyPointKind.Con, "New")]));

        Assert.Equal(UtilityKind.Water, updated!.Utilities.Single().Kind);
        Assert.Equal(["Pool", "Lounge"], updated.Amenities.Select(a => a.Name));
        Assert.Empty(updated.Pros);
        Assert.Equal("New", updated.Cons.Single().Text);
        Assert.Equal(1, await db.Context.PropertyUtilities.CountAsync());
        Assert.Equal(2, await db.Context.PropertyAmenities.CountAsync());
        Assert.Equal(1, await db.Context.PropertyPoints.CountAsync());
    }

    [Fact]
    public async Task A_money_field_left_out_is_kept_unless_the_whole_set_is_being_posted()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var created = await service.CreateAsync(new CreatePropertyRequest(
            "Money", Rent: 2000m, ParkingFee: 100m, Deposit: 500m));

        var patched = await service.UpdateAsync(created.Id, new UpdatePropertyRequest(Rent: 2100m));
        Assert.Equal(2100m, patched!.Rent);
        Assert.Equal(100m, patched.ParkingFee);

        var posted = await service.UpdateAsync(created.Id, new UpdatePropertyRequest(Rent: 2200m, ClearMoney: true));
        Assert.Equal(2200m, posted!.Rent);
        Assert.Null(posted.ParkingFee);
        Assert.Null(posted.Deposit);
    }

    [Fact]
    public async Task The_square_footage_is_kept_changed_and_cleared_like_the_money()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);

        var created = await service.CreateAsync(new CreatePropertyRequest("Roomy", SquareFeet: 850));
        Assert.Equal(850, created.SquareFeet);

        var renamed = await service.UpdateAsync(created.Id, new UpdatePropertyRequest(Name: "Roomier"));
        Assert.Equal(850, renamed!.SquareFeet);

        var grown = await service.UpdateAsync(created.Id, new UpdatePropertyRequest(SquareFeet: 910));
        Assert.Equal(910, grown!.SquareFeet);

        var cleared = await service.UpdateAsync(created.Id, new UpdatePropertyRequest(ClearMoney: true));
        Assert.Null(cleared!.SquareFeet);

        // Nothing is no size at all, so zero or less is read as not known.
        var nothing = await service.CreateAsync(new CreatePropertyRequest("Nowhere", SquareFeet: 0));
        Assert.Null(nothing.SquareFeet);
    }

    [Fact]
    public async Task Only_one_property_at_a_time_is_the_current_home()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);

        var first = await service.CreateAsync(new CreatePropertyRequest("First", IsCurrent: true));
        var second = await service.CreateAsync(new CreatePropertyRequest("Second", IsCurrent: true));

        Assert.False((await service.GetAsync(first.Id))!.IsCurrent);
        Assert.True((await service.GetAsync(second.Id))!.IsCurrent);
        Assert.Equal(second.Id, (await service.GetCurrentAsync())!.Id);

        await service.UpdateAsync(first.Id, new UpdatePropertyRequest(IsCurrent: true));

        Assert.Equal(first.Id, (await service.GetCurrentAsync())!.Id);
        Assert.False((await service.GetAsync(second.Id))!.IsCurrent);
    }

    [Fact]
    public async Task With_no_current_home_marked_there_is_none_to_read()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        await service.CreateAsync(new CreatePropertyRequest("Candidate"));

        Assert.Null(await service.GetCurrentAsync());
    }

    [Fact]
    public async Task The_listing_puts_the_current_home_first_and_the_rest_by_name()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);

        await service.CreateAsync(new CreatePropertyRequest("Zebra"));
        await service.CreateAsync(new CreatePropertyRequest("Apple"));
        await service.CreateAsync(new CreatePropertyRequest("Now", IsCurrent: true));

        Assert.Equal(["Now", "Apple", "Zebra"], (await service.ListAsync()).Select(p => p.Name));
    }

    [Fact]
    public async Task Deleting_a_property_takes_everything_hanging_off_it()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var search = new HomeSearchService(db.Context, db.Clock);

        var property = await service.CreateAsync(new CreatePropertyRequest(
            "Going", Utilities: [new PropertyUtilityInput(UtilityKind.Gas, 10m)], Amenities: ["Gym"]));

        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Work"));
        var priority = await search.CreatePriorityAsync(new SearchPriorityRequest("Laundry", 5m));

        await service.AddNoteAsync(property.Id, "A note");
        await service.SetDriveTimeAsync(property.Id, destination.Id, 20d, null, DriveTimeSource.Manual);
        await service.MarkPriorityAsync(property.Id, priority.Id, true);

        Assert.True(await service.DeleteAsync(property.Id));
        Assert.False(await service.DeleteAsync(property.Id));

        Assert.Equal(0, await db.Context.PropertyUtilities.CountAsync());
        Assert.Equal(0, await db.Context.PropertyAmenities.CountAsync());
        Assert.Equal(0, await db.Context.PropertyNotes.CountAsync());
        Assert.Equal(0, await db.Context.PropertyDriveTimes.CountAsync());
        Assert.Equal(0, await db.Context.PropertyPriorities.CountAsync());
    }

    [Fact]
    public async Task Notes_are_stamped_kept_newest_first_and_can_be_deleted()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var property = await service.CreateAsync(new CreatePropertyRequest("Noted"));

        var first = await service.AddNoteAsync(property.Id, "  Toured it  ");
        db.Clock.Advance(TimeSpan.FromHours(1));
        var second = await service.AddNoteAsync(property.Id, "Applied");

        Assert.Equal("Toured it", first!.Body);
        Assert.Equal(db.Clock.GetUtcNow(), second!.CreatedAt);
        Assert.Equal(["Applied", "Toured it"], (await service.GetAsync(property.Id))!.Notes.Select(n => n.Body));

        Assert.True(await service.DeleteNoteAsync(first.Id));
        Assert.False(await service.DeleteNoteAsync(first.Id));
        Assert.Single((await service.GetAsync(property.Id))!.Notes);
    }

    [Fact]
    public async Task A_blank_note_is_refused_and_a_note_on_nothing_is_not_written()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);

        await Assert.ThrowsAsync<ArgumentException>(() => service.AddNoteAsync(1, "   "));
        Assert.Null(await service.AddNoteAsync(404, "A note on nothing"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task A_property_can_be_marked_either_way_against_a_priority_or_left_unmarked(bool? meets)
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var search = new HomeSearchService(db.Context, db.Clock);

        var property = await service.CreateAsync(new CreatePropertyRequest("Marked"));
        var priority = await search.CreatePriorityAsync(new SearchPriorityRequest("Laundry", 10m));

        Assert.True(await service.MarkPriorityAsync(property.Id, priority.Id, meets));

        var held = (await service.GetAsync(property.Id))!.Priorities;

        if (meets is null)
        {
            Assert.Empty(held);
        }
        else
        {
            Assert.Equal(meets, held.Single().Meets);
            Assert.Equal(10m, held.Single().Points);
        }
    }

    [Fact]
    public async Task A_marking_is_changed_in_place_and_can_be_taken_back_off()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var search = new HomeSearchService(db.Context, db.Clock);

        var property = await service.CreateAsync(new CreatePropertyRequest("Marked"));
        var priority = await search.CreatePriorityAsync(new SearchPriorityRequest("Laundry", 10m));

        await service.MarkPriorityAsync(property.Id, priority.Id, true);
        await service.MarkPriorityAsync(property.Id, priority.Id, false);
        Assert.False((await service.GetAsync(property.Id))!.Priorities.Single().Meets);

        await service.MarkPriorityAsync(property.Id, priority.Id, null);
        Assert.Empty((await service.GetAsync(property.Id))!.Priorities);

        // Clearing a marking that was never made is not a failure.
        Assert.True(await service.MarkPriorityAsync(property.Id, priority.Id, null));
    }

    [Fact]
    public async Task Marking_against_a_property_or_a_priority_that_is_not_there_does_nothing()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var search = new HomeSearchService(db.Context, db.Clock);

        var property = await service.CreateAsync(new CreatePropertyRequest("Marked"));
        var priority = await search.CreatePriorityAsync(new SearchPriorityRequest("Laundry"));

        Assert.False(await service.MarkPriorityAsync(404, priority.Id, true));
        Assert.False(await service.MarkPriorityAsync(property.Id, 404, true));
    }

    [Fact]
    public async Task A_drive_time_is_replaced_rather_than_repeated_and_can_be_forgotten()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var search = new HomeSearchService(db.Context, db.Clock);

        var property = await service.CreateAsync(new CreatePropertyRequest("Driven"));
        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Work"));

        await service.SetDriveTimeAsync(property.Id, destination.Id, 25d, null, DriveTimeSource.Manual);
        await service.SetDriveTimeAsync(property.Id, destination.Id, 18.5d, 12.4d, DriveTimeSource.Measured);

        var held = (await service.GetAsync(property.Id))!.DriveTimes.Single();
        Assert.Equal(18.5d, held.Minutes);
        Assert.Equal(12.4d, held.Miles);
        Assert.Equal(DriveTimeSource.Measured, held.Source);
        Assert.Equal("Work", held.DestinationName);
        Assert.Equal(db.Clock.GetUtcNow(), held.MeasuredAt);

        Assert.True(await service.ClearDriveTimeAsync(property.Id, destination.Id));
        Assert.False(await service.ClearDriveTimeAsync(property.Id, destination.Id));
        Assert.Empty((await service.GetAsync(property.Id))!.DriveTimes);
    }

    [Fact]
    public async Task A_drive_is_stretched_by_its_destinations_multiplier_however_it_was_set()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var search = new HomeSearchService(db.Context, db.Clock);

        var property = await service.CreateAsync(new CreatePropertyRequest("Driven"));
        var work = await search.CreateDestinationAsync(
            new SearchDestinationRequest("Work", DriveTimeMultiplier: 1.25d));
        var gym = await search.CreateDestinationAsync(new SearchDestinationRequest("Gym"));

        await service.SetDriveTimeAsync(property.Id, work.Id, 20d, 10d, DriveTimeSource.Measured);
        await service.SetDriveTimeAsync(property.Id, gym.Id, 20d, 10d, DriveTimeSource.Measured);

        var drives = (await service.GetAsync(property.Id))!.DriveTimes;
        var commute = drives.Single(d => d.DestinationId == work.Id);

        Assert.Equal(20d, commute.Minutes);
        Assert.Equal(25d, commute.AdjustedMinutes);
        Assert.True(commute.IsAdjusted);

        // A destination with no multiplier of its own leaves the drive where it was.
        var other = drives.Single(d => d.DestinationId == gym.Id);
        Assert.Equal(20d, other.AdjustedMinutes);
        Assert.False(other.IsAdjusted);

        // A time typed in by hand is stretched too, since a routing result of nothing at all is
        // why one gets typed in.
        await service.SetDriveTimeAsync(property.Id, work.Id, 20d, 10d, DriveTimeSource.Manual);
        var typed = (await service.GetAsync(property.Id))!.DriveTimes.Single(d => d.DestinationId == work.Id);
        Assert.Equal(25d, typed.AdjustedMinutes);
        Assert.True(typed.IsAdjusted);
    }

    [Fact]
    public async Task A_drive_keeps_the_toll_roads_marked_against_it_by_hand()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var search = new HomeSearchService(db.Context, db.Clock);

        var property = await service.CreateAsync(new CreatePropertyRequest("Driven"));
        var work = await search.CreateDestinationAsync(new SearchDestinationRequest("Work"));

        // Nothing marked: the route is left in charge.
        await service.SetDriveTimeAsync(property.Id, work.Id, 20d, 10d, DriveTimeSource.Measured, ["WA 520"]);
        Assert.Null((await service.GetAsync(property.Id))!.DriveTimes.Single().TollRoadOverrideIds);

        await service.SetDriveTimeAsync(
            property.Id, work.Id, 20d, 10d, DriveTimeSource.Manual, ["WA 520"], [3, 1, 3]);

        var marked = (await service.GetAsync(property.Id))!.DriveTimes.Single();
        Assert.Equal([1, 3], marked.TollRoadOverrideIds);
        Assert.Equal(["WA 520"], marked.TolledRoads);

        // Marking none is a choice too: it charges nothing, where null would follow the route.
        await service.SetDriveTimeAsync(
            property.Id, work.Id, 20d, 10d, DriveTimeSource.Manual, ["WA 520"], []);

        Assert.Empty((await service.GetAsync(property.Id))!.DriveTimes.Single().TollRoadOverrideIds!);
    }

    [Fact]
    public async Task A_drive_to_or_from_something_that_is_not_there_is_not_recorded()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var search = new HomeSearchService(db.Context, db.Clock);

        var property = await service.CreateAsync(new CreatePropertyRequest("Driven"));
        var destination = await search.CreateDestinationAsync(new SearchDestinationRequest("Work"));

        Assert.False(await service.SetDriveTimeAsync(404, destination.Id, 10d, null, DriveTimeSource.Manual));
        Assert.False(await service.SetDriveTimeAsync(property.Id, 404, 10d, null, DriveTimeSource.Manual));
    }

    [Fact]
    public async Task A_listing_link_is_kept_filled_out_and_refused_when_it_is_not_a_web_address()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);

        var created = await service.CreateAsync(new CreatePropertyRequest(
            "Harbor Steps", ListingUrl: "  https://example.com/listings/42?ref=a  "));

        Assert.Equal("https://example.com/listings/42?ref=a", created.ListingUrl);

        // A plain host is what people copy out of an address bar, so it is read as https.
        var typedPlainly = await service.UpdateAsync(
            created.Id, new UpdatePropertyRequest(ListingUrl: "example.com/listings/42"));
        Assert.Equal("https://example.com/listings/42", typedPlainly!.ListingUrl);

        // Plain http is a web address too, and stays as it was given.
        var insecure = await service.UpdateAsync(
            created.Id, new UpdatePropertyRequest(ListingUrl: "http://example.com/listings/42"));
        Assert.Equal("http://example.com/listings/42", insecure!.ListingUrl);

        var cleared = await service.UpdateAsync(created.Id, new UpdatePropertyRequest(ListingUrl: "  "));
        Assert.Null(cleared!.ListingUrl);

        // A link is something the page hands the browser, so nothing that could run is kept.
        foreach (var refused in new[] { "javascript:alert(1)", "data:text/html,<script>alert(1)</script>", "file:///etc/passwd" })
        {
            await Assert.ThrowsAsync<ArgumentException>(
                () => service.UpdateAsync(created.Id, new UpdatePropertyRequest(ListingUrl: refused)));

            await Assert.ThrowsAsync<ArgumentException>(
                () => service.CreateAsync(new CreatePropertyRequest("Dodgy", ListingUrl: refused)));
        }

        Assert.Null((await service.GetAsync(created.Id))!.ListingUrl);
    }

    [Fact]
    public async Task Coordinates_are_recorded_and_an_address_can_be_cleared()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var property = await service.CreateAsync(new CreatePropertyRequest("Placed", Address: "Somewhere"));

        var placed = await service.UpdateAsync(property.Id, new UpdatePropertyRequest(Latitude: 47.6d, Longitude: -122.3d));
        Assert.Equal(47.6d, placed!.Latitude);
        Assert.Equal(-122.3d, placed.Longitude);

        var cleared = await service.UpdateAsync(property.Id, new UpdatePropertyRequest(Address: "  ", Internet: ""));
        Assert.Null(cleared!.Address);
        Assert.Null(cleared.Internet);
    }

    [Fact]
    public async Task A_new_address_drops_the_pin_and_forgets_the_drives_measured_from_the_old_one()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var search = new HomeSearchService(db.Context, db.Clock);

        var work = await search.CreateDestinationAsync(new SearchDestinationRequest("Work"));
        var shop = await search.CreateDestinationAsync(new SearchDestinationRequest("Shop"));

        var property = await service.CreateAsync(new CreatePropertyRequest("Candidate", Address: "1221 1st Ave"));
        await service.UpdateAsync(property.Id, new UpdatePropertyRequest(Latitude: 47.6d, Longitude: -122.3d));
        await service.SetDriveTimeAsync(property.Id, work.Id, 20d, 8d, DriveTimeSource.Measured);
        await service.SetDriveTimeAsync(property.Id, shop.Id, 35d, null, DriveTimeSource.Manual);

        var same = await service.UpdateAsync(property.Id, new UpdatePropertyRequest(Address: "1221 1st Ave"));
        Assert.Equal(47.6d, same!.Latitude);
        Assert.Equal(2, same.DriveTimes.Count);

        var moved = await service.UpdateAsync(property.Id, new UpdatePropertyRequest(Address: "500 Pine St"));

        Assert.Null(moved!.Latitude);
        Assert.Null(moved.Longitude);

        var held = Assert.Single(moved.DriveTimes);
        Assert.Equal(shop.Id, held.DestinationId);
        Assert.Equal(35d, held.Minutes);
    }

    [Fact]
    public async Task Reading_or_changing_a_property_that_is_not_there_gives_nothing_back()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);

        Assert.Null(await service.GetAsync(404));
        Assert.Null(await service.UpdateAsync(404, new UpdatePropertyRequest(Name: "Nothing")));
    }

    [Fact]
    public async Task A_pro_or_con_is_added_to_the_end_of_its_list_reworded_moved_and_removed()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var property = await service.CreateAsync(new CreatePropertyRequest(
            "Harbor Steps",
            Points:
            [
                new PropertyPointInput(PropertyPointKind.Pro, "Walk to the water"),
                new PropertyPointInput(PropertyPointKind.Con, "Small kitchen"),
            ]));

        var pro = await service.AddPointAsync(property.Id, PropertyPointKind.Pro, "  Quiet street  ");
        Assert.Equal("Quiet street", pro!.Text);
        Assert.Equal(1, pro.SortOrder);

        var reworded = await service.UpdatePointAsync(pro.Id, "Very quiet street", null);
        Assert.Equal(PropertyPointKind.Pro, reworded!.Kind);
        Assert.Equal("Very quiet street", reworded.Text);

        var moved = await service.UpdatePointAsync(pro.Id, null, PropertyPointKind.Con);
        Assert.Equal(PropertyPointKind.Con, moved!.Kind);
        Assert.Equal("Very quiet street", moved.Text);
        Assert.Equal(2, moved.SortOrder);

        var kept = await service.UpdatePointAsync(pro.Id, null, PropertyPointKind.Con);
        Assert.Equal(2, kept!.SortOrder);

        var held = await service.GetAsync(property.Id);
        Assert.Equal(["Small kitchen", "Very quiet street"], held!.Cons.Select(p => p.Text));
        Assert.Equal(["Walk to the water"], held.Pros.Select(p => p.Text));

        Assert.True(await service.DeletePointAsync(pro.Id));
        Assert.False(await service.DeletePointAsync(pro.Id));
        Assert.Equal(["Small kitchen"], (await service.GetAsync(property.Id))!.Cons.Select(p => p.Text));
    }

    [Fact]
    public async Task A_pro_or_con_that_is_blank_too_long_or_about_nothing_is_not_written()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var property = await service.CreateAsync(new CreatePropertyRequest("Harbor Steps"));

        Assert.Null(await service.AddPointAsync(property.Id + 1, PropertyPointKind.Pro, "Quiet"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddPointAsync(property.Id, PropertyPointKind.Pro, "  "));
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddPointAsync(property.Id, PropertyPointKind.Pro, null!));
        await Assert.ThrowsAsync<ArgumentException>(
            () => service.AddPointAsync(property.Id, PropertyPointKind.Con, new string('x', 1001)));

        var first = await service.AddPointAsync(property.Id, PropertyPointKind.Con, "Loud");
        Assert.Equal(0, first!.SortOrder);
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdatePointAsync(first.Id, "", null));
        Assert.Null(await service.UpdatePointAsync(first.Id + 1, "Quiet", null));

        Assert.Equal("Loud", Assert.Single((await service.GetAsync(property.Id))!.Points).Text);
    }

    [Fact]
    public async Task A_utility_of_no_known_kind_or_with_an_overlong_label_is_not_written()
    {
        await using var db = await TestDatabase.CreateAsync();
        var service = new PropertyService(db.Context, db.Clock);
        var property = await service.CreateAsync(new CreatePropertyRequest(
            "Harbor Steps", Utilities: [new PropertyUtilityInput(UtilityKind.Gas, 30m)]));

        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(
            property.Id, new UpdatePropertyRequest(Utilities: [new PropertyUtilityInput((UtilityKind)99, 10m)])));
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(
            property.Id, new UpdatePropertyRequest(Utilities: [new PropertyUtilityInput(UtilityKind.Other, 10m, new string('x', 201))])));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(new CreatePropertyRequest(
            "Pike Place", Utilities: [new PropertyUtilityInput((UtilityKind)(-1), 10m)])));

        var held = await service.GetAsync(property.Id);
        Assert.Equal(UtilityKind.Gas, Assert.Single(held!.Utilities).Kind);

        var longest = await service.UpdateAsync(
            property.Id, new UpdatePropertyRequest(Utilities: [new PropertyUtilityInput(UtilityKind.Other, 10m, new string('x', 200))]));
        Assert.Equal(200, Assert.Single(longest!.Utilities).Label!.Length);
    }
}
