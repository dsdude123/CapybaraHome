namespace CapybaraHome.Application.Homes;

/// <summary>What one destination's drive contributed to a property's score.</summary>
/// <param name="DestinationId">The destination driven to.</param>
/// <param name="Name">What that place is called.</param>
/// <param name="Minutes">The property's drive, or null when it has not been measured or typed.</param>
/// <param name="CurrentMinutes">The current home's drive, or null when that is unknown.</param>
/// <param name="Points">Points the comparison is worth.</param>
public record DriveTimeScore(
    int DestinationId,
    string Name,
    double? Minutes,
    double? CurrentMinutes,
    decimal Points);

/// <summary>
/// How good a match a property is, broken down so each number can be traced back to the weight
/// and the difference that produced it.
/// </summary>
/// <param name="PropertyId">The property scored.</param>
/// <param name="MonthlyFees">Points for the difference in what a month costs.</param>
/// <param name="Deposit">Points for the difference in deposit.</param>
/// <param name="Driving">Points for the difference in what a month's driving costs.</param>
/// <param name="Size">Points for the difference in square footage.</param>
/// <param name="DriveTimes">Points for the differences in drive time, added up.</param>
/// <param name="Amenities">Points for the amenities.</param>
/// <param name="Pros">Points for the pros.</param>
/// <param name="Cons">Points taken off for the cons.</param>
/// <param name="Priorities">Points for the priorities the property meets, less the penalties for those it does not.</param>
/// <param name="DriveTimeLines">The drive comparisons behind <paramref name="DriveTimes"/>.</param>
/// <param name="MonthlyDifference">How much cheaper a month is than the current home's, as money.</param>
/// <param name="DepositDifference">How much lower the deposit is than the current home's, as money.</param>
/// <param name="DrivingDifference">How much cheaper a month's driving is than from the current home, as money.</param>
/// <param name="SizeDifference">How many square feet larger it is than the current home.</param>
public record PropertyScore(
    int PropertyId,
    decimal MonthlyFees,
    decimal Deposit,
    decimal Driving,
    decimal Size,
    decimal DriveTimes,
    decimal Amenities,
    decimal Pros,
    decimal Cons,
    decimal Priorities,
    IReadOnlyList<DriveTimeScore> DriveTimeLines,
    decimal? MonthlyDifference,
    decimal? DepositDifference,
    decimal? DrivingDifference,
    int? SizeDifference)
{
    /// <summary>Every component added up.</summary>
    public decimal Total =>
        MonthlyFees + Deposit + Driving + Size + DriveTimes + Amenities + Pros + Cons + Priorities;

    /// <summary>
    /// How much less a month costs than at the current home, the fees and the driving together, or
    /// null when there is no current home to compare with. Driving whose difference is not known
    /// is left out, which <see cref="SavingsLeaveOutDriving"/> says.
    /// </summary>
    public decimal? MonthlySavings => MonthlyDifference is { } fees ? fees + (DrivingDifference ?? 0m) : null;

    /// <summary>The monthly savings over a year; negative when the property costs more.</summary>
    public decimal? SavingsOver12Months => MonthlySavings * 12m;

    /// <summary>The monthly savings over two years; negative when the property costs more.</summary>
    public decimal? SavingsOver24Months => MonthlySavings * 24m;

    /// <summary>Whether the savings count the fees alone because a distance is missing at either end.</summary>
    public bool SavingsLeaveOutDriving => MonthlyDifference is not null && DrivingDifference is null;
}
