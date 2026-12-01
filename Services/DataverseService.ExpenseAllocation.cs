using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CotizadorInterno.Web.Models.ExpenseAllocation;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Identity.Client;
using System.Security.Cryptography;

namespace CotizadorInterno.Web.Services;

public interface IExpenseAllocationRepository
{
    Task<ExpenseAllocationCatalog> ExpenseCatalogAsync(bool refresh, CancellationToken ct);
    Task<ExpenseAllocationPage> ExpensePageAsync(ExpenseAllocationQuery query, bool refresh, CancellationToken ct);
    Task<IReadOnlyList<ExpenseAllocationRow>> SaveExpenseAllocationsAsync(IReadOnlyList<ExpenseAllocationSave> commands, string author, CancellationToken ct);
    Task<object> ExpenseHistoryAsync(Guid id, CancellationToken ct);
    Task<ExpenseAllocationCatalog> SaveExpenseRuleAsync(ExpenseRuleSave rule, string author, CancellationToken ct);
    Task<bool> ClaimExpenseEmailAsync(Guid id, string json, CancellationToken ct);
    Task CompleteExpenseEmailAsync(Guid id, string state, CancellationToken ct);
}

public sealed partial class DataverseService : IExpenseAllocationRepository
{
    private const string ExpenseSet="/api/data/v9.2/cr07a_gastodelaempresas";
    private const string ExpenseRuleSet="/api/data/v9.2/cr07a_gastoreglas";
    private const string ExpenseRevisionSet="/api/data/v9.2/cr07a_gastorevisions";
    private const string ExpenseLineSet="/api/data/v9.2/cr07a_gastodistribucions";
    private static readonly SemaphoreSlim ExpenseCatalogGate=new(1,1);
    private static long ExpenseCacheRevision;
    private static readonly JsonSerializerOptions ExpenseJson=new(JsonSerializerDefaults.Web);
    private static readonly string[] ExpenseFields=["cr07a_gastodelaempresaid","cr07a_folio","cr07a_prefijo","cr07a_nombreemisor","cr07a_nitemisor","cr07a_descripcion","cr07a_categoria","cr07a_fechaemision","createdon","cr07a_totalantesdeiva","cr07a_total","cr07a_iva","cr07a_distribucionestado","cr07a_distribucionrevision","cr07a_distribucionjson"];
    private string ExpenseCatalogKey => "expense-catalog:v1:"+_dataverseBaseUrl;
    private static string ES(JsonElement e,string key)=>e.TryGetProperty(key,out var v)&&v.ValueKind is not JsonValueKind.Null?v.ToString():"";
    private static decimal ED(JsonElement e,string key)=>decimal.TryParse(ES(e,key),NumberStyles.Any,CultureInfo.InvariantCulture,out var d)?d:0;
    private static DateTimeOffset? ET(JsonElement e,string key)=>DateTimeOffset.TryParse(ES(e,key),CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var d)?d:null;
    private static T? EJ<T>(string text)=>string.IsNullOrWhiteSpace(text)?default:JsonSerializer.Deserialize<T>(text,ExpenseJson);

    // Reuse MSAL's application-token cache for this module. Catalog/page cache keys
    // are organization-scoped; no delegated token or user-specific result is shared.
    private async Task<HttpResponseMessage> ExpenseResponseAsync(string path,string method,CancellationToken ct,HttpContent? body=null,Action<HttpRequestMessage>? customize=null)
    {
        if(string.IsNullOrWhiteSpace(_dataverseClientSecret))throw new InvalidOperationException("No está configurado el acceso de la calculadora a Dataverse.");
        var key=$"expense-auth:{_dataverseAppTenantId}:{_dataverseAppClientId}:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_dataverseClientSecret)));
        var app=_memoryCache.GetOrCreate<IConfidentialClientApplication>(key,entry=>{
            entry.SlidingExpiration=TimeSpan.FromHours(6);
            return ConfidentialClientApplicationBuilder.Create(_dataverseAppClientId).WithClientSecret(_dataverseClientSecret).WithAuthority(_azureAuthorityInstance.TrimEnd('/')+"/"+_dataverseAppTenantId).Build();
        })!;
        var token=await app.AcquireTokenForClient([_dataverseBaseUrl+"/.default"]).ExecuteAsync(ct);
        using var request=new HttpRequestMessage(new HttpMethod(method),BuildDataverseAppUri(path));
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("OData-Version","4.0");request.Content=body;customize?.Invoke(request);
        return await _httpClientFactory.CreateClient().SendAsync(request,ct);
    }
    private async Task<string> ExpenseGetAsync(string path,CancellationToken ct,Action<HttpRequestMessage>? customize=null)
    {
        using var response=await ExpenseResponseAsync(path,"GET",ct,customize:customize);
        var json=await response.Content.ReadAsStringAsync(ct);
        if(!response.IsSuccessStatusCode){_logger.LogError("Expense read failed {Status}: {Body}",response.StatusCode,json);throw new InvalidOperationException("No fue posible consultar los gastos. Actualiza para reintentar.");}
        return json;
    }
    private async Task<List<JsonElement>> ExpenseEntitiesAsync(string path,CancellationToken ct)
    {
        var rows=new List<JsonElement>();string? next=path;
        for(var page=0;next is not null;page++) {
            if(page>=50)throw new InvalidOperationException("El catálogo excede el límite de consulta.");
            using var doc=JsonDocument.Parse(await ExpenseGetAsync(next,ct));
            rows.AddRange(doc.RootElement.GetProperty("value").EnumerateArray().Select(e=>e.Clone()));
            next=doc.RootElement.TryGetProperty("@odata.nextLink",out var link)?link.GetString():null;
        }
        return rows;
    }

    public async Task<ExpenseAllocationCatalog> ExpenseCatalogAsync(bool refresh,CancellationToken ct)
    {
        if(!refresh&&_memoryCache.TryGetValue<ExpenseAllocationCatalog>(ExpenseCatalogKey,out var cached))return cached!;
        await ExpenseCatalogGate.WaitAsync(ct);
        try {
            if(!refresh&&_memoryCache.TryGetValue<ExpenseAllocationCatalog>(ExpenseCatalogKey,out cached))return cached!;
            var centerTask=ExpenseEntitiesAsync("/api/data/v9.2/cr07a_centrosdecosto?$select=cr07a_centrodecostoid,cr07a_codigo,cr07a_name&$filter=statecode eq 0&$orderby=cr07a_codigo",ct);
            var ruleTask=ExpenseEntitiesAsync(ExpenseRuleSet+"?$select=cr07a_gastoreglaid,cr07a_name,cr07a_categoria,cr07a_nit,cr07a_texto,cr07a_desde,cr07a_hasta,cr07a_prioridad,cr07a_json,statecode&$orderby=cr07a_name",ct);
            await Task.WhenAll(centerTask,ruleTask);
            var centers=(await centerTask).Where(e=>Regex.IsMatch(ES(e,"cr07a_codigo"),"^10[1-5]-0[0-6]$")).Select(e=>{
                var code=ES(e,"cr07a_codigo");var unit=ExpenseAllocationRules.Units[code[..3]];var area=ExpenseAllocationRules.Areas[code[4..]];
                return new ExpenseCenter(ES(e,"cr07a_centrodecostoid"),code,$"{unit} · {area}",unit,area);
            }).ToArray();
            var rules=(await ruleTask).Select(e=>new ExpenseAllocationRule(ES(e,"cr07a_gastoreglaid"),ES(e,"@odata.etag"),ES(e,"cr07a_name"),int.TryParse(ES(e,"cr07a_categoria"),out var cat)?cat:null,ES(e,"cr07a_nit"),ES(e,"cr07a_texto"),ET(e,"cr07a_desde"),ET(e,"cr07a_hasta"),(int)ED(e,"cr07a_prioridad"),ED(e,"statecode")==0,EJ<List<ExpenseShare>>(ES(e,"cr07a_json"))??[])).ToArray();
            var catalog=new ExpenseAllocationCatalog(centers,ExpenseAllocationRules.Categories,rules);
            _memoryCache.Set(ExpenseCatalogKey,catalog,TimeSpan.FromSeconds(60));return catalog;
        } finally {ExpenseCatalogGate.Release();}
    }

    public static string BuildExpenseFetch(ExpenseAllocationQuery q,string backlogFrom,DateTimeOffset now)
    {
        if(q.Mode is not ("week" or "history" or "period"))throw new InvalidOperationException("Selecciona semana, histórico o período.");
        if(q.Status is not (null or "" or "pending" or "confirmed"))throw new InvalidOperationException("El estado seleccionado no es válido.");
        if(q.Page<1||q.Page>200000)throw new InvalidOperationException("La página no es válida.");
        var root=new XElement("fetch",new XAttribute("count",25),new XAttribute("page",q.Page),new XAttribute("returntotalrecordcount","true"));
        if(!string.IsNullOrEmpty(q.Cookie)) {
            if(q.Cookie.Length>20000)throw new InvalidOperationException("La página expiró. Vuelve al inicio.");
            var cookie=XElement.Parse(q.Cookie);if(cookie.Name.LocalName!="cookie")throw new InvalidOperationException("La página expiró.");root.SetAttributeValue("paging-cookie",cookie.ToString(SaveOptions.DisableFormatting));
        }
        var entity=new XElement("entity",new XAttribute("name","cr07a_gastodelaempresa"));root.Add(entity);
        foreach(var field in ExpenseFields)entity.Add(new XElement("attribute",new XAttribute("name",field)));
        entity.Add(new XElement("order",new XAttribute("attribute",q.Mode=="week"?"createdon":"cr07a_fechaemision"),new XAttribute("descending","true")),new XElement("order",new XAttribute("attribute","cr07a_gastodelaempresaid")));
        var filter=new XElement("filter",new XAttribute("type","and"));entity.Add(filter);
        static XElement C(string field,string op,object? value=null)=>new("condition",new XAttribute("attribute",field),new XAttribute("operator",op),value is null?null:new XAttribute("value",value));
        filter.Add(C("statecode","eq",0));
        if(q.Mode=="period") {
            if(!DateOnly.TryParse(q.From,CultureInfo.InvariantCulture,DateTimeStyles.None,out var from)||!DateOnly.TryParse(q.Until,CultureInfo.InvariantCulture,DateTimeStyles.None,out var until)||until<from||until.Year>=9999)throw new InvalidOperationException("Revisa las fechas inicial y final del período.");
            filter.Add(C("cr07a_fechaemision","ge",ExpenseAllocationRules.DayStart(from).ToString("O")),C("cr07a_fechaemision","lt",ExpenseAllocationRules.DayStart(until.AddDays(1)).ToString("O")));
        }
        if(q.Mode=="week") {
            var monday=ExpenseAllocationRules.Monday(now);
            if(!string.IsNullOrWhiteSpace(q.From)&&!DateOnly.TryParse(q.From,CultureInfo.InvariantCulture,DateTimeStyles.None,out monday))throw new InvalidOperationException("La semana no es válida.");
            monday=monday.AddDays(-(((int)monday.DayOfWeek+6)%7));
            // Week selector refers to its Monday. The initial screen shows the current week;
            // email links pin the previous completed week. Backlog is prospective.
            var selected=new XElement("filter",new XAttribute("type","and"),C("createdon","ge",ExpenseAllocationRules.DayStart(monday).ToString("O")),C("createdon","lt",ExpenseAllocationRules.DayStart(monday.AddDays(7)).ToString("O")));
            var pending=new XElement("filter",new XAttribute("type","or"),C("cr07a_distribucionestado","null"),C("cr07a_distribucionestado","ne","confirmed"));
            var backlog=new XElement("filter",new XAttribute("type","and"),C("createdon","ge",DateTimeOffset.Parse(backlogFrom,CultureInfo.InvariantCulture).ToString("O")),C("createdon","lt",ExpenseAllocationRules.DayStart(monday).ToString("O")),pending);
            filter.Add(new XElement("filter",new XAttribute("type","or"),selected,backlog));
        }
        if(q.Status=="confirmed")filter.Add(C("cr07a_distribucionestado","eq","confirmed"));
        else if(q.Status=="pending")filter.Add(new XElement("filter",new XAttribute("type","or"),C("cr07a_distribucionestado","null"),C("cr07a_distribucionestado","ne","confirmed")));
        if(q.Category.HasValue)filter.Add(C("cr07a_categoria","eq",q.Category.Value));
        if(!string.IsNullOrWhiteSpace(q.Search)) {
            var search=q.Search.Trim();if(search.Length>150)throw new InvalidOperationException("La búsqueda admite hasta 150 caracteres.");
            search=search.Replace("[","[[]").Replace("%","[%]").Replace("_","[_]");
            filter.Add(new XElement("filter",new XAttribute("type","or"),new[]{"cr07a_nombreemisor","cr07a_nitemisor","cr07a_folio","cr07a_descripcion"}.Select(f=>C(f,"like","%"+search+"%"))));
        }
        return root.ToString(SaveOptions.DisableFormatting);
    }

    public async Task<ExpenseAllocationPage> ExpensePageAsync(ExpenseAllocationQuery query,bool refresh,CancellationToken ct)
    {
        var xml=BuildExpenseFetch(query,"2026-12-01T02:00:00Z",DateTimeOffset.UtcNow);
        var key=$"expense-page:{_dataverseBaseUrl}:{Interlocked.Read(ref ExpenseCacheRevision)}:{xml}";
        if(!refresh&&_memoryCache.TryGetValue<ExpenseAllocationPage>(key,out var cached))return cached!;
        var catalog=await ExpenseCatalogAsync(refresh,ct);
        var json=await ExpenseGetAsync(ExpenseSet+"?fetchXml="+Uri.EscapeDataString(xml),ct,r=>r.Headers.TryAddWithoutValidation("Prefer","odata.include-annotations=\"Microsoft.Dynamics.CRM.*\""));
        using var doc=JsonDocument.Parse(json);var root=doc.RootElement;
        var rows=root.GetProperty("value").EnumerateArray().Select(e=>ExpenseRow(e,catalog)).ToArray();
        var total=(int)ED(root,"@Microsoft.Dynamics.CRM.totalrecordcount");
        var more=ES(root,"@Microsoft.Dynamics.CRM.morerecords").Equals("true",StringComparison.OrdinalIgnoreCase);
        string? cookie=null;var raw=ES(root,"@Microsoft.Dynamics.CRM.fetchxmlpagingcookie");
        if(raw.Length>0) {var parsed=XElement.Parse(raw);var encoded=parsed.Attribute("pagingcookie")?.Value;cookie=encoded is null?raw:Uri.UnescapeDataString(Uri.UnescapeDataString(encoded));}
        if(!root.TryGetProperty("@Microsoft.Dynamics.CRM.morerecords",out _))more=cookie is not null||(total>=0&&query.Page*25<total);
        var page=new ExpenseAllocationPage(rows,query.Page,total,more,cookie,DateTimeOffset.UtcNow);
        _memoryCache.Set(key,page,TimeSpan.FromSeconds(30));return page;
    }

    private static ExpenseAllocationRow ExpenseRow(JsonElement e,ExpenseAllocationCatalog catalog)
    {
        var row=new ExpenseAllocationRow {Id=ES(e,"cr07a_gastodelaempresaid"),ETag=ES(e,"@odata.etag"),Number=ES(e,"cr07a_prefijo")+ES(e,"cr07a_folio"),Provider=ES(e,"cr07a_nombreemisor"),Nit=ES(e,"cr07a_nitemisor"),Description=ES(e,"cr07a_descripcion"),Category=int.TryParse(ES(e,"cr07a_categoria"),out var c)?c:null,Date=ET(e,"cr07a_fechaemision"),CreatedAt=ET(e,"createdon")??DateTimeOffset.MinValue,Base=ED(e,"cr07a_totalantesdeiva"),Total=ED(e,"cr07a_total"),Vat=ED(e,"cr07a_iva"),Revision=(int)ED(e,"cr07a_distribucionrevision"),Saved=EJ<ExpenseAllocationSnapshot>(ES(e,"cr07a_distribucionjson"))};
        row.CategoryName=row.Category.HasValue&&catalog.Categories.TryGetValue(row.Category.Value,out var title)?title:"Sin categoría";
        row.HasBase=decimal.TryParse(ES(e,"cr07a_totalantesdeiva"),NumberStyles.Any,CultureInfo.InvariantCulture,out _);
        ExpenseAllocationRules.Propose(row,catalog);return row;
    }

    private async Task<IReadOnlyList<ExpenseAllocationRow>> ReadExpenseIdsAsync(IEnumerable<Guid> ids,ExpenseAllocationCatalog catalog,CancellationToken ct)
    {
        var filter="("+string.Join(" or ",ids.Select(id=>$"cr07a_gastodelaempresaid eq {id:D}"))+") and statecode eq 0";
        var rows=await ExpenseEntitiesAsync(ExpenseSet+"?$select="+string.Join(',',ExpenseFields)+"&$filter="+Uri.EscapeDataString(filter),ct);
        return rows.Select(e=>ExpenseRow(e,catalog)).ToArray();
    }
    private sealed record ExpenseOperation(string Path,object Data,string? ETag=null,bool Create=false);
    private async Task ExpenseBatchAsync(IReadOnlyList<ExpenseOperation> operations,CancellationToken ct)
    {
        if(operations.Count is <1 or >990)throw new InvalidOperationException("Selecciona un lote más pequeño.");
        var batch="batch_"+Guid.NewGuid().ToString("N");var set="changeset_"+Guid.NewGuid().ToString("N");
        var text=new StringBuilder($"--{batch}\r\nContent-Type: multipart/mixed; boundary={set}\r\n\r\n");int id=0;
        foreach(var op in operations) {
            text.Append($"--{set}\r\nContent-Type: application/http\r\nContent-Transfer-Encoding: binary\r\nContent-ID: {++id}\r\n\r\nPATCH {op.Path} HTTP/1.1\r\nContent-Type: application/json\r\n");
            if(op.Create)text.Append("If-None-Match: *\r\n");else if(op.ETag is not null)text.Append("If-Match: "+op.ETag+"\r\n");
            text.Append("\r\n").Append(JsonSerializer.Serialize(op.Data,ExpenseJson)).Append("\r\n");
        }
        text.Append($"--{set}--\r\n--{batch}--\r\n");
        using var body=new StringContent(text.ToString(),Encoding.UTF8);body.Headers.ContentType=MediaTypeHeaderValue.Parse("multipart/mixed; boundary="+batch);
        using var response=await ExpenseResponseAsync("/api/data/v9.2/$batch","POST",ct,body);
        var result=await response.Content.ReadAsStringAsync(ct);
        if(result.Contains("HTTP/1.1 412"))throw new InvalidOperationException("Un registro cambió en otra sesión. Actualiza antes de guardar; no se aplicó el lote.");
        if(!response.IsSuccessStatusCode||Regex.IsMatch(result,@"HTTP/1\.1\s+[45]\d\d")) { _logger.LogError("Expense allocation batch failed: {Status} {Body}",response.StatusCode,result);throw new InvalidOperationException("No se pudo guardar la distribución. El lote se conservó sin cambios."); }
    }

    public async Task<IReadOnlyList<ExpenseAllocationRow>> SaveExpenseAllocationsAsync(IReadOnlyList<ExpenseAllocationSave> commands,string author,CancellationToken ct)
    {
        if(commands is null||commands.Count is <1 or >25||commands.Any(c=>c is null))throw new InvalidOperationException("Selecciona entre 1 y 25 gastos.");
        var ids=commands.Select(c=>Guid.Parse(c.Id)).ToArray();if(ids.Distinct().Count()!=ids.Length)throw new InvalidOperationException("Hay gastos repetidos en el lote.");
        var catalog=await ExpenseCatalogAsync(false,ct);var rows=await ReadExpenseIdsAsync(ids,catalog,ct);
        if(rows.Count!=ids.Length)throw new InvalidOperationException("Uno de los gastos ya no está disponible.");
        var centers=catalog.Centers.ToDictionary(c=>c.Code);var ops=new List<ExpenseOperation>();
        foreach(var command in commands) {
            var row=rows.Single(r=>r.Id.Equals(command.Id,StringComparison.OrdinalIgnoreCase));
            if(!row.HasBase)throw new InvalidOperationException("Completa el valor antes de IVA del gasto antes de distribuirlo.");
            command.Note??="";command.Shares??=[];
            if(string.IsNullOrWhiteSpace(command.ETag)||command.ETag!=row.ETag)throw new InvalidOperationException("El gasto cambió desde que lo abriste. Actualiza para revisar sus valores.");
            if(command.Note.Length>1500)throw new InvalidOperationException("El comentario admite hasta 1.500 caracteres.");
            if(row.Saved?.Status=="confirmed"&&command.Note.Trim().Length<3)throw new InvalidOperationException("Escribe el motivo del ajuste de esta distribución confirmada.");
            var shares=ExpenseAllocationRules.Allocate(row.Base,command.Shares,catalog.Centers,command.Confirm);
            var ruleId=row.RuleId;
            if(command.Rule is { } rule) {
                rule.Shares=shares.ToList();var ruleOp=ExpenseRuleOperation(rule,catalog);ops.Add(ruleOp);
                if(ruleOp.Create&&!rule.Active)ops.Add(DeactivateExpenseRule(ruleOp));
                ruleId=ruleOp.Path.Split('(')[1].TrimEnd(')');ops.Add(ExpenseRuleAudit(rule,ruleId,author));
            }
            var snapshot=new ExpenseAllocationSnapshot(row.Base,row.Revision+1,command.Confirm?"confirmed":"draft",author,DateTimeOffset.UtcNow,command.Note.Trim(),ruleId,shares);
            var json=JsonSerializer.Serialize(snapshot,ExpenseJson);
            var expenseUpdate=ExpenseAllocationProjection.Build(snapshot);
            expenseUpdate["cr07a_distribucionestado"]=snapshot.Status;
            expenseUpdate["cr07a_distribucionrevision"]=snapshot.Revision;
            expenseUpdate["cr07a_distribucionjson"]=json;
            ops.Add(new(ExpenseSet+$"({row.Id})",expenseUpdate,row.ETag));
            ops.Add(new(ExpenseRevisionSet+$"({Guid.NewGuid()})",new Dictionary<string,object?> {["cr07a_name"]=$"{row.Number} · revisión {snapshot.Revision}",["cr07a_tipo"]="allocation",["cr07a_estado"]=snapshot.Status,["cr07a_autor"]=author,["cr07a_json"]=json,["cr07a_revision"]=snapshot.Revision,["cr07a_GastoRef@odata.bind"]=$"/cr07a_gastodelaempresas({row.Id})"},Create:true));
            foreach(var share in shares) {
                var line=new Dictionary<string,object?> {["cr07a_name"]=$"{row.Number} · {share.Code} · {snapshot.Revision}",["cr07a_codigo"]=share.Code,["cr07a_porcentaje"]=share.Percent,["cr07a_valor"]=share.Amount,["cr07a_revision"]=snapshot.Revision,["cr07a_estado"]=snapshot.Status,["cr07a_autor"]=author,["cr07a_GastoRef@odata.bind"]=$"/cr07a_gastodelaempresas({row.Id})"};
                if(centers.TryGetValue(share.Code,out var destination))line["cr07a_CentroRef@odata.bind"]=$"/cr07a_centrosdecosto({destination.Id})";
                ops.Add(new(ExpenseLineSet+$"({Guid.NewGuid()})",line,Create:true));
            }
        }
        await ExpenseBatchAsync(ops,ct);Interlocked.Increment(ref ExpenseCacheRevision);
        if(commands.Any(c=>c.Rule is not null))catalog=await ExpenseCatalogAsync(true,ct);
        return await ReadExpenseIdsAsync(ids,catalog,ct);
    }

    private static ExpenseOperation ExpenseRuleOperation(ExpenseRuleSave rule,ExpenseAllocationCatalog catalog)
    {
        if(rule is null)throw new InvalidOperationException("La regla no es válida.");
        rule.Name??="";rule.Text??="";rule.Nit??="";rule.Shares??=[];
        if(rule.Name.Trim().Length is <3 or >180||rule.Text.Length>300||rule.Nit.Length>40)throw new InvalidOperationException("Revisa el nombre y las condiciones de la regla.");
        if(rule.Category.HasValue&&!catalog.Categories.ContainsKey(rule.Category.Value))throw new InvalidOperationException("La categoría de la regla no es válida.");
        if(!rule.Category.HasValue&&string.IsNullOrWhiteSpace(rule.Nit)&&string.IsNullOrWhiteSpace(rule.Text))throw new InvalidOperationException("La regla necesita categoría, proveedor o concepto.");
        DateTimeOffset? from=string.IsNullOrWhiteSpace(rule.From)?null:ExpenseAllocationRules.DayStart(DateOnly.Parse(rule.From,CultureInfo.InvariantCulture));
        DateTimeOffset? until=string.IsNullOrWhiteSpace(rule.Until)?null:ExpenseAllocationRules.DayStart(DateOnly.Parse(rule.Until,CultureInfo.InvariantCulture));
        if(from.HasValue&&until.HasValue&&until<from)throw new InvalidOperationException("La vigencia final debe ser posterior a la inicial.");
        if(until?.Year>=9999)throw new InvalidOperationException("La fecha final de la regla no es válida.");
        var shares=ExpenseAllocationRules.Allocate(0,rule.Shares,catalog.Centers,true);
        rule.Id=string.IsNullOrWhiteSpace(rule.Id)?null:rule.Id;
        var id=rule.Id is null?Guid.NewGuid():Guid.Parse(rule.Id);
        if(rule.Id is not null&&(rule.ETag is null||!Regex.IsMatch(rule.ETag,"^W/\"[0-9]+\"$")))throw new InvalidOperationException("Actualiza la regla antes de editarla.");
        if(rule.Nit.Length>0&&ExpenseAllocationRules.Nit(rule.Nit).Length==0)throw new InvalidOperationException("El NIT debe contener números.");
        // Dataverse creates standard records in Active state. A new inactive rule
        // transitions in the same changeset after creation, with no visible interim rule.
        var active=rule.Id is null||rule.Active;
        return new(ExpenseRuleSet+$"({id})",new Dictionary<string,object?> {["cr07a_name"]=rule.Name.Trim(),["cr07a_categoria"]=rule.Category,["cr07a_nit"]=ExpenseAllocationRules.Nit(rule.Nit),["cr07a_texto"]=rule.Text.Trim(),["cr07a_desde"]=from,["cr07a_hasta"]=until,["cr07a_prioridad"]=Math.Clamp(rule.Priority,0,10000),["cr07a_json"]=JsonSerializer.Serialize(shares,ExpenseJson),["statecode"]=active?0:1,["statuscode"]=active?1:2},rule.ETag,rule.Id is null);
    }
    private static ExpenseOperation DeactivateExpenseRule(ExpenseOperation created)=>new(created.Path,new Dictionary<string,object>{["statecode"]=1,["statuscode"]=2},"*");
    private static ExpenseOperation ExpenseRuleAudit(ExpenseRuleSave rule,string ruleId,string author)=>new(ExpenseRevisionSet+$"({Guid.NewGuid()})",new Dictionary<string,object?> {["cr07a_name"]="Regla: "+rule.Name,["cr07a_tipo"]="rule",["cr07a_estado"]="saved",["cr07a_autor"]=author,["cr07a_json"]=JsonSerializer.Serialize(new {ruleId,rule},ExpenseJson)},Create:true);
    public async Task<ExpenseAllocationCatalog> SaveExpenseRuleAsync(ExpenseRuleSave rule,string author,CancellationToken ct)
    {
        var catalog=await ExpenseCatalogAsync(false,ct);var op=ExpenseRuleOperation(rule,catalog);
        var ops=new List<ExpenseOperation>{op};if(op.Create&&!rule.Active)ops.Add(DeactivateExpenseRule(op));
        ops.Add(ExpenseRuleAudit(rule,op.Path.Split('(')[1].TrimEnd(')'),author));await ExpenseBatchAsync(ops,ct);
        Interlocked.Increment(ref ExpenseCacheRevision);return await ExpenseCatalogAsync(true,ct);
    }
    public async Task<object> ExpenseHistoryAsync(Guid id,CancellationToken ct)
    {
        var rows=await ExpenseEntitiesAsync(ExpenseRevisionSet+$"?$select=cr07a_gastorevisionid,cr07a_json,createdon&$filter=_cr07a_gastoref_value eq {id}&$orderby=createdon desc&$top=20",ct);
        return rows.Select(e=>new {id=ES(e,"cr07a_gastorevisionid"),snapshot=EJ<ExpenseAllocationSnapshot>(ES(e,"cr07a_json"))}).ToArray();
    }
    public async Task<bool> ClaimExpenseEmailAsync(Guid id,string json,CancellationToken ct)
    {
        using var body=JsonContent.Create(new Dictionary<string,object> {["cr07a_name"]="Solicitud semanal de gastos",["cr07a_tipo"]="weekly-email",["cr07a_estado"]="sending",["cr07a_autor"]="Automatización semanal",["cr07a_json"]=json});
        using var response=await ExpenseResponseAsync(ExpenseRevisionSet+$"({id})","PATCH",ct,body,r=>r.Headers.TryAddWithoutValidation("If-None-Match","*"));
        if(response.StatusCode==HttpStatusCode.PreconditionFailed)return false;response.EnsureSuccessStatusCode();return true;
    }
    public async Task CompleteExpenseEmailAsync(Guid id,string state,CancellationToken ct)
    {
        using var body=JsonContent.Create(new Dictionary<string,object> {["cr07a_estado"]=state});
        using var response=await ExpenseResponseAsync(ExpenseRevisionSet+$"({id})","PATCH",ct,body,r=>r.Headers.TryAddWithoutValidation("If-Match","*"));
        response.EnsureSuccessStatusCode();
    }
}
