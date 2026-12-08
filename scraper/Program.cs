// OneDayOnly deal tracker.
//
// Reads the pages listed in pages.txt, pulls every deal out of each page's
// embedded __NEXT_DATA__ JSON, and writes three things under data/:
//
//   latest.json        today's deals, with price history attached (the web page reads this)
//   history.json       one small record per product/option: first seen, lowest price, etc.
//   daily/DATE.csv     the day's raw rows, for anyone who wants to dig in a spreadsheet
//
// Run from the repository root:   dotnet run --project scraper

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

var root = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
var pagesFile = Path.Combine(root, "pages.txt");
var dataDir = Path.Combine(root, "data");
var dailyDir = Path.Combine(dataDir, "daily");

if (!File.Exists(pagesFile))
{
    Console.Error.WriteLine($"pages.txt not found in {root}. Run this from the repository root.");
    return 1;
}

// South Africa has no daylight saving, so UTC+2 is always right.
// ODO_TODAY lets a test pretend it is a different day.
var today = Environment.GetEnvironmentVariable("ODO_TODAY")
            ?? DateTime.UtcNow.AddHours(2).ToString("yyyy-MM-dd");

using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
http.DefaultRequestHeaders.UserAgent.ParseAdd(
    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) personal-price-tracker");

var deals = new List<Deal>();
var seenIds = new HashSet<string>();
var pageNames = new List<string>();

foreach (var line in File.ReadAllLines(pagesFile))
{
    var trimmed = line.Trim();
    if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;

    var bar = trimmed.IndexOf('|');
    if (bar < 0)
    {
        Console.Error.WriteLine($"Skipping line without a '|': {trimmed}");
        continue;
    }
    var label = trimmed[..bar].Trim();
    var address = trimmed[(bar + 1)..].Trim();

    try
    {
        var before = deals.Count;
        var html = await Load(address);
        var match = Regex.Match(
            html,
            "<script id=\"__NEXT_DATA__\"[^>]*>(.*?)</script>",
            RegexOptions.Singleline);
        if (!match.Success)
        {
            Console.Error.WriteLine($"[{label}] no __NEXT_DATA__ found - page structure may have changed.");
            continue;
        }

        using var doc = JsonDocument.Parse(match.Groups[1].Value);
        var pageProps = doc.RootElement.GetProperty("props").GetProperty("pageProps");
        Walk(pageProps, label);
        if (label == "Today") FindLinks(doc.RootElement, "$"); // TEMP-DIAG
        if (!pageNames.Contains(label)) pageNames.Add(label);
        Console.WriteLine($"[{label}] {deals.Count - before} deals");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[{label}] failed: {ex.Message}");
    }
}

if (deals.Count == 0)
{
    // Leave yesterday's files alone rather than publishing an empty page.
    Console.Error.WriteLine("No deals found on any page. Nothing written.");
    return 1;
}

Directory.CreateDirectory(dailyDir);

var jsonOptions = new JsonSerializerOptions
{
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};

// ---- price history -------------------------------------------------------

var historyPath = Path.Combine(dataDir, "history.json");
var history = File.Exists(historyPath)
    ? JsonSerializer.Deserialize<Dictionary<string, Hist>>(File.ReadAllText(historyPath), jsonOptions)
      ?? new Dictionary<string, Hist>()
    : new Dictionary<string, Hist>();

foreach (var deal in deals)
{
    var sku = BaseSku(deal.Sku);
    deal.H = Track($"{sku}::", deal.Price);
    foreach (var option in deal.Options)
    {
        option.H = Track($"{sku}::{StripPrice(option.Label)}", option.Price);
    }
}

// ---- prices found at other shops ------------------------------------------
// data/market.json is filled in by hand or by a separate price check. Each
// entry is keyed by product code and is ignored once it is 30 days old.

var marketPath = Path.Combine(dataDir, "market.json");
if (File.Exists(marketPath))
{
    var market = JsonSerializer.Deserialize<Dictionary<string, Market>>(File.ReadAllText(marketPath), jsonOptions)
                 ?? new Dictionary<string, Market>();
    var cutoff = DateTime.Parse(today, CultureInfo.InvariantCulture).AddDays(-30).ToString("yyyy-MM-dd");
    var matched = 0;
    foreach (var deal in deals)
    {
        if (market.TryGetValue(BaseSku(deal.Sku), out var m) &&
            string.CompareOrdinal(m.Checked, cutoff) >= 0)
        {
            deal.M = m;
            matched++;
        }
    }
    Console.WriteLine($"{matched} deals have a price from another shop.");
}

var trackingSince = history.Values.Select(h => h.First).DefaultIfEmpty(today).Min()!;

File.WriteAllText(historyPath, JsonSerializer.Serialize(history, jsonOptions), new UTF8Encoding(false));

// ---- today's deals for the web page --------------------------------------

var latest = new Latest
{
    Date = today,
    Generated = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
    TrackingSince = trackingSince,
    Pages = pageNames,
    Deals = deals
};
File.WriteAllText(
    Path.Combine(dataDir, "latest.json"),
    JsonSerializer.Serialize(latest, jsonOptions),
    new UTF8Encoding(false));

// ---- raw rows for spreadsheets --------------------------------------------

var csv = new StringBuilder();
csv.AppendLine("date,section,realId,slug,sku,brand,name,category,option,price,retailPrice,savingPercent,soldOut,bestSeller,url");
foreach (var d in deals)
{
    void Row(string option, decimal price, bool soldOut) =>
        csv.AppendLine(string.Join(",", new[]
        {
            today, d.Section, d.Id, d.Slug, d.Sku, d.Brand, d.Name, d.Category, option,
            Num(price), Num(d.Retail), d.Saving?.ToString(CultureInfo.InvariantCulture) ?? "",
            soldOut ? "true" : "false", d.BestSeller ? "true" : "false", d.Url
        }.Select(Csv)));

    if (d.Options.Count == 0) Row("", d.Price, d.SoldOut);
    else foreach (var o in d.Options) Row(o.Label, o.Price, o.SoldOut);
}
// UTF-8 with a byte-order mark so Excel shows accented names correctly.
File.WriteAllText(Path.Combine(dailyDir, $"{today}.csv"), csv.ToString(), new UTF8Encoding(true));

Console.WriteLine($"{deals.Count} deals written for {today} (tracking since {trackingSince}).");
return 0;

// ===========================================================================

async Task<string> Load(string address)
{
    // A plain file path is allowed so the scraper can be tested offline.
    if (!address.StartsWith("http", StringComparison.OrdinalIgnoreCase))
    {
        return await File.ReadAllTextAsync(Path.IsPathRooted(address) ? address : Path.Combine(root, address), Encoding.UTF8);
    }
    // Decode as UTF-8 explicitly so accented names (Café, Vilafonté) survive.
    return Encoding.UTF8.GetString(await http.GetByteArrayAsync(address));
}

// TEMP-DIAG: print short strings that look like the Extra Time / Clearance links.
void FindLinks(JsonElement el, string path)
{
    if (path.Contains(".items[") && path.Contains("props.pageProps.homePage")) return;
    switch (el.ValueKind)
    {
        case JsonValueKind.Object:
            foreach (var p in el.EnumerateObject()) FindLinks(p.Value, path + "." + p.Name);
            break;
        case JsonValueKind.Array:
            var i = 0;
            foreach (var c in el.EnumerateArray()) FindLinks(c, $"{path}[{i++}]");
            break;
        case JsonValueKind.String:
            var v = el.GetString() ?? "";
            if (v.Length < 200 && Regex.IsMatch(v, "extra|clearance|essential", RegexOptions.IgnoreCase))
                Console.WriteLine($"DIAG {path} = {v}");
            break;
    }
}

// Deals sit at different depths depending on the section type (hero, grids,
// brand shops), so search the whole tree for anything shaped like a product.
void Walk(JsonElement el, string section)
{
    if (el.ValueKind == JsonValueKind.Array)
    {
        foreach (var child in el.EnumerateArray()) Walk(child, section);
        return;
    }
    if (el.ValueKind != JsonValueKind.Object) return;

    if (IsProduct(el))
    {
        AddProduct(el, section);
        return;
    }
    foreach (var prop in el.EnumerateObject()) Walk(prop.Value, section);
}

bool IsProduct(JsonElement el) =>
    el.TryGetProperty("sku", out _) &&
    el.TryGetProperty("retailPrice", out _) &&
    el.TryGetProperty("price", out var p) && p.ValueKind == JsonValueKind.Object;

void AddProduct(JsonElement p, string section)
{
    var slug = Str(p, "id");
    var realId = Str(p, "realId");
    var key = realId != "" ? realId : slug;
    if (!seenIds.Add(key)) return;

    var basePrice = Money(p, "price");
    if (basePrice is null) return;

    var deal = new Deal
    {
        Section = section,
        Id = key,
        Slug = slug,
        Sku = Str(p, "sku") is { Length: > 0 } sku ? sku : key,
        Brand = Str(p, "brand"),
        Name = Str(p, "name"),
        Price = basePrice.Value,
        Retail = Money(p, "retailPrice") ?? 0,
        SoldOut = Str(p, "isSoldOut") == "true",
        BestSeller = Str(p, "isBestSeller") == "true",
        Url = $"https://www.onedayonly.co.za/products/{slug}"
    };

    if (p.TryGetProperty("topLevelCategories", out var cats) &&
        cats.ValueKind == JsonValueKind.Array && cats.GetArrayLength() > 0)
    {
        deal.Category = Str(cats[0], "name");
    }

    if (p.TryGetProperty("saving", out var s) && s.ValueKind == JsonValueKind.Object &&
        int.TryParse(Str(s, "percent"), out var percent))
    {
        deal.Saving = percent;
    }

    if (p.TryGetProperty("image", out var img) && img.ValueKind == JsonValueKind.Object)
    {
        var imageUrl = Str(img, "url");
        if (imageUrl != "") deal.Image = imageUrl;
    }

    // Each deal says which day(s) it is live for, e.g. "2026-12-07 00:00:00".
    // (The date at the end of the slug is when the listing was prepared, not when it went live.)
    if (p.TryGetProperty("dealTypes", out var types) && types.ValueKind == JsonValueKind.Array)
    {
        deal.Types = types.EnumerateArray()
            .Where(t => t.ValueKind == JsonValueKind.String)
            .Select(t => t.GetString()!)
            .ToList();
    }

    deal.ActiveFrom = DatePart(Str(p, "activeFromDate"));
    deal.ActiveTo = DatePart(Str(p, "activeToDate"));

    var seenOptions = new HashSet<string>();
    if (p.TryGetProperty("customizableOptions", out var opts) &&
        opts.ValueKind == JsonValueKind.Array)
    {
        foreach (var opt in opts.EnumerateArray())
        {
            if (!opt.TryGetProperty("values", out var values) ||
                values.ValueKind != JsonValueKind.Array) continue;

            var group = new List<Option>();
            foreach (var v in values.EnumerateArray())
            {
                var price = basePrice.Value;
                if (v.TryGetProperty("price", out var vp) && vp.ValueKind == JsonValueKind.Object)
                {
                    price = Money(vp, "fixed") ?? price;
                }
                group.Add(new Option
                {
                    Label = $"{Str(opt, "label").Trim()}: {Str(v, "label")}",
                    Price = price,
                    SoldOut = Str(v, "isSoldOut") == "true"
                });
            }

            // Only keep option groups that change the price (e.g. 36L vs 45L).
            // Plain sizes and colours add hundreds of rows and no price information.
            if (group.Select(g => g.Price).Distinct().Count() < 2) continue;

            foreach (var g in group)
            {
                if (seenOptions.Add($"{g.Label}|{g.Price}")) deal.Options.Add(g);
            }
        }
    }

    deals.Add(deal);
}

// Records today's price against a product or option and returns its history.
Hist Track(string key, decimal price)
{
    if (!history.TryGetValue(key, out var h))
    {
        h = new Hist { First = today, Last = today, Days = 1, Min = price, MinDate = today, Cur = price };
        history[key] = h;
        return h;
    }

    if (h.Last != today)
    {
        // A new day: yesterday's price becomes "previous".
        h.Prev = h.Cur;
        h.PrevDate = h.Last;
        h.Last = today;
        h.Days++;
    }
    h.Cur = price;

    if (price < h.Min)
    {
        h.Min = price;
        h.MinDate = today;
    }
    return h;
}

// "ANL-COMBO|3" -> "ANL-COMBO". The number after the bar is not part of the
// product code, so it is dropped to keep one product under one key.
static string BaseSku(string sku) => Regex.Replace(sku, @"\|\d+$", "");

// "Option: 45L Cooler Box (R829)" -> "Option: 45L Cooler Box", so the history
// key stays the same when the price in the label changes.
static string StripPrice(string label) =>
    Regex.Replace(label, @"\s*\(R[\d\s,.]+\)\s*$", "");

// Reads { "<name>": { "value": 9999, ... } }.
static decimal? Money(JsonElement el, string name)
{
    if (el.ValueKind != JsonValueKind.Object ||
        !el.TryGetProperty(name, out var m) || m.ValueKind != JsonValueKind.Object ||
        !m.TryGetProperty("value", out var v) || v.ValueKind != JsonValueKind.Number)
    {
        return null;
    }
    return v.GetDecimal();
}

static string Str(JsonElement el, string name)
{
    if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return "";
    return v.ValueKind switch
    {
        JsonValueKind.String => v.GetString() ?? "",
        JsonValueKind.Number => v.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => ""
    };
}

// "2026-12-07 00:00:00" -> "2026-12-07"; anything else -> null.
static string? DatePart(string value) =>
    Regex.IsMatch(value, @"^\d{4}-\d{2}-\d{2}") ? value[..10] : null;

static string Num(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

static string Csv(string value) =>
    value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0
        ? "\"" + value.Replace("\"", "\"\"") + "\""
        : value;

// ===========================================================================

class Latest
{
    public string Date { get; set; } = "";
    public string Generated { get; set; } = "";
    public string TrackingSince { get; set; } = "";
    public List<string> Pages { get; set; } = new();
    public List<Deal> Deals { get; set; } = new();
}

class Deal
{
    public string Section { get; set; } = "";
    public string Id { get; set; } = "";
    public string Slug { get; set; } = "";
    public string Sku { get; set; } = "";
    public string Brand { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public decimal Price { get; set; }
    public decimal Retail { get; set; }
    public int? Saving { get; set; }
    public bool SoldOut { get; set; }
    public bool BestSeller { get; set; }
    public List<string>? Types { get; set; }  // OneDayOnly's own deal-type codes
    public string? ActiveFrom { get; set; }   // first day the deal is live
    public string? ActiveTo { get; set; }     // last day the deal is live
    public string? Image { get; set; }
    public string Url { get; set; } = "";
    public List<Option> Options { get; set; } = new();
    public Hist? H { get; set; }
    public Market? M { get; set; }
}

class Market
{
    public decimal Price { get; set; }          // cheapest price found at another shop
    public string Shop { get; set; } = "";
    public string? Url { get; set; }
    public string Checked { get; set; } = "";   // the day it was checked, yyyy-MM-dd
    public string? Note { get; set; }           // anything the buyer should know
    public string? Grade { get; set; }          // optional: force a rating, a to e
}

class Option
{
    public string Label { get; set; } = "";
    public decimal Price { get; set; }
    public bool SoldOut { get; set; }
    public Hist? H { get; set; }
}

class Hist
{
    public string First { get; set; } = "";     // first day we saw it
    public string Last { get; set; } = "";      // most recent day we saw it
    public int Days { get; set; }               // number of days seen
    public decimal Min { get; set; }            // lowest price seen
    public string MinDate { get; set; } = "";   // when the lowest price was first seen
    public decimal Cur { get; set; }            // latest price
    public decimal? Prev { get; set; }          // price on the previous day seen
    public string? PrevDate { get; set; }
}
