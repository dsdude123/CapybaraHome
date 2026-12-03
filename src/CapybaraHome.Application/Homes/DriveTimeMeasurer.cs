using CapybaraHome.Domain.Homes;

namespace CapybaraHome.Application.Homes;

/// <summary>What measuring a property's drives did.</summary>
/// <param name="Measured">How many destinations were measured.</param>
/// <param name="Problems">What stopped the rest, one line each.</param>
public record DriveTimeOutcome(int Measured, IReadOnlyList<string> Problems);

/// <summary>What measuring every property's drives did.</summary>
/// <param name="Properties">How many properties had at least one drive measured.</param>
/// <param name="Measured">How many drives were measured in all.</param>
/// <param name="Problems">What stopped the rest, one line each, named by property.</param>
public record DriveTimeSweep(int Properties, int Measured, IReadOnlyList<string> Problems);

/// <summary>
/// Measures every drive from one property, placing whatever address has not been placed yet
/// along the way. One destination failing does not stop the others, and a drive that could not
/// be measured keeps whatever time it already had.
/// </summary>
public class DriveTimeMeasurer(
    PropertyService properties,
    HomeSearchService search,
    RoutingClient routing)
{
    /// <summary>Measures the drives from <paramref name="propertyId"/> to every destination.</summary>
    /// <exception cref="RoutingException">No routing service is set up.</exception>
    public async Task<DriveTimeOutcome?> MeasureAsync(int propertyId, CancellationToken cancellationToken = default)
    {
        var property = await properties.GetAsync(propertyId, cancellationToken);
        if (property is null)
        {
            return null;
        }

        var destinations = await search.ListDestinationsAsync(cancellationToken);
        if (destinations.Count == 0)
        {
            return new DriveTimeOutcome(0, ["There are no destinations to measure the drive to yet."]);
        }

        var problems = new List<string>();

        var from = await PlacePropertyAsync(property, again: false, problems, cancellationToken);
        if (from is null)
        {
            return new DriveTimeOutcome(0, problems);
        }

        var pinned = new List<(SearchDestinationView Destination, (double Latitude, double Longitude) To)>();
        foreach (var destination in destinations)
        {
            if (await PlaceDestinationAsync(destination, again: false, problems, cancellationToken) is { } to)
            {
                pinned.Add((destination, to));
            }
        }

        var measured = await MeasureDrivesAsync(property, from.Value, pinned, problems, cancellationToken);
        return new DriveTimeOutcome(measured, problems);
    }

    /// <summary>
    /// Places every address of the active scenario again and measures the drives from every
    /// property to every destination. Placing again is what puts right a pin the geocoder got
    /// wrong before. One property failing does not stop the others, and a drive that could not be
    /// measured keeps whatever time it already had.
    /// </summary>
    /// <param name="cancellationToken">Cancels the work.</param>
    public async Task<DriveTimeSweep> MeasureAllAsync(CancellationToken cancellationToken = default)
    {
        // Refused up front rather than once per property, so the sweep reports a service that is
        // not set up the same way measuring one property does.
        if (!(await search.GetSettingsAsync(cancellationToken)).CanMeasureDriveTimes)
        {
            throw new RoutingException("No routing service is set up yet, so drive times have to be typed in.");
        }

        var destinations = await search.ListDestinationsAsync(cancellationToken);
        if (destinations.Count == 0)
        {
            return new DriveTimeSweep(0, 0, ["There are no destinations to measure the drive to yet."]);
        }

        var problems = new List<string>();

        // Each destination is placed once for the whole sweep, so one the geocoder cannot find is
        // reported once rather than against every property.
        var pinned = new List<(SearchDestinationView Destination, (double Latitude, double Longitude) To)>();
        foreach (var destination in destinations)
        {
            if (await PlaceDestinationAsync(destination, again: true, problems, cancellationToken) is { } to)
            {
                pinned.Add((destination, to));
            }
        }

        var all = await properties.ListAsync(cancellationToken);
        var measured = 0;
        var touched = 0;

        foreach (var property in all)
        {
            var found = new List<string>();
            try
            {
                if (await PlacePropertyAsync(property, again: true, found, cancellationToken) is { } from)
                {
                    var count = await MeasureDrivesAsync(property, from, pinned, found, cancellationToken);
                    measured += count;
                    if (count > 0)
                    {
                        touched++;
                    }
                }
            }
            catch (RoutingException ex)
            {
                // The routing service can fail for one address and answer for the next, so the
                // sweep carries on and reports every property it could not measure.
                found.Add(ex.Message);
            }

            problems.AddRange(found.Select(problem => $"{property.Name}: {problem}"));
        }

        if (all.Count == 0)
        {
            problems.Add("There are no properties to measure the drives from yet.");
        }

        return new DriveTimeSweep(touched, measured, problems);
    }

    private async Task<int> MeasureDrivesAsync(
        PropertyView property,
        (double Latitude, double Longitude) from,
        IEnumerable<(SearchDestinationView Destination, (double Latitude, double Longitude) To)> pinned,
        List<string> problems,
        CancellationToken cancellationToken)
    {
        var measured = 0;

        foreach (var (destination, to) in pinned)
        {
            try
            {
                var drive = await routing.MeasureAsync(from.Latitude, from.Longitude, to.Latitude, to.Longitude, cancellationToken);

                if (drive is null)
                {
                    problems.Add($"{destination.Name}: the routing service found no road route, so the time held was kept.");
                    continue;
                }

                if (drive.Minutes <= 0d)
                {
                    problems.Add(
                        $"{destination.Name}: the routing service measured the drive as no time at all, which cannot be "
                        + "right, so the time held was kept.");
                    continue;
                }

                // A toll road marked by hand stands against the drive itself, so measuring the
                // route again leaves that mark alone.
                var marked = property.DriveTimes
                    .FirstOrDefault(d => d.DestinationId == destination.Id)?.TollRoadOverrideIds;

                await properties.SetDriveTimeAsync(
                    property.Id,
                    destination.Id,
                    drive.Minutes,
                    drive.Miles,
                    DriveTimeSource.Measured,
                    drive.TolledRoads,
                    marked,
                    cancellationToken: cancellationToken);

                measured++;
            }
            catch (RoutingException ex)
            {
                problems.Add($"{destination.Name}: {ex.Message}");
            }
        }

        return measured;
    }

    private async Task<(double Latitude, double Longitude)?> PlacePropertyAsync(
        PropertyView property,
        bool again,
        List<string> problems,
        CancellationToken cancellationToken)
    {
        if (!again && property.Latitude is { } held && property.Longitude is { } heldLongitude)
        {
            return (held, heldLongitude);
        }

        if (string.IsNullOrWhiteSpace(property.Address))
        {
            problems.Add($"{property.Name} has no address, so there is nowhere to drive from.");
            return null;
        }

        var placed = await routing.PlaceAsync(property.Address, cancellationToken);
        if (Refused(placed, $"{property.Name}'s address", problems))
        {
            await properties.PlaceAsync(property.Id, null, null, cancellationToken);
            return null;
        }

        await properties.PlaceAsync(property.Id, placed!.Latitude, placed.Longitude, cancellationToken);
        return (placed.Latitude, placed.Longitude);
    }

    private async Task<(double Latitude, double Longitude)?> PlaceDestinationAsync(
        SearchDestinationView destination,
        bool again,
        List<string> problems,
        CancellationToken cancellationToken)
    {
        if (!again && destination.Latitude is { } held && destination.Longitude is { } heldLongitude)
        {
            return (held, heldLongitude);
        }

        if (string.IsNullOrWhiteSpace(destination.Address))
        {
            problems.Add($"{destination.Name} has no address, so there is nowhere to drive to.");
            return null;
        }

        try
        {
            var placed = await routing.PlaceAsync(destination.Address, cancellationToken);
            if (Refused(placed, $"{destination.Name}'s address", problems))
            {
                await search.PlaceDestinationAsync(destination.Id, null, null, cancellationToken);
                return null;
            }

            await search.PlaceDestinationAsync(destination.Id, placed!.Latitude, placed.Longitude, cancellationToken);
            return (placed.Latitude, placed.Longitude);
        }
        catch (RoutingException ex)
        {
            problems.Add($"{destination.Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Whether a place the geocoder answered with cannot be driven from, saying why when it cannot.
    /// A match as broad as a town puts every address in it on the same spot, which measures
    /// drives that are wrong without looking it, so it is refused like an address not found.
    /// </summary>
    private static bool Refused(GeocodedPlace? placed, string what, List<string> problems)
    {
        if (placed is null)
        {
            problems.Add($"The geocoder did not recognise {what}, so its drive times were kept as they were.");
            return true;
        }

        if (!placed.IsStreetLevel)
        {
            problems.Add(
                $"The geocoder could not find {what} and only matched the {placed.Layer} \"{placed.Label}\", "
                + "so its drive times were kept as they were. Check the address, or type the times in.");
            return true;
        }

        return false;
    }
}
