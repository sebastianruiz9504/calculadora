using System.Text.Json;
using CotizadorInterno.Web.Services;
using Xunit;

namespace CotizadorInterno.Web.Tests;

public sealed class PortfolioCollectionStageTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 15, 0, 0, TimeSpan.Zero);
    private static object Event(string primary, string included, string kind, string status = "sent", DateTimeOffset? sentAt = null) => new
    {
        cr07a_carteragestionid = Guid.NewGuid().ToString(), cr07a_factura = primary, cr07a_facturas = included,
        cr07a_tipo = kind, cr07a_estado = status, cr07a_enviadoel = sentAt ?? Now
    };
    private static string Json(params object[] entries) => JsonSerializer.Serialize(new { value = entries });

    [Fact]
    public async Task SharedEmailUpdatesEveryIncludedInvoiceUsingLatestConfirmedSend()
    {
        var a = Guid.NewGuid().ToString(); var b = Guid.NewGuid().ToString(); var c = Guid.NewGuid().ToString();
        var stages = await PortfolioCollectionStageReader.LoadAsync([a, b, c], (_, _) => Task.FromResult(Json(
            Event(a, $"{a};{b.ToUpperInvariant()}", "automatic", sentAt: Now.AddDays(-2)),
            Event(b, b, "warning", sentAt: Now.AddDays(-1)),
            Event(a, a, "second", "uncertain"), Event(b, b, "suspension", "sending"),
            Event(c, c, "note", "recorded"), Event(c, c, "issue", "blocked"))), default);
        Assert.Equal("first", stages[a].Kind); Assert.Equal(Now.AddDays(-2), stages[a].SentAt);
        Assert.Equal("warning", stages[b].Kind); Assert.False(stages.ContainsKey(c));
    }

    [Theory]
    [InlineData("first")][InlineData("second")][InlineData("warning")][InlineData("suspension")]
    public async Task ShowsMostRecentSentTemplateRatherThanHighestStage(string kind)
    {
        var id = Guid.NewGuid().ToString();
        var stages = await PortfolioCollectionStageReader.LoadAsync([id], (_, _) => Task.FromResult(Json(
            Event(id, "", "suspension", sentAt: Now.AddDays(-1)), Event(id, "", kind))), default);
        Assert.Equal(kind, stages[id].Kind);
    }

    [Fact]
    public async Task MissingTimestampAndUnknownKindCannotBecomeSentLabels()
    {
        var id = Guid.NewGuid().ToString();
        var missing = new { cr07a_factura = id, cr07a_tipo = "second", cr07a_estado = "sent" };
        var stages = await PortfolioCollectionStageReader.LoadAsync([id], (_, _) => Task.FromResult(Json(missing, Event(id, id, "unknown"))), default);
        Assert.Empty(stages);
    }

    [Fact]
    public async Task OnlyPageInvoicesAreReturnedEvenWhenEmailCoversOtherInvoices()
    {
        var visible = Guid.NewGuid().ToString(); var other = Guid.NewGuid().ToString();
        var calls = new List<string>();
        var stages = await PortfolioCollectionStageReader.LoadAsync([visible], (path, _) =>
        {
            calls.Add(Uri.UnescapeDataString(path));
            return Task.FromResult(Json(Event(other, $"{visible};{other}", "second")));
        }, default);
        Assert.Single(stages); Assert.Equal("second", stages[visible].Kind);
        var query = Assert.Single(calls);
        Assert.Contains("$top=100", query); Assert.Contains("cr07a_estado eq 'sent'", query);
        Assert.Contains(visible, query); Assert.DoesNotContain(other, query);
        Assert.DoesNotContain("cr07a_mensaje", query); Assert.DoesNotContain("cr07a_destinatarios", query);
    }

    [Fact]
    public async Task BusyInvoiceDoesNotLoadItsEntireHistoryToFindRemainingInvoices()
    {
        var a = Guid.NewGuid().ToString(); var b = Guid.NewGuid().ToString();
        var calls = new List<string>();
        var stages = await PortfolioCollectionStageReader.LoadAsync([a, b], (path, _) =>
        {
            calls.Add(Uri.UnescapeDataString(path));
            return Task.FromResult(calls.Count == 1 ? Json(Enumerable.Range(0, 100)
                .Select(i => Event(a, a, "first", sentAt: Now.AddMinutes(-i))).ToArray()) : Json(Event(b, b, "second", sentAt: Now.AddDays(-1))));
        }, default);
        Assert.Equal(2, calls.Count); Assert.DoesNotContain(a, calls[1]); Assert.Contains(b, calls[1]);
        Assert.Equal("first", stages[a].Kind); Assert.Equal("second", stages[b].Kind);
    }

    [Fact]
    public async Task EmptyPageMakesNoQueriesAndLargePageUsesBoundedBatches()
    {
        var calls = new List<string>();
        Task<string> Read(string path, CancellationToken ct) { calls.Add(Uri.UnescapeDataString(path)); return Task.FromResult(Json()); }
        Assert.Empty(await PortfolioCollectionStageReader.LoadAsync([], Read, default)); Assert.Empty(calls);
        var ids = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid().ToString()).ToArray();
        await PortfolioCollectionStageReader.LoadAsync(ids.Concat([ids[0]]), Read, default);
        Assert.Equal(2, calls.Count);
        foreach (var query in calls) Assert.Equal(50, ids.Count(query.Contains));
    }
}
