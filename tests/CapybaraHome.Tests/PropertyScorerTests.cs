using CapybaraHome.Application.Homes;
using CapybaraHome.Domain.Homes;

namespace CapybaraHome.Tests;

/// <summary>Covers the maths that turns a property into a score.</summary>
public class PropertyScorerTests
{
    private static readonly HomeSearchSettingsView Weights = new(
        MonthlyFeePointsPerDollar: 0.05m,
        DepositPointsPerDollar: 0.01m,
        DriveTimePointsPerMinute: 1.5m,
        AmenityPoints: 3m,
        ProPoints: 2m,
        ConPoints: 4m,
        SizePointsPerSquareFoot: 0.1m,
        RoutingBaseUrl: null,
        HasRoutingApiKey: false);

    [Fact]
    public void A_cheaper_month_earns_points_and_a_dearer_one_loses_them()
    {
        var current = Property(1, "Now", rent: 2000m, utilities: 100m);
        var cheaper = Property(2, "Cheaper", rent: 1800m, utilities: 100m);
        var dearer = Property(3, "Dearer", rent: 2300m, utilities: 100m);

        Assert.Equal(10m, PropertyScorer.Score(cheaper, current, [], Weights).MonthlyFees);
        Assert.Equal(-15m, PropertyScorer.Score(dearer, current, [], Weights).MonthlyFees);
    }

    [Fact]
    public void The_month_counts_rent_parking_pet_rent_and_the_utilities()
    {
        var property = Property(1, "All of it", rent: 1000m, parking: 100m, petRent: 50m, utilities: 75m);

        Assert.Equal(1225m, property.MonthlyTotal);
        Assert.Equal(75m, property.UtilitiesTotal);
    }

    [Fact]
    public void A_deposit_only_scores_when_both_are_known()
    {
        var current = Property(1, "Now", deposit: 1000m);
        var known = Property(2, "Known", deposit: 400m);
        var unknown = Property(3, "Unknown");

        Assert.Equal(6m, PropertyScorer.Score(known, current, [], Weights).Deposit);

        var missing = PropertyScorer.Score(unknown, current, [], Weights);
        Assert.Equal(0m, missing.Deposit);
        Assert.Null(missing.DepositDifference);
    }

    [Fact]
    public void A_bigger_place_earns_points_and_a_smaller_one_loses_them()
    {
        var current = Property(1, "Now", squareFeet: 700);
        var bigger = Property(2, "Bigger", squareFeet: 850);
        var smaller = Property(3, "Smaller", squareFeet: 600);

        var gained = PropertyScorer.Score(bigger, current, [], Weights);
        Assert.Equal(150, gained.SizeDifference);
        Assert.Equal(15m, gained.Size);

        var lost = PropertyScorer.Score(smaller, current, [], Weights);
        Assert.Equal(-100, lost.SizeDifference);
        Assert.Equal(-10m, lost.Size);
    }

    [Theory]
    [InlineData(true, true, 15)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(false, false, 0)]
    public void Size_only_scores_when_both_are_known(bool mine, bool theirs, decimal expected)
    {
        var current = Property(1, "Now", squareFeet: theirs ? 700 : null);
        var candidate = Property(2, "There", squareFeet: mine ? 850 : null);

        var score = PropertyScorer.Score(candidate, current, [], Weights);

        Assert.Equal(expected, score.Size);
        Assert.Equal(mine && theirs ? 150 : null, score.SizeDifference);
    }

    [Fact]
    public void Rent_a_square_foot_needs_both_the_rent_and_the_size()
    {
        Assert.Equal(2.8m, Property(1, "Both", rent: 2380m, squareFeet: 850).RentPerSquareFoot);
        Assert.Null(Property(2, "No size", rent: 2380m).RentPerSquareFoot);
        Assert.Null(Property(3, "No rent", squareFeet: 850).RentPerSquareFoot);
    }

    [Fact]
    public void A_shorter_drive_earns_points_in_proportion_to_the_destination_weight()
    {
        var destinations = new List<SearchDestinationView>
        {
            new(1, "Work", null, 3m, 0, 0m, null, null, 0),
            new(2, "Gym", null, 1m, 0, 0m, null, null, 1),
        };

        var current = Property(1, "Now", drives: [(1, 30d), (2, 10d)]);
        var candidate = Property(2, "There", drives: [(1, 20d), (2, 16d)]);

        var score = PropertyScorer.Score(candidate, current, destinations, Weights);

        // Ten minutes saved on a weight of three, six minutes lost on a weight of one.
        Assert.Equal(45m, score.DriveTimeLines.Single(l => l.DestinationId == 1).Points);
        Assert.Equal(-9m, score.DriveTimeLines.Single(l => l.DestinationId == 2).Points);
        Assert.Equal(36m, score.DriveTimes);
    }

    [Theory]
    [InlineData(true, true, 15)]
    [InlineData(true, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(false, false, 0)]
    public void A_drive_only_scores_when_both_ends_are_known(bool mine, bool theirs, decimal expected)
    {
        var destinations = new List<SearchDestinationView> { new(1, "Work", null, 1m, 0, 0m, null, null, 0) };

        var current = Property(1, "Now", drives: theirs ? [(1, 30d)] : []);
        var candidate = Property(2, "There", drives: mine ? [(1, 20d)] : []);

        var score = PropertyScorer.Score(candidate, current, destinations, Weights);

        Assert.Equal(expected, score.DriveTimes);
        Assert.Equal(mine ? 20d : null, score.DriveTimeLines.Single().Minutes);
        Assert.Equal(theirs ? 30d : null, score.DriveTimeLines.Single().CurrentMinutes);
    }

    [Fact]
    public void Amenities_pros_and_cons_score_on_their_own_without_a_current_home()
    {
        var property = Property(
            1,
            "Alone",
            amenities: ["Gym", "Pool"],
            pros: ["Quiet"],
            cons: ["Dark", "No parking"]);

        var score = PropertyScorer.Score(property, null, [], Weights);

        Assert.Equal(6m, score.Amenities);
        Assert.Equal(2m, score.Pros);
        Assert.Equal(-8m, score.Cons);
        Assert.Null(score.MonthlyDifference);
        Assert.Equal(0m, score.Total);
    }

    [Fact]
    public void Only_the_priorities_marked_as_met_are_counted()
    {
        var property = Property(1, "Marked", priorities: [(1, 10m, true), (2, 20m, false), (3, 5m, null)]);

        Assert.Equal(10m, PropertyScorer.Score(property, null, [], Weights).Priorities);
    }

    [Fact]
    public void A_penalty_is_taken_off_only_for_a_priority_marked_as_not_met()
    {
        var property = Property(1, "Marked") with
        {
            Priorities =
            [
                new PropertyPriorityView(1, "Met", 10m, true, 4m),
                new PropertyPriorityView(2, "Not met", 20m, false, 7m),
                new PropertyPriorityView(3, "Not met, no penalty", 20m, false),
                new PropertyPriorityView(4, "Unmarked", 5m, null, 9m),
            ],
        };

        var score = PropertyScorer.Score(property, null, [], Weights);

        Assert.Equal(3m, score.Priorities);
        Assert.Equal(3m, score.Total);
    }

    [Fact]
    public void The_current_home_is_not_compared_with_itself()
    {
        var destinations = new List<SearchDestinationView> { new(1, "Work", null, 1m, 0, 0m, null, null, 0) };
        var current = Property(1, "Now", rent: 2000m, deposit: 500m, squareFeet: 700, drives: [(1, 30d)], amenities: ["Deck"]);

        var score = PropertyScorer.Score(current, current, destinations, Weights);

        Assert.Equal(0m, score.MonthlyFees);
        Assert.Equal(0m, score.Deposit);
        Assert.Equal(0m, score.Size);
        Assert.Null(score.SizeDifference);
        Assert.Equal(0m, score.DriveTimes);
        Assert.Null(score.MonthlyDifference);
        Assert.Equal(3m, score.Amenities);
    }

    [Fact]
    public void Every_weight_at_zero_scores_nothing()
    {
        var none = new HomeSearchSettingsView(0m, 0m, 0m, 0m, 0m, 0m, 0m, null, false);
        var current = Property(1, "Now", rent: 3000m);
        var candidate = Property(2, "Cheap", rent: 900m, amenities: ["Gym"], pros: ["Nice"], cons: ["Far"]);

        Assert.Equal(0m, PropertyScorer.Score(candidate, current, [], none).Total);
        Assert.False(none.AnyWeightSet);
        Assert.True((none with { SizePointsPerSquareFoot = 1m }).AnyWeightSet);
        Assert.True(Weights.AnyWeightSet);
    }

    [Fact]
    public void The_total_is_every_component_added_up()
    {
        var destinations = new List<SearchDestinationView> { new(1, "Work", null, 1m, 0, 0m, null, null, 0) };
        var current = Property(1, "Now", rent: 2000m, deposit: 1000m, squareFeet: 700, drives: [(1, 30d)]);
        var candidate = Property(
            2, "There", rent: 1900m, deposit: 800m, squareFeet: 720, drives: [(1, 25d)],
            amenities: ["Gym"], pros: ["Quiet"], cons: ["Dark"], priorities: [(1, 10m, true)]);

        var score = PropertyScorer.Score(candidate, current, destinations, Weights);

        Assert.Equal(5m, score.MonthlyFees);
        Assert.Equal(2m, score.Deposit);
        Assert.Equal(2m, score.Size);
        Assert.Equal(7.5m, score.DriveTimes);
        Assert.Equal(5m + 2m + 2m + 7.5m + 3m + 2m - 4m + 10m, score.Total);
    }

    [Fact]
    public void A_drive_is_scored_on_the_minutes_it_is_reckoned_to_take_not_the_ones_measured()
    {
        var destinations = new List<SearchDestinationView> { new(1, "Work", null, 1m, 0, 0m, null, null, 0, 1.25d) };

        var current = Stretched(Property(1, "Now", drives: [(1, 30d)]), 1, 30d, 37.5d);
        var candidate = Stretched(Property(2, "Candidate", drives: [(1, 20d)]), 1, 20d, 25d);

        // 37.5 against 25 is 12.5 minutes saved, not the 10 the measurements alone would show.
        var score = PropertyScorer.Score(candidate, current, destinations, Weights);

        Assert.Equal(18.75m, score.DriveTimes);
        Assert.Equal(25d, score.DriveTimeLines.Single().Minutes);
        Assert.Equal(37.5d, score.DriveTimeLines.Single().CurrentMinutes);
    }

    [Fact]
    public void A_cheaper_month_of_driving_earns_points_at_the_monthly_fee_weight()
    {
        var destinations = new List<SearchDestinationView>
        {
            new(1, "Work", null, 1m, 5, 0m, null, null, 0),
        };

        var cars = new List<VehicleView> { new(1, "Civic", 30d, 4.50m, 0) };

        // Ten miles each way against thirty: 100 miles a week against 300, so 200 miles saved,
        // which is 6.67 gallons at $4.50, or $30 a week and $130 a month.
        var current = Driven(Property(1, "Now"), 1, 30d);
        var candidate = Driven(Property(2, "There"), 1, 10d);

        var score = PropertyScorer.Score(candidate, current, destinations, Weights, cars, []);

        Assert.Equal(130m, score.DrivingDifference!.Value, 0);
        Assert.Equal(6.5m, score.Driving, 1);
        Assert.Equal(6.5m, score.Total, 1);

        // The dearer way round loses the same points.
        var dearer = PropertyScorer.Score(current with { Id = 3 }, candidate, destinations, Weights, cars, []);
        Assert.Equal(-6.5m, dearer.Driving, 1);
    }

    [Fact]
    public void The_tolls_less_the_carpool_credit_score_where_no_car_is_costed()
    {
        var destinations = new List<SearchDestinationView>
        {
            new(1, "Work", null, 1m, 5, 3m, null, null, 0),
        };

        var tolls = new List<TollRoadView> { new(1, "520", 4m, 0) };

        // The current home crosses the toll both ways on five days, $40 a week, less $15 of
        // carpool credit; the candidate crosses none and keeps the same credit.
        var current = Driven(Property(1, "Now"), 1, 10d, ["WA 520"]);
        var candidate = Driven(Property(2, "There"), 1, 10d);

        var score = PropertyScorer.Score(candidate, current, destinations, Weights, [], tolls);

        Assert.Equal(173.33m, score.DrivingDifference!.Value, 2);
        Assert.Equal(8.67m, score.Driving, 2);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void The_driving_difference_needs_every_distance_on_both_sides(bool mine, bool theirs, bool scored)
    {
        var destinations = new List<SearchDestinationView>
        {
            new(1, "Work", null, 1m, 5, 0m, null, null, 0),
        };

        var cars = new List<VehicleView> { new(1, "Civic", 30d, 4.50m, 0) };

        var current = theirs ? Driven(Property(1, "Now"), 1, 30d) : Property(1, "Now", drives: [(1, 40d)]);
        var candidate = mine ? Driven(Property(2, "There"), 1, 10d) : Property(2, "There", drives: [(1, 20d)]);

        var score = PropertyScorer.Score(candidate, current, destinations, Weights, cars, []);

        Assert.Equal(scored, score.DrivingDifference is not null);
        if (!scored)
        {
            Assert.Equal(0m, score.Driving);
        }
    }

    [Fact]
    public void There_is_no_driving_difference_without_a_current_home()
    {
        var destinations = new List<SearchDestinationView>
        {
            new(1, "Work", null, 1m, 5, 0m, null, null, 0),
        };

        var score = PropertyScorer.Score(
            Driven(Property(2, "There"), 1, 10d), null, destinations, Weights,
            [new VehicleView(1, "Civic", 30d, 4.50m, 0)], []);

        Assert.Null(score.DrivingDifference);
        Assert.Equal(0m, score.Driving);
    }

    [Fact]
    public void The_savings_add_the_driving_to_the_fees_over_12_and_24_months()
    {
        var destinations = new List<SearchDestinationView>
        {
            new(1, "Work", null, 1m, 5, 0m, null, null, 0),
        };

        var cars = new List<VehicleView> { new(1, "Civic", 30d, 4.50m, 0) };

        // $100 a month cheaper in rent and $130 a month cheaper to drive from.
        var current = Driven(Property(1, "Now", rent: 2000m), 1, 30d);
        var candidate = Driven(Property(2, "There", rent: 1900m), 1, 10d);

        var score = PropertyScorer.Score(candidate, current, destinations, Weights, cars, []);

        Assert.Equal(230m, score.MonthlySavings!.Value, 0);
        Assert.Equal(2760m, score.SavingsOver12Months!.Value, 0);
        Assert.Equal(5520m, score.SavingsOver24Months!.Value, 0);
        Assert.False(score.SavingsLeaveOutDriving);
    }

    [Fact]
    public void A_dearer_property_saves_a_negative_amount()
    {
        var current = Property(1, "Now", rent: 2000m);
        var dearer = Property(2, "Dearer", rent: 2250m);

        var score = PropertyScorer.Score(dearer, current, [], Weights);

        Assert.Equal(-250m, score.MonthlySavings);
        Assert.Equal(-3000m, score.SavingsOver12Months);
        Assert.Equal(-6000m, score.SavingsOver24Months);
    }

    [Fact]
    public void The_savings_count_the_fees_alone_when_a_distance_is_missing()
    {
        var destinations = new List<SearchDestinationView>
        {
            new(1, "Work", null, 1m, 5, 0m, null, null, 0),
        };

        var current = Driven(Property(1, "Now", rent: 2000m), 1, 30d);
        var candidate = Property(2, "There", rent: 1900m, drives: [(1, 20d)]);

        var score = PropertyScorer.Score(
            candidate, current, destinations, Weights, [new VehicleView(1, "Civic", 30d, 4.50m, 0)], []);

        Assert.Equal(100m, score.MonthlySavings);
        Assert.Equal(1200m, score.SavingsOver12Months);
        Assert.True(score.SavingsLeaveOutDriving);
    }

    [Fact]
    public void There_are_no_savings_without_a_current_home_or_against_itself()
    {
        var current = Property(1, "Now", rent: 2000m);

        var alone = PropertyScorer.Score(Property(2, "There", rent: 1900m), null, [], Weights);
        var itself = PropertyScorer.Score(current, current, [], Weights);

        foreach (var score in new[] { alone, itself })
        {
            Assert.Null(score.MonthlySavings);
            Assert.Null(score.SavingsOver12Months);
            Assert.Null(score.SavingsOver24Months);
            Assert.False(score.SavingsLeaveOutDriving);
        }
    }

    // The driving cost is worked out from the distances, so a drive for it carries miles.
    private static PropertyView Driven(
        PropertyView property, int destinationId, double miles, IReadOnlyList<string>? tolled = null) =>
        property with
        {
            DriveTimes =
            [
                new PropertyDriveTimeView(
                    destinationId, "Work", 20d, miles, tolled ?? [], DriveTimeSource.Measured, default, 20d, null),
            ],
        };

    // The multiplier is applied where the view is built, so a scorer test states both figures.
    private static PropertyView Stretched(PropertyView property, int destinationId, double minutes, double adjusted) =>
        property with
        {
            DriveTimes =
            [
                new PropertyDriveTimeView(
                    destinationId, "Work", minutes, null, [], DriveTimeSource.Measured, default, adjusted, null),
            ],
        };

    private static PropertyView Property(
        int id,
        string name,
        decimal? rent = null,
        decimal? parking = null,
        decimal? petRent = null,
        decimal? deposit = null,
        int? squareFeet = null,
        decimal utilities = 0m,
        IReadOnlyList<string>? amenities = null,
        IReadOnlyList<string>? pros = null,
        IReadOnlyList<string>? cons = null,
        IReadOnlyList<(int DestinationId, double Minutes)>? drives = null,
        IReadOnlyList<(int PriorityId, decimal Points, bool? Meets)>? priorities = null)
    {
        var points = (pros ?? [])
            .Select((text, index) => new PropertyPointView(index + 1, PropertyPointKind.Pro, text, index))
            .Concat((cons ?? [])
                .Select((text, index) => new PropertyPointView(100 + index, PropertyPointKind.Con, text, index)))
            .ToList();

        return new PropertyView(
            id,
            name,
            null,
            IsCurrent: false,
            rent,
            parking,
            petRent,
            deposit,
            null,
            null,
            squareFeet,
            null,
            null,
            utilities == 0m
                ? []
                : [new PropertyUtilityView(1, UtilityKind.Electricity, null, utilities)],
            (amenities ?? []).Select((text, index) => new PropertyAmenityView(index + 1, text, index)).ToList(),
            points,
            [],
            [],
            (drives ?? [])
                .Select(d => new PropertyDriveTimeView(
                    d.DestinationId, $"Destination {d.DestinationId}", d.Minutes, null, [], DriveTimeSource.Manual,
                    default, d.Minutes, null))
                .ToList(),
            (priorities ?? [])
                .Select(p => new PropertyPriorityView(p.PriorityId, $"Priority {p.PriorityId}", p.Points, p.Meets))
                .ToList(),
            default,
            default);
    }
}
