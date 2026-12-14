using IPLStore.Domain.Entities;

namespace IPLStore.Infrastructure;

/// <summary>
/// Seed catalogue for all 10 IPL franchises. Ids are stable so seeding is idempotent (create-if-absent).
/// The four walkthrough products come first (listing order is createdAtUtc, id), so the assessment example
/// still shows "MI Jersey, CSK Cap" on page 1. Deliberately no second CSK cap and no MI cap, so the walkthrough
/// search (type Cap + Chennai Super Kings) still returns exactly one result.
/// </summary>
public static class SeedData
{
    public static class Franchises
    {
        public const string MI = "Mumbai Indians";
        public const string CSK = "Chennai Super Kings";
        public const string RCB = "Royal Challengers Bengaluru";
        public const string KKR = "Kolkata Knight Riders";
        public const string DC = "Delhi Capitals";
        public const string PBKS = "Punjab Kings";
        public const string RR = "Rajasthan Royals";
        public const string SRH = "Sunrisers Hyderabad";
        public const string GT = "Gujarat Titans";
        public const string LSG = "Lucknow Super Giants";

        public static readonly IReadOnlyList<string> All = [MI, CSK, RCB, KKR, DC, PBKS, RR, SRH, GT, LSG];
    }

    public static IReadOnlyList<Product> Products(string storeId)
    {
        var items = new (string Id, string Name, string Type, string Franchise, string Description, decimal Price, int Stock, bool Limited)[]
        {
            // Walkthrough products (initial stock from the brief).
            ("mi-jersey", "MI Jersey", ProductTypes.Jersey, Franchises.MI, "Official Mumbai Indians match jersey.", 1999.00m, 50, false),
            ("csk-cap", "CSK Cap", ProductTypes.Cap, Franchises.CSK, "Official Chennai Super Kings cap.", 499.00m, 100, false),
            ("rcb-flag", "RCB Flag", ProductTypes.Flag, Franchises.RCB, "Royal Challengers Bengaluru supporter flag.", 299.00m, 200, false),
            ("kkr-signed-photo", "KKR Signed Photo", ProductTypes.SignedPhotograph, Franchises.KKR, "Limited-edition photograph signed by the squad.", 4999.00m, 2, true),

            // Rest of the original four franchises.
            ("mi-flag", "MI Flag", ProductTypes.Flag, Franchises.MI, "Mumbai Indians supporter flag.", 299.00m, 150, false),
            ("csk-jersey", "CSK Jersey", ProductTypes.Jersey, Franchises.CSK, "Official Chennai Super Kings match jersey.", 1999.00m, 60, false),
            ("csk-flag", "CSK Flag", ProductTypes.Flag, Franchises.CSK, "Chennai Super Kings supporter flag.", 299.00m, 150, false),
            ("rcb-jersey", "RCB Jersey", ProductTypes.Jersey, Franchises.RCB, "Official Royal Challengers Bengaluru match jersey.", 1999.00m, 60, false),
            ("rcb-cap", "RCB Cap", ProductTypes.Cap, Franchises.RCB, "Official Royal Challengers Bengaluru cap.", 499.00m, 80, false),
            ("kkr-jersey", "KKR Jersey", ProductTypes.Jersey, Franchises.KKR, "Official Kolkata Knight Riders match jersey.", 1999.00m, 45, false),
            ("kkr-cap", "KKR Cap", ProductTypes.Cap, Franchises.KKR, "Official Kolkata Knight Riders cap.", 499.00m, 70, false),

            // Other six franchises.
            ("dc-jersey", "DC Jersey", ProductTypes.Jersey, Franchises.DC, "Official Delhi Capitals match jersey.", 1899.00m, 40, false),
            ("dc-cap", "DC Cap", ProductTypes.Cap, Franchises.DC, "Official Delhi Capitals cap.", 449.00m, 75, false),
            ("dc-flag", "DC Flag", ProductTypes.Flag, Franchises.DC, "Delhi Capitals supporter flag.", 279.00m, 120, false),
            ("pbks-jersey", "PBKS Jersey", ProductTypes.Jersey, Franchises.PBKS, "Official Punjab Kings match jersey.", 1899.00m, 40, false),
            ("pbks-cap", "PBKS Cap", ProductTypes.Cap, Franchises.PBKS, "Official Punjab Kings cap.", 449.00m, 75, false),
            ("pbks-flag", "PBKS Flag", ProductTypes.Flag, Franchises.PBKS, "Punjab Kings supporter flag.", 279.00m, 120, false),
            ("rr-jersey", "RR Jersey", ProductTypes.Jersey, Franchises.RR, "Official Rajasthan Royals match jersey.", 1899.00m, 40, false),
            ("rr-cap", "RR Cap", ProductTypes.Cap, Franchises.RR, "Official Rajasthan Royals cap.", 449.00m, 75, false),
            ("rr-flag", "RR Flag", ProductTypes.Flag, Franchises.RR, "Rajasthan Royals supporter flag.", 279.00m, 120, false),
            ("srh-jersey", "SRH Jersey", ProductTypes.Jersey, Franchises.SRH, "Official Sunrisers Hyderabad match jersey.", 1899.00m, 40, false),
            ("srh-cap", "SRH Cap", ProductTypes.Cap, Franchises.SRH, "Official Sunrisers Hyderabad cap.", 449.00m, 75, false),
            ("srh-flag", "SRH Flag", ProductTypes.Flag, Franchises.SRH, "Sunrisers Hyderabad supporter flag.", 279.00m, 120, false),
            ("gt-jersey", "GT Jersey", ProductTypes.Jersey, Franchises.GT, "Official Gujarat Titans match jersey.", 1899.00m, 40, false),
            ("gt-cap", "GT Cap", ProductTypes.Cap, Franchises.GT, "Official Gujarat Titans cap.", 449.00m, 75, false),
            ("gt-flag", "GT Flag", ProductTypes.Flag, Franchises.GT, "Gujarat Titans supporter flag.", 279.00m, 120, false),
            ("lsg-jersey", "LSG Jersey", ProductTypes.Jersey, Franchises.LSG, "Official Lucknow Super Giants match jersey.", 1899.00m, 40, false),
            ("lsg-cap", "LSG Cap", ProductTypes.Cap, Franchises.LSG, "Official Lucknow Super Giants cap.", 449.00m, 75, false),
            ("lsg-flag", "LSG Flag", ProductTypes.Flag, Franchises.LSG, "Lucknow Super Giants supporter flag.", 279.00m, 120, false),

            // A few "other" items and one more limited edition, so every product type has data.
            ("ipl-trophy-replica", "IPL Trophy Replica", ProductTypes.Other, "Indian Premier League", "Desk-size replica of the IPL trophy.", 2499.00m, 25, false),
            ("rr-water-bottle", "RR Water Bottle", ProductTypes.Other, Franchises.RR, "Insulated Rajasthan Royals bottle, 750 ml.", 599.00m, 90, false),
            ("gt-signed-bat", "GT Signed Mini Bat", ProductTypes.Other, Franchises.GT, "Limited-edition mini bat signed by the Gujarat Titans squad.", 3499.00m, 5, true),
        };

        return items.Select((p, position) => new Product
        {
            Id = p.Id, StoreId = storeId, Name = p.Name, ProductType = p.Type, Franchise = p.Franchise, Description = p.Description,
            Price = p.Price, StockQuantity = p.Stock, IsLimitedEdition = p.Limited,
            CreatedAtUtc = Listed.AddMinutes(position), UpdatedAtUtc = Listed.AddMinutes(position)
        }).ToList();
    }

    // Listing order is (createdAtUtc, id): stable, index-backed, new products append to the end.
    private static readonly DateTimeOffset Listed = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
}
