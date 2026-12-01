using System.Security.Claims;
using System.Xml.Linq;
using CotizadorInterno.Web.Controllers;
using CotizadorInterno.Web.Filters;
using CotizadorInterno.Web.Models;
using CotizadorInterno.Web.Models.ExpenseAllocation;
using CotizadorInterno.Web.Models.Permissions;
using CotizadorInterno.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace CotizadorInterno.Web.Tests;

public class ExpenseAllocationTests
{
    private static readonly ExpenseCenter[] Centers=ExpenseAllocationRules.Units.SelectMany(u=>ExpenseAllocationRules.Areas.Select(a=>new ExpenseCenter(Guid.NewGuid().ToString(),u.Key+"-"+a.Key,u.Value+" · "+a.Value,u.Value,a.Value))).ToArray();
    private static ExpenseAllocationCatalog Catalog(params ExpenseAllocationRule[] rules)=>new(Centers,ExpenseAllocationRules.Categories,rules);
    private static ExpenseAllocationRule Rule(string id="one",int priority=100,int? category=645250010,string nit="",string text="",string code="101-01",DateTimeOffset? from=null,DateTimeOffset? until=null)=>new(id,"W/\"1\"",id,category,nit,text,from,until,priority,true,[new(code,100)]);
    private static ExpenseAllocationRow Row()=>new(){Id=Guid.NewGuid().ToString(),Category=645250010,Nit="900.123.456-7",Description="Renovación Licencias",Base=100000.01m,Date=DateTimeOffset.Parse("2026-12-31T20:00:00-05:00")};

    [Theory]
    [InlineData("100.01")]
    [InlineData("-100.01")]
    [InlineData("0.01")]
    [InlineData("0")]
    public void FiveCentersPreserveEveryCentIncludingNegativeAdjustments(string value)
    {
        var basis=decimal.Parse(value,System.Globalization.CultureInfo.InvariantCulture);
        var shares=ExpenseAllocationRules.Allocate(basis,Enumerable.Range(1,5).Select(i=>new ExpenseShare($"10{i}-03",20)),Centers,true);
        Assert.Equal(5,shares.Count);Assert.Equal(basis,shares.Sum(s=>s.Amount));Assert.All(shares,s=>Assert.Equal(decimal.Round(s.Amount,2),s.Amount));
    }
    [Fact] public void PartialDraftRemainsPartialAndCannotBeConfirmed()
    {
        var shares=new[]{new ExpenseShare("101-01",33.33m)};
        Assert.Equal(333.3m,Assert.Single(ExpenseAllocationRules.Allocate(1000,shares,Centers,false)).Amount);
        Assert.Throws<InvalidOperationException>(()=>ExpenseAllocationRules.Allocate(1000,shares,Centers,true));
    }
    [Fact] public void HistoricalUnitDraftPreservesPercentagesWithoutChoosingASubdivision()
    {
        var shares=ExpenseAllocationRules.Allocate(1932000m,[new("101",43.53m),new("102",56.47m)],Centers,false);
        Assert.Equal(new[]{"101","102"},shares.Select(s=>s.Code));
        Assert.Equal(1932000m,shares.Sum(s=>s.Amount));
        var row=Row();row.Saved=new(row.Base,1,"draft","Migración histórica",DateTimeOffset.UtcNow,"","",shares);
        ExpenseAllocationRules.Propose(row,Catalog(Rule()));
        Assert.Equal("draft",row.Status);Assert.Contains("subdivisiones",row.Reason);Assert.Equal(shares,row.Shares);
        Assert.Contains("subdivisión",Assert.Throws<InvalidOperationException>(()=>ExpenseAllocationRules.Allocate(1932000m,shares,Centers,true)).Message);
    }
    [Fact] public void UnitDraftStillRejectsUnknownOrInactiveUnitsAndCannotBecomeAnAutomaticRule()
    {
        Assert.Throws<InvalidOperationException>(()=>ExpenseAllocationRules.Allocate(100,[new("106",100)],Centers,false));
        Assert.Throws<InvalidOperationException>(()=>ExpenseAllocationRules.Allocate(100,[new("101",100)],Centers.Where(c=>c.Unit!="Cloud"),false));
        var row=Row();ExpenseAllocationRules.Propose(row,Catalog(Rule(code:"101")));Assert.Equal("pending",row.Status);
    }
    [Fact] public void RejectsDuplicatesUnknownCentersAndPercentagesOutsidePrecision()
    {
        foreach(var shares in new ExpenseShare[][]{[new("101-01",50),new("101-01",50)],[new("106-01",100)],[new("101-01",100.01m)],[new("101-01",99.999m)],[new("101-01",-1)]})
            Assert.Throws<InvalidOperationException>(()=>ExpenseAllocationRules.Allocate(10,shares,Centers,true));
    }
    [Fact] public void LicensingWithDifferentProviderDoesNotMatchTrustedProviderRule()
    {
        var row=Row();ExpenseAllocationRules.Propose(row,Catalog(Rule(nit:"999999999")));Assert.Equal("pending",row.Status);Assert.Empty(row.Shares);
    }
    [Fact] public void SpecificProviderRuleWinsBeforeBroadCategoryPriority()
    {
        var row=Row();ExpenseAllocationRules.Propose(row,Catalog(Rule("broad",1,code:"102-01"),Rule("specific",999,nit:"9001234567")));
        Assert.Equal("automatic",row.Status);Assert.Equal("101-01",Assert.Single(row.Shares).Code);
    }
    [Fact] public void EqualSpecificityAndPriorityAreAnExplicitConflict()
    {
        var row=Row();ExpenseAllocationRules.Propose(row,Catalog(Rule("one"),Rule("two",code:"102-01")));Assert.Equal("pending",row.Status);Assert.Contains("varias reglas",row.Reason);
    }
    [Fact] public void ConceptMatchesAccentsAndAlternativesWithinInclusiveEndDate()
    {
        var row=Row();ExpenseAllocationRules.Propose(row,Catalog(Rule(text:"TONER | renovacion",until:ExpenseAllocationRules.DayStart(new(2026,12,31)))));Assert.Equal("automatic",row.Status);
        row=Row();row.Date=row.Date!.Value.AddDays(1);ExpenseAllocationRules.Propose(row,Catalog(Rule(until:ExpenseAllocationRules.DayStart(new(2026,12,31)))));Assert.Equal("pending",row.Status);
    }
    [Fact] public void ConfirmedSnapshotIsNotOverwrittenByNewRulesButBaseChangeNeedsReview()
    {
        var row=Row();row.Saved=new(row.Base,1,"confirmed","Daniel",DateTimeOffset.UtcNow,"","",[new("102-03",100,row.Base)]);
        ExpenseAllocationRules.Propose(row,Catalog(Rule()));Assert.Equal("confirmed",row.Status);Assert.Equal("102-03",Assert.Single(row.Shares).Code);
        row.Base=42;ExpenseAllocationRules.Propose(row,Catalog(Rule()));Assert.Equal("changed",row.Status);Assert.Equal(42,Assert.Single(row.Shares).Amount);
    }
    [Fact] public void MissingBaseNeverLooksLikeAutomaticZeroExpense()
    {
        var row=Row();row.HasBase=false;ExpenseAllocationRules.Propose(row,Catalog(Rule()));Assert.Equal("pending",row.Status);Assert.Empty(row.Shares);Assert.Contains("no tiene valor",row.Reason);
    }
    [Fact] public void DecemberPeriodUsesBogotaAndIncludesEntireLastDay()
    {
        var xml=XElement.Parse(DataverseService.BuildExpenseFetch(new(){Mode="period",From="2026-12-01",Until="2026-12-31"},"2026-12-01T02:00:00Z",DateTimeOffset.UtcNow));
        var conditions=xml.Descendants("condition").Where(c=>(string?)c.Attribute("attribute")=="cr07a_fechaemision").ToArray();
        Assert.Contains(conditions,c=>(string?)c.Attribute("operator")=="ge"&&DateTimeOffset.Parse((string)c.Attribute("value")!).UtcDateTime==new DateTime(2026,12,1,5,0,0));
        Assert.Contains(conditions,c=>(string?)c.Attribute("operator")=="lt"&&DateTimeOffset.Parse((string)c.Attribute("value")!).UtcDateTime==new DateTime(2027,1,1,5,0,0));
        Assert.Equal("25",(string?)xml.Attribute("count"));
    }
    [Fact] public void WeekIncludesAllStatusesForThatWeekAndOnlyPendingOlderIntake()
    {
        var xml=XElement.Parse(DataverseService.BuildExpenseFetch(new(){From="2026-12-09"},"2026-12-01T02:00:00Z",DateTimeOffset.UtcNow));
        var values=xml.Descendants("condition").Select(c=>(string?)c.Attribute("value")).ToArray();
        Assert.Contains("2026-12-07T00:00:00.0000000-05:00",values);Assert.Contains("2026-12-14T00:00:00.0000000-05:00",values);
        Assert.Single(xml.Descendants("condition"),c=>(string?)c.Attribute("attribute")=="cr07a_distribucionestado"&&(string?)c.Attribute("operator")=="ne");
    }
    [Fact] public void SearchCannotInjectFetchXmlOrWildcardAndHistoryHasNoDateFilter()
    {
        var xml=XElement.Parse(DataverseService.BuildExpenseFetch(new(){Mode="history",Search="X%_\"/><condition attribute='statecode'/>"},"2026-12-01T02:00:00Z",DateTimeOffset.UtcNow));
        Assert.Equal(5,xml.Descendants("condition").Count());Assert.Contains("[%][_]&quot;",xml.ToString());
    }
    [Theory]
    [InlineData("2026-11-30T19:00:00Z",null)]
    [InlineData("2026-12-07T18:59:59Z",null)]
    [InlineData("2026-12-07T19:00:00Z","2026-12-07")]
    [InlineData("2026-12-08T22:00:00Z","2026-12-07")]
    [InlineData("2026-12-14T18:59:59Z","2026-12-07")]
    [InlineData("2026-12-14T19:00:00Z","2026-12-14")]
    public void WeeklyScheduleIsMondayAtTwoBogotaAndSupportsRestartCatchup(string now,string? expected)=>Assert.Equal(expected,ExpenseAllocationWeeklyService.DueWeek(DateTimeOffset.Parse(now),new())?.ToString("yyyy-MM-dd"));

    [Fact] public void ModuleRequiresItsExplicitPermissionAndAllMutationsRequireAntiforgery()
    {
        Assert.False(AppModuleAccessPolicy.CanAccess(AppModule.ExpenseAllocation,new CurrentUserInfo()));
        Assert.Equal(645250028,AppModuleCatalog.ExpenseAllocation.OptionValue);
        Assert.NotNull(typeof(ExpenseAllocationController).GetCustomAttributes(typeof(ModuleAuthorizeAttribute),true).SingleOrDefault());
        foreach(var method in new[]{"Save","Rule"})Assert.NotNull(typeof(ExpenseAllocationController).GetMethod(method)!.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute),true).SingleOrDefault());
    }
    [Fact] public async Task DurableClaimPreventsDuplicateWeeklyEmails()
    {
        var repo=new WeeklyRepository();var mail=new RecordingMail();var svc=new ExpenseAllocationWeeklyService(repo,mail,Options.Create(new ExpenseAllocationOptions()),NullLogger<ExpenseAllocationWeeklyService>.Instance);
        await svc.RunAsync(new(2026,12,7),default);await svc.RunAsync(new(2026,12,7),default);
        Assert.Single(mail.Messages);Assert.Equal("sent",repo.State);Assert.Contains("from=2026-11-30",mail.Messages[0].HtmlBody);Assert.Equal("dvargas@digitaltechcolombia.com",Assert.Single(mail.Messages[0].To));
    }
    [Fact] public async Task AmbiguousEmailFailureIsRecordedAndNeverAutomaticallyDuplicated()
    {
        var repo=new WeeklyRepository();var mail=new RecordingMail{Fail=true};var svc=new ExpenseAllocationWeeklyService(repo,mail,Options.Create(new ExpenseAllocationOptions()),NullLogger<ExpenseAllocationWeeklyService>.Instance);
        await svc.RunAsync(new(2026,12,7),default);await svc.RunAsync(new(2026,12,7),default);Assert.Equal("uncertain",repo.State);Assert.Single(mail.Messages);
    }
    private sealed class RecordingMail:IReportesEmailSender
    {
        public bool Fail;public List<ReportesEmailMessage> Messages=[];
        public Task<ReportesEmailSendResult> SendAsync(ReportesEmailMessage message,ClaimsPrincipal user,CancellationToken ct=default){Messages.Add(message);if(Fail)throw new HttpRequestException("Ambiguous acceptance");return Task.FromResult(new ReportesEmailSendResult());}
    }
    private sealed class WeeklyRepository:IExpenseAllocationRepository
    {
        public HashSet<Guid> Claims=[];public string State="";
        public Task<ExpenseAllocationPage> ExpensePageAsync(ExpenseAllocationQuery q,bool refresh,CancellationToken ct)=>Task.FromResult(new ExpenseAllocationPage([],1,12,false,null,DateTimeOffset.UtcNow));
        public Task<bool> ClaimExpenseEmailAsync(Guid id,string json,CancellationToken ct)=>Task.FromResult(Claims.Add(id));
        public Task CompleteExpenseEmailAsync(Guid id,string state,CancellationToken ct){State=state;return Task.CompletedTask;}
        public Task<ExpenseAllocationCatalog> ExpenseCatalogAsync(bool refresh,CancellationToken ct)=>throw new NotImplementedException();
        public Task<IReadOnlyList<ExpenseAllocationRow>> SaveExpenseAllocationsAsync(IReadOnlyList<ExpenseAllocationSave> commands,string author,CancellationToken ct)=>throw new NotImplementedException();
        public Task<object> ExpenseHistoryAsync(Guid id,CancellationToken ct)=>throw new NotImplementedException();
        public Task<ExpenseAllocationCatalog> SaveExpenseRuleAsync(ExpenseRuleSave rule,string author,CancellationToken ct)=>throw new NotImplementedException();
    }
}
