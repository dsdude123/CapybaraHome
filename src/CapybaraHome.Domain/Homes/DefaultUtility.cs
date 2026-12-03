namespace CapybaraHome.Domain.Homes;

/// <summary>
/// One line of the utility breakdown a new property starts with. The lines are copied onto the
/// property when it is created, so changing them later leaves existing properties alone.
/// </summary>
public class DefaultUtility
{
    /// <summary>Primary key, which is also the order the lines are copied in.</summary>
    public int Id { get; set; }

    /// <summary>Which utility it is.</summary>
    public UtilityKind Kind { get; set; }

    /// <summary>What the line is called, which names a <see cref="UtilityKind.Other"/> line.</summary>
    public string? Label { get; set; }

    /// <summary>The estimated monthly cost.</summary>
    public decimal MonthlyCost { get; set; }
}
