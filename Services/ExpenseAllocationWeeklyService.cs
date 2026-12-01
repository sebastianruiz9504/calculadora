using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CotizadorInterno.Web.Models.ExpenseAllocation;
using Microsoft.Extensions.Options;

namespace CotizadorInterno.Web.Services;

public sealed class ExpenseAllocationWeeklyService(IExpenseAllocationRepository repository,IReportesEmailSender mail,IOptions<ExpenseAllocationOptions> options,ILogger<ExpenseAllocationWeeklyService> logger)
{
    public static DateOnly? DueWeek(DateTimeOffset now,ExpenseAllocationOptions settings)
    {
        if(!settings.WeeklyEmailEnabled||!DateOnly.TryParse(settings.FirstMonday,out var first))return null;
        var monday=ExpenseAllocationRules.Monday(now);
        var due=ExpenseAllocationRules.DayStart(monday).AddHours(14);
        if(now<due)monday=monday.AddDays(-7);
        return monday<first?null:monday;
    }
    public static Guid WeekId(DateOnly monday)=>new(SHA256.HashData(Encoding.UTF8.GetBytes("digitaltech:expense-review:"+monday.ToString("yyyy-MM-dd")))[..16]);
    public async Task RunAsync(DateOnly monday,CancellationToken ct)
    {
        var from=monday.AddDays(-7);var until=monday.AddDays(-1);
        var page=await repository.ExpensePageAsync(new ExpenseAllocationQuery {Mode="week",From=from.ToString("yyyy-MM-dd")},false,ct);
        var id=WeekId(monday);
        var link=options.Value.PublicUrl+"?mode=week&from="+from.ToString("yyyy-MM-dd");
        var info=new {week=monday.ToString("yyyy-MM-dd"),from,until,recipient=options.Value.Recipient,total=page.Total,link};
        if(!await repository.ClaimExpenseEmailAsync(id,JsonSerializer.Serialize(info),ct))return;
        // One durable claim per week across restarts/instances. An ambiguous delivery
        // remains visible in Dataverse and never causes an automatic duplicate.
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try {
            await mail.SendAsync(new ReportesEmailMessage {SenderMailbox=options.Value.Sender,To=[options.Value.Recipient],
                Subject=$"Revisión de gastos · {from:dd/MM} al {until:dd/MM/yyyy}",
                HtmlBody=$"<div style='font-family:Arial,sans-serif;color:#243349;max-width:640px'><h2>Distribución semanal de gastos</h2><p>Hola Daniel,</p><p>Ya puedes revisar los gastos de la semana del {from:dd/MM/yyyy} al {until:dd/MM/yyyy}, junto con los pendientes anteriores.</p><p><strong>{(page.Total>=0?page.Total.ToString():"Más de 5.000")} gastos en la bandeja.</strong> Confirma los repartos automáticos y completa los porcentajes de los gastos pendientes. Todos deben sumar 100 %.</p><p><a href='{System.Net.WebUtility.HtmlEncode(link)}' style='display:inline-block;background:#3856bd;color:white;padding:12px 20px;text-decoration:none;border-radius:8px'>Revisar gastos en la calculadora</a></p><p>También puedes consultar el histórico o ajustar un período específico desde el mismo módulo.</p></div>"},new ClaimsPrincipal(),timeout.Token);
        }catch(Exception ex){logger.LogError(ex,"No se pudo confirmar el correo semanal de gastos {Week}",monday);await repository.CompleteExpenseEmailAsync(id,"uncertain",CancellationToken.None);return;}
        await repository.CompleteExpenseEmailAsync(id,"sent",CancellationToken.None);
    }
}
public sealed class ExpenseAllocationWeeklyWorker(IServiceScopeFactory scopes,IOptions<ExpenseAllocationOptions> settings,ILogger<ExpenseAllocationWeeklyWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateOnly? completed=null;var retryAt=DateTimeOffset.MinValue;
        while(!stoppingToken.IsCancellationRequested) {
            var now=DateTimeOffset.UtcNow;var due=ExpenseAllocationWeeklyService.DueWeek(now,settings.Value);
            if(due.HasValue&&due!=completed&&now>=retryAt) {
                try {using var scope=scopes.CreateScope();await scope.ServiceProvider.GetRequiredService<ExpenseAllocationWeeklyService>().RunAsync(due.Value,stoppingToken);completed=due;}
                catch(Exception ex)when(!stoppingToken.IsCancellationRequested){logger.LogError(ex,"Error al preparar la revisión semanal de gastos");retryAt=now.AddMinutes(15);}
            }
            await Task.Delay(TimeSpan.FromMinutes(1),stoppingToken);
        }
    }
}
