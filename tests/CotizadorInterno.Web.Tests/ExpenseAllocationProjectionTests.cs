using CotizadorInterno.Web.Models.ExpenseAllocation;
using CotizadorInterno.Web.Services;
using Xunit;

namespace CotizadorInterno.Web.Tests;

public class ExpenseAllocationProjectionTests
{
    private static ExpenseAllocationSnapshot Snapshot(string status, params ExpenseShare[] shares) =>
        new(0, 1, status, "Revisor", DateTimeOffset.UtcNow, "", "", shares);

    [Fact]
    public void SubdivisionsAreAddedWithinTheirUnitAndKeepFiveNumericColumns()
    {
        var result = ExpenseAllocationProjection.Build(Snapshot("confirmed",
            new("101-01", 25), new("101-04", 15), new("102-04", 20),
            new("103-01", 10), new("104-03", 20), new("105-05", 10)));
        Assert.Equal(40m, result["cr07a_porcentajecloud"]);
        Assert.Equal(20m, result["cr07a_porcentajecopiers"]);
        Assert.Equal(10m, result["cr07a_porcentajeboris"]);
        Assert.Equal(20m, result["cr07a_porcentajeserviciosprofesionales"]);
        Assert.Equal(10m, result["cr07a_porcentajehardware"]);
        Assert.Equal(ExpenseAllocationProjection.Confirmed, result[ExpenseAllocationProjection.ReviewField]);
        Assert.Equal(100m, ExpenseAllocationProjection.PercentageFields.Values.Sum(field => (decimal)result[field]!));
    }

    [Fact]
    public void NoDistributionIsPendingWithBlankPercentages()
    {
        var result = ExpenseAllocationProjection.Build(null);
        Assert.All(ExpenseAllocationProjection.PercentageFields.Values, field => Assert.Null(result[field]));
        Assert.Equal(ExpenseAllocationProjection.Pending, result[ExpenseAllocationProjection.ReviewField]);
    }

    [Fact]
    public void HistoricalUnitPercentagesRemainVisibleUntilAllSubdivisionsAreChosen()
    {
        var draft=Snapshot("draft",new("101",33.33m),new("101-01",16.67m),new("102",50m));
        var fields=ExpenseAllocationProjection.Build(draft);
        Assert.Equal(50m,fields["cr07a_porcentajecloud"]);
        Assert.Equal(50m,fields["cr07a_porcentajecopiers"]);
        Assert.Equal(0m,fields["cr07a_porcentajeboris"]);
        Assert.Equal(ExpenseAllocationProjection.Draft,fields[ExpenseAllocationProjection.ReviewField]);
        Assert.Throws<InvalidOperationException>(()=>ExpenseAllocationProjection.Build(draft with {Status="confirmed"}));
    }

    [Fact]
    public void PartialDraftKeepsItsActualPercentAndZeroForUnusedUnits()
    {
        var result = ExpenseAllocationProjection.Build(Snapshot("draft", new("101-01", 33.33m), new("101-03", 6.67m)));
        Assert.Equal(40m, result["cr07a_porcentajecloud"]);
        Assert.Equal(0m, result["cr07a_porcentajehardware"]);
        Assert.Equal(ExpenseAllocationProjection.Draft, result[ExpenseAllocationProjection.ReviewField]);
    }

    [Fact]
    public void NewRevisionClearsThePreviousUnitsWithoutUsingMoneyAsThePercentage()
    {
        var first = ExpenseAllocationProjection.Build(Snapshot("confirmed", new ExpenseShare("101-01", 100, 0)));
        var corrected = ExpenseAllocationProjection.Build(Snapshot("confirmed", new ExpenseShare("105-01", 100, -200)));
        Assert.Equal(100m, first["cr07a_porcentajecloud"]);
        Assert.Equal(0m, corrected["cr07a_porcentajecloud"]);
        Assert.Equal(100m, corrected["cr07a_porcentajehardware"]);
    }

    [Fact]
    public void InconsistentSnapshotsCannotBePublishedAsConfirmedPercentages()
    {
        foreach (var snapshot in new[]
        {
            Snapshot("confirmed", new ExpenseShare("101-01", 50)),
            Snapshot("confirmed", new ExpenseShare("106-01", 100)),
            Snapshot("draft", new("101-01", 50), new("101-01", 50)),
            Snapshot("draft", new ExpenseShare("101-01", 100.01m)),
            Snapshot("automatic", new ExpenseShare("101-01", 100))
        })
            Assert.Throws<InvalidOperationException>(() => ExpenseAllocationProjection.Build(snapshot));
    }
}
