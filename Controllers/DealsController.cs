using Backend.Models;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

[ApiController]
[Route("api/[controller]")]
public class DealsController : ControllerBase
{
    private static readonly string[] Countries = { "Israel", "Abroad" };
    private static readonly string[] Currencies = { "₪", "$", "£", "€" };
    private static bool _tablesReady;
    private readonly string _connectionString;

    public DealsController(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Database connection string not found");
    }

    // GET: api/deals
    [HttpGet]
    public async Task<ActionResult<List<DealView>>> GetAll()
    {
        await EnsureTablesAsync();
        await using var conn = await OpenAsync();

        var items = await LoadItemsAsync(conn);
        var prices = await LoadPricesAsync(conn);
        var competitors = await LoadCompetitorsAsync(conn);
        var now = DateTime.UtcNow;

        var views = items.Select(item =>
        {
            var history = prices.GetValueOrDefault(item.Id) ?? new List<DealPricePoint>();
            var rating = Evaluate(item, history, now);
            var current = history.LastOrDefault()?.Price ?? 0;

            return new DealView(
                item.Id, item.Name, item.Store, item.Country, item.Currency,
                current, item.ExtraCosts, current + item.ExtraCosts,
                item.ShownOriginalPrice, item.SaleEnds, item.ProductUrl, item.ImageUrl,
                item.Shipping, item.Warranty, item.ReturnPolicy, item.Notes,
                rating.Tag, rating.Label, rating.Reason, rating.RegularPrice,
                competitors.GetValueOrDefault(item.Id) ?? new List<DealCompetitor>(),
                history);
        }).ToList();

        return Ok(views);
    }

    // POST: api/deals
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] DealItemInput input)
    {
        var error = Validate(input);
        if (error != null) return BadRequest(new { error });

        await EnsureTablesAsync();
        await using var conn = await OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        int id;
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO public.deal_items (name, store, country, currency, extra_costs, shown_original_price, sale_ends,
                product_url, image_url, shipping, warranty, return_policy, notes)
            VALUES (@name, @store, @country, @currency, @extra, @original, @saleEnds,
                @url, @image, @shipping, @warranty, @returns, @notes)
            RETURNING id
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue("name", input.Name.Trim());
            cmd.Parameters.AddWithValue("store", input.Store.Trim());
            cmd.Parameters.AddWithValue("country", input.Country);
            cmd.Parameters.AddWithValue("currency", input.Currency);
            cmd.Parameters.AddWithValue("extra", input.ExtraCosts);
            cmd.Parameters.AddWithValue("original", (object?)input.ShownOriginalPrice ?? DBNull.Value);
            cmd.Parameters.AddWithValue("saleEnds", (object?)input.SaleEnds ?? DBNull.Value);
            cmd.Parameters.AddWithValue("url", Optional(input.ProductUrl));
            cmd.Parameters.AddWithValue("image", Optional(input.ImageUrl));
            cmd.Parameters.AddWithValue("shipping", Optional(input.Shipping));
            cmd.Parameters.AddWithValue("warranty", Optional(input.Warranty));
            cmd.Parameters.AddWithValue("returns", Optional(input.ReturnPolicy));
            cmd.Parameters.AddWithValue("notes", Optional(input.Notes));
            id = (int)(await cmd.ExecuteScalarAsync())!;
        }

        await using (var cmd = new NpgsqlCommand("INSERT INTO public.deal_prices (item_id, price) VALUES (@id, @price)", conn, tx))
        {
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("price", input.CurrentPrice);
            await cmd.ExecuteNonQueryAsync();
        }

        foreach (var competitor in input.Competitors)
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO public.deal_competitors (item_id, store, price) VALUES (@id, @store, @price)", conn, tx);
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("store", competitor.Store.Trim());
            cmd.Parameters.AddWithValue("price", competitor.Price);
            await cmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        return Ok(new { id });
    }

    // POST: api/deals/5/prices
    [HttpPost("{id:int}/prices")]
    public async Task<IActionResult> LogPrice(int id, [FromBody] DealPriceInput input)
    {
        if (input.Price <= 0) return BadRequest(new { error = "The price must be more than zero." });

        await EnsureTablesAsync();
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO public.deal_prices (item_id, price) SELECT id, @price FROM public.deal_items WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("price", input.Price);
        cmd.Parameters.AddWithValue("id", id);

        if (await cmd.ExecuteNonQueryAsync() == 0) return NotFound();
        return NoContent();
    }

    // DELETE: api/deals/5
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        await EnsureTablesAsync();
        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand("DELETE FROM public.deal_items WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);

        if (await cmd.ExecuteNonQueryAsync() == 0) return NotFound();
        return NoContent();
    }

    // Applies the tag rules in order; the first rule that matches decides.
    private static DealRating Evaluate(DealItemRow item, List<DealPricePoint> history, DateTime now)
    {
        var recent180 = history.Where(p => p.CheckedAt >= now.AddDays(-180)).Select(p => p.Price).ToList();
        if (history.Count < 2 || recent180.Count < 2)
            return new DealRating("unknown", "Can't verify", "Not enough price history yet. Log more prices to rate this deal.", null);

        var current = history[^1].Price;
        var last30 = history.Where(p => p.CheckedAt >= now.AddDays(-30)).Select(p => p.Price).ToList();
        var last90 = history.Where(p => p.CheckedAt >= now.AddDays(-90)).Select(p => p.Price).ToList();
        var regular = Median(recent180);

        if (last30.Any(p => p > current * 1.05m))
            return new DealRating("fake", "Fake discount", "The price was raised in the 30 days before this drop.", regular);

        if (item.ShownOriginalPrice is { } original && original > current && !last90.Any(p => p >= original))
            return new DealRating("fake", "Fake discount", $"The shown original price ({original:0.00}) was not in your price log for the last 90 days.", regular);

        if (last90.Count > 0 && last90.Max() > current && current <= last90.Min())
            return new DealRating("genuine", "Genuine deal", "Lowest price in the last 90 days.", regular);

        if (current <= regular * 0.8m)
            return new DealRating("good", "Good price", "At least 20% below the regular price.", regular);

        if (current < regular)
            return new DealRating("small", "Small discount", "Below the regular price, but by less than 20%.", regular);

        return new DealRating("none", "No discount", "Not below its regular price.", regular);
    }

    private static decimal Median(IEnumerable<decimal> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }

    private static string? Validate(DealItemInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) return "Give the product a name.";
        if (string.IsNullOrWhiteSpace(input.Store)) return "Add the store name.";
        if (!Countries.Contains(input.Country)) return "Choose Israel or Abroad.";
        if (!Currencies.Contains(input.Currency)) return "Choose a currency.";
        if (input.CurrentPrice <= 0) return "The current price must be more than zero.";
        if (input.ExtraCosts < 0) return "Extra costs cannot be negative.";
        if (input.ShownOriginalPrice <= 0) return "The original price must be more than zero.";
        if (!IsWebLinkOrEmpty(input.ProductUrl)) return "The product link must start with https://.";
        if (!IsWebLinkOrEmpty(input.ImageUrl)) return "The image link must start with https://.";
        if (input.Competitors.Count > 3) return "Add up to 3 competitor prices.";
        if (input.Competitors.Any(c => string.IsNullOrWhiteSpace(c.Store) || c.Price <= 0))
            return "Each competitor needs a store name and a price.";
        return null;
    }

    private static bool IsWebLinkOrEmpty(string? link) =>
        string.IsNullOrWhiteSpace(link) ||
        (Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri) &&
         (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp));

    private static object Optional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();
        return conn;
    }

    private async Task EnsureTablesAsync()
    {
        if (_tablesReady) return;

        await using var conn = await OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS public.deal_items (
                id SERIAL PRIMARY KEY,
                name TEXT NOT NULL,
                store TEXT NOT NULL,
                country TEXT NOT NULL,
                currency TEXT NOT NULL,
                extra_costs NUMERIC(12,2) NOT NULL DEFAULT 0,
                shown_original_price NUMERIC(12,2),
                sale_ends DATE,
                product_url TEXT,
                image_url TEXT,
                shipping TEXT,
                warranty TEXT,
                return_policy TEXT,
                notes TEXT,
                created_at TIMESTAMPTZ NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS public.deal_prices (
                id SERIAL PRIMARY KEY,
                item_id INT NOT NULL REFERENCES public.deal_items(id) ON DELETE CASCADE,
                price NUMERIC(12,2) NOT NULL,
                checked_at TIMESTAMPTZ NOT NULL DEFAULT now()
            );
            CREATE TABLE IF NOT EXISTS public.deal_competitors (
                id SERIAL PRIMARY KEY,
                item_id INT NOT NULL REFERENCES public.deal_items(id) ON DELETE CASCADE,
                store TEXT NOT NULL,
                price NUMERIC(12,2) NOT NULL
            );
            """, conn);
        await cmd.ExecuteNonQueryAsync();
        _tablesReady = true;
    }

    private static async Task<List<DealItemRow>> LoadItemsAsync(NpgsqlConnection conn)
    {
        var rows = new List<DealItemRow>();
        await using var cmd = new NpgsqlCommand("""
            SELECT id, name, store, country, currency, extra_costs, shown_original_price, sale_ends,
                product_url, image_url, shipping, warranty, return_policy, notes
            FROM public.deal_items
            ORDER BY id
            """, conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new DealItemRow(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetDecimal(5),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<DateOnly>(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                reader.IsDBNull(13) ? null : reader.GetString(13)));
        }
        return rows;
    }

    private static async Task<Dictionary<int, List<DealPricePoint>>> LoadPricesAsync(NpgsqlConnection conn)
    {
        var result = new Dictionary<int, List<DealPricePoint>>();
        await using var cmd = new NpgsqlCommand("SELECT item_id, price, checked_at FROM public.deal_prices ORDER BY checked_at, id", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var itemId = reader.GetInt32(0);
            if (!result.TryGetValue(itemId, out var list))
            {
                list = new List<DealPricePoint>();
                result[itemId] = list;
            }
            list.Add(new DealPricePoint(reader.GetDecimal(1), reader.GetDateTime(2)));
        }
        return result;
    }

    private static async Task<Dictionary<int, List<DealCompetitor>>> LoadCompetitorsAsync(NpgsqlConnection conn)
    {
        var result = new Dictionary<int, List<DealCompetitor>>();
        await using var cmd = new NpgsqlCommand("SELECT item_id, store, price FROM public.deal_competitors ORDER BY id", conn);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var itemId = reader.GetInt32(0);
            if (!result.TryGetValue(itemId, out var list))
            {
                list = new List<DealCompetitor>();
                result[itemId] = list;
            }
            list.Add(new DealCompetitor(reader.GetString(1), reader.GetDecimal(2)));
        }
        return result;
    }

    private sealed record DealItemRow(
        int Id,
        string Name,
        string Store,
        string Country,
        string Currency,
        decimal ExtraCosts,
        decimal? ShownOriginalPrice,
        DateOnly? SaleEnds,
        string? ProductUrl,
        string? ImageUrl,
        string? Shipping,
        string? Warranty,
        string? ReturnPolicy,
        string? Notes);
}
