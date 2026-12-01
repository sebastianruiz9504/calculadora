using System.Globalization;
using System.Text;
using CotizadorInterno.Web.Models.ExpenseAllocation;

namespace CotizadorInterno.Web.Services;

public static class ExpenseAllocationRules
{
    public const int ModuleOption = 645250028;
    public static readonly IReadOnlyDictionary<string,string> Units = new Dictionary<string,string> {
        ["101"]="Cloud", ["102"]="Copiers", ["103"]="Boris", ["104"]="Servicios Profesionales", ["105"]="Hardware" };
    public static readonly IReadOnlyDictionary<string,string> Areas = new Dictionary<string,string> {
        ["00"]="Ventas",["01"]="Tecnología",["02"]="Comercial",["03"]="Administración y Finanzas",["04"]="Soporte",["05"]="Marketing",["06"]="Business Development" };
    public static readonly IReadOnlyDictionary<int,string> Categories = new Dictionary<int,string> {
        [645250002]="Nómina", [645250003]="Gastos de viaje y transporte", [645250005]="Marketing",[645250006]="Gastos de oficina",
        [645250007]="Impuestos", [645250009]="Equipos y suministros clientes", [645250010]="Licenciamiento",[645250011]="Suscripciones tecnológicas",
        [645250014]="Propiedad, planta y equipo", [645250015]="Servicio Técnico",[645250016]="Arriendos y bodegaje",
        [645250017]="Depreciación",[645250018]="Servicios públicos",[645250019]="Gastos financieros" };

    public static string Normalize(string? text) => new string((text??"").Normalize(NormalizationForm.FormD).Where(c=>CharUnicodeInfo.GetUnicodeCategory(c)!=UnicodeCategory.NonSpacingMark).ToArray()).ToUpperInvariant().Trim();
    public static string Nit(string? text) => new((text??"").Where(char.IsDigit).ToArray());
    public static DateTimeOffset Bogota(DateTimeOffset utc) => utc.ToOffset(TimeSpan.FromHours(-5));
    public static DateOnly Monday(DateTimeOffset utc) { var day=DateOnly.FromDateTime(Bogota(utc).DateTime);return day.AddDays(-(((int)day.DayOfWeek+6)%7)); }
    public static DateTimeOffset DayStart(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue),TimeSpan.FromHours(-5));

    public static bool IsUnitOnly(string? code) => code is not null && Units.ContainsKey(code);

    public static IReadOnlyList<ExpenseShare> Allocate(decimal basis, IEnumerable<ExpenseShare> requested, IEnumerable<ExpenseCenter> centers, bool confirm)
    {
        var list=requested.ToList();var valid=centers.Select(c=>c.Code).ToHashSet();
        if(list.Count>35 || list.Any(s=>s is null || (!valid.Contains(s.Code) && !(IsUnitOnly(s.Code) && centers.Any(c=>c.Code.StartsWith(s.Code+"-",StringComparison.Ordinal))))))throw new InvalidOperationException("Selecciona un centro y una subdivisión válidos.");
        if(confirm && list.Any(s=>IsUnitOnly(s.Code)))throw new InvalidOperationException("Selecciona la subdivisión de cada centro antes de enviar la revisión.");
        if(list.Select(s=>s.Code).Distinct().Count()!=list.Count)throw new InvalidOperationException("Cada centro y subdivisión debe aparecer una sola vez.");
        if(list.Any(s=>s.Percent<0 || s.Percent>100 || decimal.Round(s.Percent,2)!=s.Percent))throw new InvalidOperationException("Usa porcentajes de 0 a 100 con máximo dos decimales.");
        list=list.Where(s=>s.Percent>0).ToList();var sum=list.Sum(s=>s.Percent);
        if(sum>100 || (confirm && sum!=100))throw new InvalidOperationException("La distribución debe sumar exactamente 100 % para enviarse.");
        var target=decimal.Round(basis*sum/100,2,MidpointRounding.AwayFromZero);
        var result=list.Select(s=>s with {Amount=decimal.Round(basis*s.Percent/100,2,MidpointRounding.AwayFromZero)}).ToList();
        if(result.Count>0) {var largest=result.Select((s,i)=>(s.Percent,i)).OrderByDescending(x=>x.Percent).ThenBy(x=>x.i).First().i;result[largest]=result[largest] with {Amount=result[largest].Amount+target-result.Sum(s=>s.Amount)};}
        return result;
    }

    public static void Propose(ExpenseAllocationRow row, ExpenseAllocationCatalog catalog)
    {
        if(!row.HasBase) {row.Status="pending";row.Reason="El gasto no tiene valor antes de IVA. Completa el dato de origen antes de distribuirlo.";return;}
        if(row.Saved is { } saved) {
            row.Shares=saved.Shares;row.RuleId=saved.RuleId;
            if(saved.Base!=row.Base) {row.Status="changed";row.Reason="La base del gasto cambió. Revisa y vuelve a enviar la distribución.";try {row.Shares=Allocate(row.Base,saved.Shares,catalog.Centers,false);}catch(InvalidOperationException){row.Shares=[];row.Reason="El reparto anterior contiene un centro inactivo. Selecciona los centros actuales.";}}
            else {row.Status=saved.Status;row.Reason=saved.Status=="confirmed"?$"Revisado por {saved.Author}":saved.Shares.Any(s=>IsUnitOnly(s.Code))?"Porcentajes guardados por centro. Selecciona las subdivisiones antes de enviar la revisión.":"Borrador guardado. Falta enviar la revisión.";}
            return;
        }
        if(row.Category is null) {row.Reason="Asigna una categoría al gasto antes de crear una regla.";return;}
        var when=row.Date??row.CreatedAt;
        var matches=catalog.Rules.Where(r=>r.Active && (!r.Category.HasValue||r.Category==row.Category)
            && (r.Nit.Length==0||Nit(row.Nit)==Nit(r.Nit))
            && (r.Text.Length==0||r.Text.Split('|',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Any(t=>Normalize(row.Description).Contains(Normalize(t))))
            && (!r.From.HasValue||when>=r.From) && (!r.Until.HasValue||when<r.Until.Value.AddDays(1)))
            .Select(r=>(rule:r,specificity:(r.Category.HasValue?1:0)+(r.Nit.Length>0?4:0)+(r.Text.Length>0?2:0)))
            .OrderByDescending(r=>r.specificity).ThenBy(r=>r.rule.Priority).ToList();
        if(matches.Count==0)return;
        var best=matches[0];
        if(matches.Count(r=>r.specificity==best.specificity&&r.rule.Priority==best.rule.Priority)>1) {row.Reason="Coinciden varias reglas con la misma prioridad. Revisa el reparto.";return;}
        try {row.Shares=Allocate(row.Base,best.rule.Shares,catalog.Centers,true);row.Status="automatic";row.RuleId=best.rule.Id;row.Reason=best.rule.Name;}
        catch(InvalidOperationException){row.Reason="La regla contiene un reparto incompleto o un centro inactivo.";}
    }
}
