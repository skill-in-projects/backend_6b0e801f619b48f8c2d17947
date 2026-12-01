namespace Backend.Models;

// What the "Add a deal" form sends.
public class DealItemInput
{
    public string Name { get; set; } = string.Empty;
    public string Store { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public decimal CurrentPrice { get; set; }
    public decimal ExtraCosts { get; set; }
    public decimal? ShownOriginalPrice { get; set; }
    public DateOnly? SaleEnds { get; set; }
    public string? ProductUrl { get; set; }
    public string? ImageUrl { get; set; }
    public string? Shipping { get; set; }
    public string? Warranty { get; set; }
    public string? ReturnPolicy { get; set; }
    public string? Notes { get; set; }
    public List<DealCompetitor> Competitors { get; set; } = new();
}

public class DealPriceInput
{
    public decimal Price { get; set; }
}

public record DealCompetitor(string Store, decimal Price);

public record DealPricePoint(decimal Price, DateTime CheckedAt);

public record DealRating(string Tag, string Label, string Reason, decimal? RegularPrice);

// What the deal checker page shows for each deal.
public record DealView(
    int Id,
    string Name,
    string Store,
    string Country,
    string Currency,
    decimal CurrentPrice,
    decimal ExtraCosts,
    decimal LandedCost,
    decimal? ShownOriginalPrice,
    DateOnly? SaleEnds,
    string? ProductUrl,
    string? ImageUrl,
    string? Shipping,
    string? Warranty,
    string? ReturnPolicy,
    string? Notes,
    string Tag,
    string TagLabel,
    string Reason,
    decimal? RegularPrice,
    List<DealCompetitor> Competitors,
    List<DealPricePoint> History);
