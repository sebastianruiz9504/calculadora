namespace CotizadorInterno.Web.Models.ExpenseAllocation;

public sealed record ExpenseCenter(string Id, string Code, string Name, string Unit, string Area);
public sealed record ExpenseShare(string Code, decimal Percent, decimal Amount = 0);
public sealed record ExpenseAllocationSnapshot(decimal Base, int Revision, string Status, string Author,
    DateTimeOffset ReviewedAt, string Note, string RuleId, IReadOnlyList<ExpenseShare> Shares);
public sealed record ExpenseAllocationRule(string Id, string ETag, string Name, int? Category, string Nit,
    string Text, DateTimeOffset? From, DateTimeOffset? Until, int Priority, bool Active, IReadOnlyList<ExpenseShare> Shares);
public sealed record ExpenseAllocationCatalog(IReadOnlyList<ExpenseCenter> Centers, IReadOnlyDictionary<int,string> Categories,
    IReadOnlyList<ExpenseAllocationRule> Rules);
public sealed class ExpenseAllocationRow
{
    public string Id { get; set; } = "";
    public string ETag { get; set; } = "";
    public string Number { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Nit { get; set; } = "";
    public string Description { get; set; } = "";
    public int? Category { get; set; }
    public string CategoryName { get; set; } = "";
    public DateTimeOffset? Date { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public decimal Base { get; set; }
    public bool HasBase { get; set; } = true;
    public decimal Total { get; set; }
    public decimal Vat { get; set; }
    public int Revision { get; set; }
    public string Status { get; set; } = "pending";
    public string Reason { get; set; } = "Sin regla de distribución. Define los porcentajes.";
    public string RuleId { get; set; } = "";
    public IReadOnlyList<ExpenseShare> Shares { get; set; } = Array.Empty<ExpenseShare>();
    public ExpenseAllocationSnapshot? Saved { get; set; }
}
public sealed record ExpenseAllocationPage(IReadOnlyList<ExpenseAllocationRow> Items, int Page, int Total, bool HasMore, string? Cookie, DateTimeOffset RefreshedAt);
public sealed class ExpenseAllocationQuery
{
    public string Mode { get; set; } = "week";
    public string? From { get; set; }
    public string? Until { get; set; }
    public string? Search { get; set; }
    public string? Status { get; set; }
    public int? Category { get; set; }
    public int Page { get; set; } = 1;
    public string? Cookie { get; set; }
}
public sealed class ExpenseAllocationSave
{
    public string Id { get; set; } = "";
    public string ETag { get; set; } = "";
    public bool Confirm { get; set; }
    public string Note { get; set; } = "";
    public List<ExpenseShare> Shares { get; set; } = new();
    public ExpenseRuleSave? Rule { get; set; }
}
public sealed class ExpenseRuleSave
{
    public string? Id { get; set; }
    public string? ETag { get; set; }
    public string Name { get; set; } = "";
    public int? Category { get; set; }
    public string Nit { get; set; } = "";
    public string Text { get; set; } = "";
    public string? From { get; set; }
    public string? Until { get; set; }
    public int Priority { get; set; } = 100;
    public bool Active { get; set; } = true;
    public List<ExpenseShare> Shares { get; set; } = new();
}
public sealed class ExpenseAllocationOptions
{
    public bool WeeklyEmailEnabled { get; set; } = true;
    public string FirstMonday { get; set; } = "2026-12-07";
    public string Recipient { get; set; } = "dvargas@digitaltechcolombia.com";
    public string Sender { get; set; } = "cartera@digitaltechcolombia.com";
    public string PublicUrl { get; set; } = "https://calculadora.digitaltechcolombia.com/ExpenseAllocation";
}
