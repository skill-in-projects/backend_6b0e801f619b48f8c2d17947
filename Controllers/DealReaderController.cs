using Backend.Services;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace Backend.Controllers;

public record ReadPageRequest(string? Text);

/// <summary>Reads pasted product page text with Gemini and returns the fields for the "Add a deal" form. One Gemini call per click.</summary>
[ApiController]
[Route("api/deals/read-page")]
public class DealReaderController : ControllerBase
{
    private const string GeminiPath = "/v1beta/models/gemini-3.5-flash-lite:generateContent";
    private const int MaxChars = 20000;

    private const string Instructions = """
        You read text copied from an online shop's product page and pull out facts that are written in it.
        Never guess or invent anything. If a field is not clearly in the text, use null.
        Return only JSON with these keys:
        name (product name, with colour/size if shown), store (shop name), currency (one of "₪", "$", "£", "€", or null),
        currentPrice (number, the price you pay now), shownOriginalPrice (number, the crossed-out or "was" price, or null),
        saleEnds (date "YYYY-MM-DD" only if a sale end date is written, else null), shipping, warranty, returnPolicy (short text or null),
        notes (one short line with anything that looks like a sales trick, e.g. a countdown timer or "only 2 left", or null).

        Page text:
        """;

    [HttpPost]
    public async Task<IActionResult> Read([FromBody] ReadPageRequest request)
    {
        var text = (request.Text ?? "").Trim();
        if (text.Length < 20)
            return BadRequest(new { error = "Paste the text of the product page first." });
        if (text.Length > MaxChars) text = text[..MaxChars];

        if (!GoogleGateway.IsConfigured)
            return StatusCode(503, new { error = "Reading pages is not available right now." });

        var body = JsonSerializer.Serialize(new
        {
            contents = new[] { new { parts = new[] { new { text = Instructions + "\n" + text } } } },
            generationConfig = new { responseMimeType = "application/json", temperature = 0 },
        });

        HttpResponseMessage response;
        try
        {
            response = await GoogleGateway.PostJsonAsync("gemini", GeminiPath, body);
        }
        catch (Exception)
        {
            return StatusCode(503, new { error = "Reading pages is not available right now. Please try again later." });
        }

        var responseText = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            return StatusCode((int)response.StatusCode, new { error = LimitMessage((int)response.StatusCode, responseText) });

        try
        {
            using var doc = JsonDocument.Parse(responseText);
            var answer = doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString() ?? "{}";
            using var fields = JsonDocument.Parse(answer);
            return Ok(fields.RootElement.Clone());
        }
        catch (Exception)
        {
            return StatusCode(502, new { error = "Couldn't read that page text. Try copying the main part of the page again." });
        }
    }

    private static string LimitMessage(int status, string responseText)
    {
        string? code = null;
        try
        {
            using var doc = JsonDocument.Parse(responseText);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                code = c.GetString();
        }
        catch (JsonException) { }

        return code switch
        {
            "out_of_credits" => "The app is out of credits for reading pages. You can still fill in the form by hand.",
            "daily_credit_limit" or "daily_call_limit" or "run_call_limit" => "Page reading reached its limit for today. Try again tomorrow, or fill in the form by hand.",
            _ => "Reading pages is not available right now. Please try again later.",
        };
    }
}
