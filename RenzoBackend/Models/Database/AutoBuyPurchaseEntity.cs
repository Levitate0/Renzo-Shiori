using System.ComponentModel.DataAnnotations;

namespace RenzoBackend.Models.Database;

/// <summary>
/// One press of a site's buy button by auto-buy, whatever came of it: a press
/// can spend coins even when the page never confirms. Counted against the
/// owner's daily limit (review finding 89).
/// </summary>
public class AutoBuyPurchaseEntity
{
    [Key]
    public Guid Id { get; set; }

    /// <summary>Whose coins: the series owner (the Owner for a legacy ownerless series).</summary>
    public Guid UserId { get; set; }

    public Guid SeriesId { get; set; }

    public decimal ChapterNumber { get; set; }

    public string Provider { get; set; } = string.Empty;

    /// <summary>The price the page showed, when it showed one.</summary>
    public decimal? Price { get; set; }

    public DateTime At { get; set; }
}
