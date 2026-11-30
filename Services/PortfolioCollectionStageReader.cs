using System.Text.Json;
using CotizadorInterno.Web.Models.Dashboard;

namespace CotizadorInterno.Web.Services;

public static class PortfolioCollectionStageReader
{
    private const int EventLimit = 100;
    private static readonly string[] SentKinds = ["automatic", "first", "second", "warning", "suspension"];

    public static async Task<IReadOnlyDictionary<string, CollectionStage>> LoadAsync(
        IEnumerable<string> invoiceIds, Func<string, CancellationToken, Task<string>> readJson, CancellationToken ct)
    {
        var result = new Dictionary<string, CollectionStage>(StringComparer.OrdinalIgnoreCase);
        foreach (var batch in invoiceIds.Select(id => Guid.Parse(id).ToString("D")).Distinct().Chunk(50))
        {
            var remaining = batch.ToHashSet(StringComparer.OrdinalIgnoreCase);
            while (remaining.Count > 0)
            {
                // Only the visible page, only confirmed sends, and no message bodies or recipients.
                var filter = "cr07a_estado eq 'sent' and cr07a_enviadoel ne null and ("
                    + string.Join(" or ", SentKinds.Select(kind => $"cr07a_tipo eq '{kind}'")) + ") and ("
                    + string.Join(" or ", remaining.Select(id => $"cr07a_factura eq '{id}' or contains(cr07a_facturas,'{id}')")) + ")";
                var path = "/api/data/v9.2/cr07a_carteragestions?$select=cr07a_carteragestionid,cr07a_factura,cr07a_facturas,cr07a_tipo,cr07a_estado,cr07a_enviadoel"
                    + $"&$top={EventLimit}&$orderby=cr07a_enviadoel desc,cr07a_carteragestionid desc&$filter={Uri.EscapeDataString(filter)}";
                using var doc = JsonDocument.Parse(await readJson(path, ct));
                var events = doc.RootElement.GetProperty("value").EnumerateArray().ToArray();
                var before = remaining.Count;
                foreach (var entry in events.OrderByDescending(e => DateTimeOffset.TryParse(Text(e, "cr07a_enviadoel"), out var date) ? date : DateTimeOffset.MinValue)
                    .ThenByDescending(e => Text(e, "cr07a_carteragestionid"), StringComparer.Ordinal))
                {
                    var kind = Text(entry, "cr07a_tipo");
                    if (Text(entry, "cr07a_estado") != "sent" || !SentKinds.Contains(kind)
                        || !DateTimeOffset.TryParse(Text(entry, "cr07a_enviadoel"), out var sentAt)) continue;
                    var included = (Text(entry, "cr07a_factura") + ";" + Text(entry, "cr07a_facturas"))
                        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var value in included)
                    {
                        if (!Guid.TryParse(value, out var invoiceId)) continue;
                        var id = invoiceId.ToString("D");
                        if (remaining.Remove(id)) result[id] = new(kind == "automatic" ? "first" : kind, sentAt);
                    }
                }
                if (events.Length < EventLimit) break;
                if (remaining.Count == before) throw new InvalidOperationException("No fue posible leer el seguimiento de las facturas. Actualiza la tabla.");
                // A busy invoice must not force us to download its entire history. The next
                // bounded query excludes every invoice whose latest send is already known.
            }
        }
        return result;
    }

    private static string Text(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
