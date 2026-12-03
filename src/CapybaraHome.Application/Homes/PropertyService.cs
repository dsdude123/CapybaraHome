using System.Linq.Expressions;
using CapybaraHome.Application.Abstractions;
using CapybaraHome.Domain.Homes;
using Microsoft.EntityFrameworkCore;

namespace CapybaraHome.Application.Homes;

/// <summary>Reads and writes the properties being tracked. The only place property rules live.</summary>
public class PropertyService(ICapybaraHomeDbContext context, TimeProvider clock)
{
    /// <summary>Returns every property, the current home first and then by name.</summary>
    public async Task<IReadOnlyList<PropertyView>> ListAsync(CancellationToken cancellationToken = default)
    {
        return await context.Properties.AsNoTracking()
            .OrderByDescending(p => p.IsCurrent)
            .ThenBy(p => p.Name)
            .Select(Projection(await ProfileIdAsync(cancellationToken)))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Returns one property, or null when no property has that id.</summary>
    public async Task<PropertyView?> GetAsync(int id, CancellationToken cancellationToken = default)
    {
        return await context.Properties.AsNoTracking()
            .Where(p => p.Id == id)
            .Select(Projection(await ProfileIdAsync(cancellationToken)))
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>Returns the home lived in now, or null when none is marked.</summary>
    public async Task<PropertyView?> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        return await context.Properties.AsNoTracking()
            .Where(p => p.IsCurrent)
            .OrderBy(p => p.Id)
            .Select(Projection(await ProfileIdAsync(cancellationToken)))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Creates a property and returns it as saved. A request that leaves the utilities out starts
    /// with the default utilities from the settings.
    /// </summary>
    /// <exception cref="ArgumentException">The name is blank.</exception>
    public async Task<PropertyView> CreateAsync(CreatePropertyRequest request, CancellationToken cancellationToken = default)
    {
        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            throw new ArgumentException("A property needs a name.", nameof(request));
        }

        var property = new Property
        {
            Name = name,
            Address = Blank(request.Address),
            IsCurrent = request.IsCurrent,
            Rent = request.Rent,
            ParkingFee = request.ParkingFee,
            PetRent = request.PetRent,
            Deposit = request.Deposit,
            Internet = Blank(request.Internet),
            ListingUrl = Listing(request.ListingUrl, nameof(request)),
            SquareFeet = Size(request.SquareFeet),
            Utilities = Utilities(request.Utilities ?? await DefaultUtilitiesAsync(cancellationToken)),
            Amenities = Amenities(request.Amenities),
            Points = Points(request.Points),
        };

        context.Properties.Add(property);
        await context.SaveChangesAsync(cancellationToken);

        if (property.IsCurrent)
        {
            await LeaveOneCurrentAsync(property.Id, cancellationToken);
        }

        return await GetAsync(property.Id, cancellationToken)
            ?? throw new InvalidOperationException("The new property could not be read back.");
    }

    /// <summary>Applies the set members of <paramref name="request"/>, or returns null when no property has that id.</summary>
    /// <exception cref="ArgumentException">The name is blank.</exception>
    public async Task<PropertyView?> UpdateAsync(int id, UpdatePropertyRequest request, CancellationToken cancellationToken = default)
    {
        var property = await context.Properties
            .Include(p => p.Utilities)
            .Include(p => p.Amenities)
            .Include(p => p.Points)
            .SingleOrDefaultAsync(p => p.Id == id, cancellationToken);

        if (property is null)
        {
            return null;
        }

        if (request.Name is not null)
        {
            var name = request.Name.Trim();
            if (name.Length == 0)
            {
                throw new ArgumentException("A property needs a name.", nameof(request));
            }

            property.Name = name;
        }

        if (request.Address is not null)
        {
            var address = Blank(request.Address);

            // The pin and every measured drive were worked out from the address that was held, so a
            // new address drops both rather than leaving times measured from where it used to be.
            // Times typed in by hand are his own figures and stay.
            if (!string.Equals(address, property.Address, StringComparison.Ordinal))
            {
                property.Latitude = null;
                property.Longitude = null;

                context.PropertyDriveTimes.RemoveRange(await context.PropertyDriveTimes
                    .Where(d => d.PropertyId == property.Id && d.Source == DriveTimeSource.Measured)
                    .ToListAsync(cancellationToken));
            }

            property.Address = address;
        }

        if (request.Internet is not null)
        {
            property.Internet = Blank(request.Internet);
        }

        if (request.ListingUrl is not null)
        {
            property.ListingUrl = Listing(request.ListingUrl, nameof(request));
        }

        if (request.IsCurrent is { } current)
        {
            property.IsCurrent = current;
        }

        // The editor posts every number box every time, so a box left empty means that figure is
        // gone rather than unchanged. An API caller sending one field keeps the rest by leaving the
        // flag off.
        if (request.ClearMoney)
        {
            property.Rent = request.Rent;
            property.ParkingFee = request.ParkingFee;
            property.PetRent = request.PetRent;
            property.Deposit = request.Deposit;
            property.SquareFeet = Size(request.SquareFeet);
        }
        else
        {
            property.Rent = request.Rent ?? property.Rent;
            property.ParkingFee = request.ParkingFee ?? property.ParkingFee;
            property.PetRent = request.PetRent ?? property.PetRent;
            property.Deposit = request.Deposit ?? property.Deposit;
            property.SquareFeet = Size(request.SquareFeet) ?? property.SquareFeet;
        }

        if (request.Latitude is { } latitude)
        {
            property.Latitude = latitude;
        }

        if (request.Longitude is { } longitude)
        {
            property.Longitude = longitude;
        }

        if (request.Utilities is not null)
        {
            context.PropertyUtilities.RemoveRange(property.Utilities);
            property.Utilities = Utilities(request.Utilities);
        }

        if (request.Amenities is not null)
        {
            context.PropertyAmenities.RemoveRange(property.Amenities);
            property.Amenities = Amenities(request.Amenities);
        }

        if (request.Points is not null)
        {
            context.PropertyPoints.RemoveRange(property.Points);
            property.Points = Points(request.Points);
        }

        await context.SaveChangesAsync(cancellationToken);

        if (property.IsCurrent)
        {
            await LeaveOneCurrentAsync(property.Id, cancellationToken);
        }

        return await GetAsync(id, cancellationToken);
    }

    /// <summary>Deletes a property and everything hanging off it. Returns false when no property has that id.</summary>
    public async Task<bool> DeleteAsync(int id, CancellationToken cancellationToken = default)
    {
        var property = await context.Properties.SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (property is null)
        {
            return false;
        }

        context.Properties.Remove(property);
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>Writes a note on a property, or returns null when no property has that id.</summary>
    /// <exception cref="ArgumentException">The note is blank.</exception>
    public async Task<PropertyNoteView?> AddNoteAsync(int propertyId, string body, CancellationToken cancellationToken = default)
    {
        var text = (body ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            throw new ArgumentException("A note needs something in it.", nameof(body));
        }

        if (!await context.Properties.AnyAsync(p => p.Id == propertyId, cancellationToken))
        {
            return null;
        }

        var note = new PropertyNote
        {
            PropertyId = propertyId,
            Body = text,
            CreatedAt = clock.GetUtcNow(),
        };

        context.PropertyNotes.Add(note);
        await context.SaveChangesAsync(cancellationToken);

        return new PropertyNoteView(note.Id, note.Body, note.CreatedAt);
    }

    /// <summary>Deletes a note. Returns false when no note has that id.</summary>
    public async Task<bool> DeleteNoteAsync(int noteId, CancellationToken cancellationToken = default)
    {
        var note = await context.PropertyNotes.SingleOrDefaultAsync(n => n.Id == noteId, cancellationToken);
        if (note is null)
        {
            return false;
        }

        context.PropertyNotes.Remove(note);
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Adds a pro or a con to the end of its list, or returns null when no property has that id.
    /// </summary>
    /// <param name="propertyId">The property the point is about.</param>
    /// <param name="kind">Which way the point cuts.</param>
    /// <param name="text">What the point is.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <exception cref="ArgumentException">The text is blank or too long.</exception>
    public async Task<PropertyPointView?> AddPointAsync(
        int propertyId,
        PropertyPointKind kind,
        string text,
        CancellationToken cancellationToken = default)
    {
        var written = PointText(text, nameof(text));

        if (!await context.Properties.AnyAsync(p => p.Id == propertyId, cancellationToken))
        {
            return null;
        }

        var point = new PropertyPoint
        {
            PropertyId = propertyId,
            Kind = kind,
            Text = written,
            SortOrder = await NextPointOrderAsync(propertyId, kind, cancellationToken),
        };

        context.PropertyPoints.Add(point);
        await context.SaveChangesAsync(cancellationToken);

        return new PropertyPointView(point.Id, point.Kind, point.Text, point.SortOrder);
    }

    /// <summary>
    /// Rewords a pro or a con, or moves it to the other list, and returns it as saved. Returns
    /// null when no point has that id.
    /// </summary>
    /// <param name="pointId">The point being changed.</param>
    /// <param name="text">What the point now says, or null to keep its wording.</param>
    /// <param name="kind">Which way it now cuts, or null to keep it where it is.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <exception cref="ArgumentException">The text is blank or too long.</exception>
    public async Task<PropertyPointView?> UpdatePointAsync(
        int pointId,
        string? text,
        PropertyPointKind? kind,
        CancellationToken cancellationToken = default)
    {
        var point = await context.PropertyPoints.SingleOrDefaultAsync(p => p.Id == pointId, cancellationToken);
        if (point is null)
        {
            return null;
        }

        if (text is not null)
        {
            point.Text = PointText(text, nameof(text));
        }

        if (kind is { } moved && moved != point.Kind)
        {
            point.SortOrder = await NextPointOrderAsync(point.PropertyId, moved, cancellationToken);
            point.Kind = moved;
        }

        await context.SaveChangesAsync(cancellationToken);
        return new PropertyPointView(point.Id, point.Kind, point.Text, point.SortOrder);
    }

    /// <summary>Removes a pro or a con. Returns false when no point has that id.</summary>
    public async Task<bool> DeletePointAsync(int pointId, CancellationToken cancellationToken = default)
    {
        var point = await context.PropertyPoints.SingleOrDefaultAsync(p => p.Id == pointId, cancellationToken);
        if (point is null)
        {
            return false;
        }

        context.PropertyPoints.Remove(point);
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Marks a property against a priority, or clears the marking when <paramref name="meets"/> is
    /// null. Returns false when the property or the priority is not there.
    /// </summary>
    /// <param name="propertyId">The property being marked.</param>
    /// <param name="priorityId">The priority it is marked against.</param>
    /// <param name="meets">Whether it meets the priority, or null to go back to unmarked.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    public async Task<bool> MarkPriorityAsync(
        int propertyId,
        int priorityId,
        bool? meets,
        CancellationToken cancellationToken = default)
    {
        if (!await context.Properties.AnyAsync(p => p.Id == propertyId, cancellationToken)
            || !await context.SearchPriorities.AnyAsync(p => p.Id == priorityId, cancellationToken))
        {
            return false;
        }

        var held = await context.PropertyPriorities
            .SingleOrDefaultAsync(m => m.PropertyId == propertyId && m.PriorityId == priorityId, cancellationToken);

        if (meets is null)
        {
            if (held is not null)
            {
                context.PropertyPriorities.Remove(held);
            }
        }
        else if (held is null)
        {
            context.PropertyPriorities.Add(new PropertyPriority
            {
                PropertyId = propertyId,
                PriorityId = priorityId,
                Meets = meets.Value,
            });
        }
        else
        {
            held.Meets = meets.Value;
        }

        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Records where a property is, or forgets it when given no coordinates, leaving its drive
    /// times as they are. Returns false when none has that id.
    /// </summary>
    public async Task<bool> PlaceAsync(
        int id,
        double? latitude,
        double? longitude,
        CancellationToken cancellationToken = default)
    {
        var property = await context.Properties.SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (property is null)
        {
            return false;
        }

        property.Latitude = latitude;
        property.Longitude = longitude;
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Records the drive from a property to a destination, replacing the time held. Returns false
    /// when the property or the destination is not there.
    /// </summary>
    /// <param name="propertyId">The property driven from.</param>
    /// <param name="destinationId">The destination driven to.</param>
    /// <param name="minutes">How long the drive takes.</param>
    /// <param name="miles">How far it is, when known.</param>
    /// <param name="source">Whether the time was measured or typed in.</param>
    /// <param name="tolledRoads">Names of the tolled roads the drive uses.</param>
    /// <param name="tollRoadOverrideIds">Toll roads charged whatever the route reported, or null to follow it.</param>
    /// <param name="fees">What this drive charges itself, or null to leave what it already charges.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    public async Task<bool> SetDriveTimeAsync(
        int propertyId,
        int destinationId,
        double minutes,
        double? miles,
        DriveTimeSource source,
        IReadOnlyList<string>? tolledRoads = null,
        IReadOnlyList<int>? tollRoadOverrideIds = null,
        DriveFeeOverrides? fees = null,
        CancellationToken cancellationToken = default)
    {
        if (!await context.Properties.AnyAsync(p => p.Id == propertyId, cancellationToken)
            || !await context.SearchDestinations.AnyAsync(d => d.Id == destinationId, cancellationToken))
        {
            return false;
        }

        var held = await context.PropertyDriveTimes
            .SingleOrDefaultAsync(d => d.PropertyId == propertyId && d.DestinationId == destinationId, cancellationToken);

        if (held is null)
        {
            held = new PropertyDriveTime { PropertyId = propertyId, DestinationId = destinationId };
            context.PropertyDriveTimes.Add(held);
        }

        held.Minutes = minutes;
        held.Miles = miles;
        held.TolledRoads = (tolledRoads ?? [])
            .Select(road => road.Trim())
            .Where(road => road.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        held.TollRoadOverrideIds = tollRoadOverrideIds?.Distinct().Order().ToList();

        // Measuring a drive again says nothing about what parking costs or what the commute pays
        // back there, so the fees are left as they were unless this save carries them.
        if (fees is not null)
        {
            held.ParkingPerDayOverride = fees.ParkingPerDay;
            held.CommuteCreditPerDayOverride = fees.CommuteCreditPerDay;
        }

        held.Source = source;
        held.MeasuredAt = clock.GetUtcNow();

        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>Forgets the drive from a property to a destination. Returns false when none was held.</summary>
    public async Task<bool> ClearDriveTimeAsync(int propertyId, int destinationId, CancellationToken cancellationToken = default)
    {
        var held = await context.PropertyDriveTimes
            .SingleOrDefaultAsync(d => d.PropertyId == propertyId && d.DestinationId == destinationId, cancellationToken);

        if (held is null)
        {
            return false;
        }

        context.PropertyDriveTimes.Remove(held);
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    // Only one home is lived in, so marking a property current unmarks whichever held it.
    private async Task LeaveOneCurrentAsync(int keep, CancellationToken cancellationToken)
    {
        var others = await context.Properties
            .Where(p => p.IsCurrent && p.Id != keep)
            .ToListAsync(cancellationToken);

        if (others.Count == 0)
        {
            return;
        }

        foreach (var other in others)
        {
            other.IsCurrent = false;
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private async Task<List<PropertyUtilityInput>> DefaultUtilitiesAsync(CancellationToken cancellationToken) =>
        await context.DefaultUtilities.AsNoTracking()
            .OrderBy(u => u.Id)
            .Select(u => new PropertyUtilityInput(u.Kind, u.MonthlyCost, u.Label))
            .ToListAsync(cancellationToken);

    private static List<PropertyUtility> Utilities(IReadOnlyList<PropertyUtilityInput> lines) =>
        lines
            .Select(line => new PropertyUtility
            {
                Kind = Enum.IsDefined(line.Kind)
                    ? line.Kind
                    : throw new ArgumentException($"{line.Kind} is not a kind of utility.", nameof(lines)),
                Label = Blank(line.Label) is { Length: > 200 }
                    ? throw new ArgumentException("A utility's label can be at most 200 characters.", nameof(lines))
                    : Blank(line.Label),
                MonthlyCost = line.MonthlyCost,
            })
            .ToList();

    private static List<PropertyAmenity> Amenities(IReadOnlyList<string>? names) =>
        (names ?? [])
            .Select(name => (name ?? string.Empty).Trim())
            .Where(name => name.Length > 0)
            .Select((name, index) => new PropertyAmenity { Name = name, SortOrder = index })
            .ToList();

    private static List<PropertyPoint> Points(IReadOnlyList<PropertyPointInput>? points) =>
        (points ?? [])
            .Where(point => !string.IsNullOrWhiteSpace(point.Text))
            .Select((point, index) => new PropertyPoint
            {
                Kind = point.Kind,
                Text = point.Text.Trim(),
                SortOrder = index,
            })
            .ToList();

    private static string PointText(string? text, string parameter)
    {
        var written = (text ?? string.Empty).Trim();
        if (written.Length == 0)
        {
            throw new ArgumentException("A pro or a con needs something in it.", parameter);
        }

        return written.Length <= 1000
            ? written
            : throw new ArgumentException("A pro or a con can be at most 1000 characters.", parameter);
    }

    private async Task<int> NextPointOrderAsync(int propertyId, PropertyPointKind kind, CancellationToken cancellationToken) =>
        (await context.PropertyPoints.AsNoTracking()
            .Where(p => p.PropertyId == propertyId && p.Kind == kind)
            .Select(p => (int?)p.SortOrder)
            .MaxAsync(cancellationToken) ?? -1) + 1;

    private static int? Size(int? squareFeet) => squareFeet > 0 ? squareFeet : null;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Only a web address is kept: the page turns this into a link, and a "javascript:" or "data:"
    // address in a link is a way to run something rather than to open a listing.
    private static string? Listing(string? value, string parameter)
    {
        if (Blank(value) is not { } typed)
        {
            return null;
        }

        var address = typed.Contains("://", StringComparison.Ordinal) ? typed : "https://" + typed;

        return Uri.TryCreate(address, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.Host.Length > 0
                ? address
                : throw new ArgumentException("A listing link has to be a web address, such as https://…", parameter);
    }

    // The drive times belong to destinations, which belong to a scenario, so a property shows the
    // drives of the scenario being looked at and no others.
    private async Task<int> ProfileIdAsync(CancellationToken cancellationToken) =>
        await context.SearchProfiles.AsNoTracking()
            .Where(p => p.IsActive)
            .Select(p => p.Id)
            .FirstOrDefaultAsync(cancellationToken);

    private static Expression<Func<Property, PropertyView>> Projection(int profileId) => property => new PropertyView(
        property.Id,
        property.Name,
        property.Address,
        property.IsCurrent,
        property.Rent,
        property.ParkingFee,
        property.PetRent,
        property.Deposit,
        property.Internet,
        property.ListingUrl,
        property.SquareFeet,
        property.Latitude,
        property.Longitude,
        property.Utilities
            .OrderBy(u => u.Kind)
            .ThenBy(u => u.Id)
            .Select(u => new PropertyUtilityView(u.Id, u.Kind, u.Label, u.MonthlyCost))
            .ToList(),
        property.Amenities
            .OrderBy(a => a.SortOrder)
            .ThenBy(a => a.Id)
            .Select(a => new PropertyAmenityView(a.Id, a.Name, a.SortOrder))
            .ToList(),
        property.Points
            .OrderBy(p => p.Kind)
            .ThenBy(p => p.SortOrder)
            .ThenBy(p => p.Id)
            .Select(p => new PropertyPointView(p.Id, p.Kind, p.Text, p.SortOrder))
            .ToList(),
        // Newest first by id, not by CreatedAt: SQLite refuses a DateTimeOffset in ORDER BY, and
        // the ids are handed out in the order the notes were written anyway.
        property.Notes
            .OrderByDescending(n => n.Id)
            .Select(n => new PropertyNoteView(n.Id, n.Body, n.CreatedAt))
            .ToList(),
        property.Photos
            .OrderBy(p => p.SortOrder)
            .ThenBy(p => p.Id)
            .Select(p => new PropertyPhotoView(
                p.Id, p.FileName, p.ContentType, p.ByteCount, p.Caption, p.SortOrder, p.CreatedAt))
            .ToList(),
        property.DriveTimes
            .Where(d => d.Destination!.ProfileId == profileId)
            .OrderBy(d => d.Destination!.SortOrder)
            .ThenBy(d => d.DestinationId)
            .Select(d => new PropertyDriveTimeView(
                d.DestinationId,
                d.Destination!.Name,
                d.Minutes,
                d.Miles,
                d.TolledRoads,
                d.Source,
                d.MeasuredAt,
                d.Minutes * d.Destination!.DriveTimeMultiplier,
                d.TollRoadOverrideIds,
                d.ParkingPerDayOverride,
                d.CommuteCreditPerDayOverride))
            .ToList(),
        property.Priorities
            .OrderBy(m => m.Priority!.SortOrder)
            .ThenBy(m => m.PriorityId)
            .Select(m => new PropertyPriorityView(m.PriorityId, m.Priority!.Name, m.Priority!.Points, m.Meets, m.Priority!.Penalty))
            .ToList(),
        property.CreatedAt,
        property.UpdatedAt);
}
