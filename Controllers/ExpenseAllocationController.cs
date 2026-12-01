using CotizadorInterno.Web.Filters;
using CotizadorInterno.Web.Models.ExpenseAllocation;
using CotizadorInterno.Web.Models.Permissions;
using CotizadorInterno.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Identity.Web;

namespace CotizadorInterno.Web.Controllers;

[ModuleAuthorize(AppModule.ExpenseAllocation)]
[AuthorizeForScopes(Scopes = new[] { "https://orgc79ca19c.crm2.dynamics.com/user_impersonation" })]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class ExpenseAllocationController(IExpenseAllocationRepository repository,ILogger<ExpenseAllocationController> logger):Controller
{
    private string Author => User.FindFirst("name")?.Value??User.Identity?.Name??"Usuario";
    [HttpGet] public IActionResult Index()=>View();
    [HttpGet] public Task<IActionResult> Bootstrap([FromQuery] ExpenseAllocationQuery query,CancellationToken ct)=>Run(async()=>new {catalog=await repository.ExpenseCatalogAsync(false,ct),page=await repository.ExpensePageAsync(query,false,ct)});
    [HttpGet] public Task<IActionResult> Page([FromQuery] ExpenseAllocationQuery query,bool refresh=false,CancellationToken ct=default)=>Run(async()=>await repository.ExpensePageAsync(query,refresh,ct));
    [HttpGet] public Task<IActionResult> Catalog(CancellationToken ct)=>Run(async()=>await repository.ExpenseCatalogAsync(true,ct));
    [HttpGet] public Task<IActionResult> History(Guid id,CancellationToken ct)=>Run(async()=>await repository.ExpenseHistoryAsync(id,ct));
    [HttpPost,ValidateAntiForgeryToken] public Task<IActionResult> Save([FromBody] List<ExpenseAllocationSave> commands,CancellationToken ct)=>Run(async()=>new {items=await repository.SaveExpenseAllocationsAsync(commands,Author,ct),message="Distribución guardada."});
    [HttpPost,ValidateAntiForgeryToken] public Task<IActionResult> Rule([FromBody] ExpenseRuleSave rule,CancellationToken ct)=>Run(async()=>await repository.SaveExpenseRuleAsync(rule,Author,ct));
    private async Task<IActionResult> Run(Func<Task<object>> action)
    {
        try{return Json(await action());}
        catch(InvalidOperationException ex){return BadRequest(new {message=ex.Message});}
        catch(FormatException){return BadRequest(new {message="Revisa las fechas y los identificadores seleccionados."});}
        catch(OperationCanceledException)when(HttpContext.RequestAborted.IsCancellationRequested){return StatusCode(499);}
        catch(Exception ex){logger.LogError(ex,"Error de distribución de gastos");return StatusCode(500,new {message="No fue posible completar la operación. Conservamos tus cambios en pantalla; actualiza antes de reintentar."});}
    }
}
