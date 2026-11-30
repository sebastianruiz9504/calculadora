using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CotizadorInterno.Web.Controllers;
using CotizadorInterno.Web.Models;
using CotizadorInterno.Web.Models.Calculator;
using CotizadorInterno.Web.Models.Puntajes;
using CotizadorInterno.Web.Services;
using CotizadorInterno.Web.Services.Calculator;
using Xunit;

namespace CotizadorInterno.Web.Tests;

public sealed class ScoreProvisioningPrecisionTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static QuoteLineInput Acronis(decimal cost = 1.9m) => new()
    {
        BusinessType = BusinessType.ModernWork, ProductId = "17a159b5-75ea-f011-8407-6045bd38ece5",
        ProductDescription = "Acronis Backup for Microsoft 365", CostUnit = cost, MarginPercent = 50,
        ContractMonths = 6, Quantity = 75, SuggestedRetailPrice = 2.5m, Acelerador = 0.04m
    };

    [Fact]
    public async Task AcronisKeepsOriginalCostSalePointsAndCommissionThroughScoreVerification()
    {
        var result = await RoundTrip("acronis", new() { DealType = DealType.CrossSale, Lines = [Acronis()] });
        Assert.Equal(15.39m, result.Points);
        Assert.Equal(554040m, result.Commission);
        Assert.Equal(213.75m, result.TotalMonthlySale);
        Assert.Equal(1282.50m, result.TotalSale);
    }

    [Fact]
    public async Task NonUpgradeAlsoKeepsFourDecimalCatalogCost()
    {
        await RoundTrip("four-decimal-cost", new() { DealType = DealType.CrossSale, Lines = [Acronis(1.9123m)] });
    }

    [Theory]
    [InlineData(DealType.ClienteNuevo)]
    [InlineData(DealType.CrossSale)]
    [InlineData(DealType.Renovacion1)]
    [InlineData(DealType.Renovacion2)]
    [InlineData(DealType.Renovacion3Plus)]
    public async Task EveryBusinessTypeSurvivesProvisioning(DealType type)
    {
        await RoundTrip("business-" + (int)type, new() { DealType = type, Lines = [Acronis()] });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpgradeAndMixedSaleRetainBaseDestinationAndProration(bool mixed)
    {
        var upgrade = new QuoteLineInput
        {
            BusinessType = BusinessType.ModernWork, ProductId = "b1cd4497-75ea-f011-8407-6045bd38ece5",
            ProductDescription = "Microsoft 365 Business Standard and Copilot Business 1 Year Prepaid",
            CostUnit = 7.68m, MarginPercent = 6, ContractMonths = 12, Quantity = 9, SuggestedRetailPrice = 19.5m,
            Acelerador = 0.1m, HasVat = mixed,
            Upgrade = new()
            {
                TargetProductId = "b1cd4497-75ea-f011-8407-6045bd38ece5", TargetCostUnit = 18.99m, TargetSuggestedRetailPrice = 33.5m,
                BaseProductId = "635b6579-75ea-f011-8407-6045bd38ece5", BaseProductDescription = "Microsoft 365 Business Standard 1 Year Prepaid",
                BaseCostUnit = 11.31m, BaseSuggestedRetailPrice = 14m
            }
        };
        var result = await RoundTrip(mixed ? "mixed-prorated" : "upgrade-prorated", new()
        {
            DealType = DealType.CrossSale, RequiresProration = true, StartDate = new(2026, 11, 11), EndDate = new(2027, 6, 18),
            Lines = mixed ? [upgrade, Acronis()] : [upgrade]
        });
        Assert.Equal(220, result.ProrationDays);
        Assert.Equal(220m / 365m, result.ProrationFactor);
    }

    private static async Task<ScoreVerificationComputedResultDto> RoundTrip(string name, QuoteScenarioInput quote)
    {
        var expected = new QuoteCalculator().Calculate(quote);
        var input = new ProvisioningRequestInput
        {
            Source = "calculator", BusinessId = "00000000-0000-4000-8000-000000000001",
            Requester = new() { SystemUserId = "00000000-0000-4000-8000-000000000002", DisplayName = "Contract test", Email = "test@example.invalid" },
            Cliente = new() { ClienteId = "00000000-0000-4000-8000-000000000003", Nombre = "Contract test" },
            Aprovisionamiento = new() { Fecha = "2026-11-30", TipoContratoCode = "645250000", TipoContratoLabel = "Negocio nuevo" },
            Scenario = new() { DealTypeValue = (int)quote.DealType, DealTypeLabel = quote.DealType.ToString(), RequiresProration = quote.RequiresProration,
                StartDate = quote.StartDate?.ToString("yyyy-MM-dd"), EndDate = quote.EndDate?.ToString("yyyy-MM-dd") },
            Resultado = new() { Puntaje = expected.Points, Comision = expected.Commission, ProrrateoDias = expected.ProrationDays,
                ProrrateoFactor = expected.ProrationFactor, ProrrateoTexto = quote.RequiresProration ? $"{expected.ProrationDays} dias" : "No",
                VentaMensualTotal = expected.TotalMonthlySale, VentaTotal = expected.TotalSale, VentaTotalAnual = expected.TotalSale },
            Attachment = new() { FileName = "test.txt", ContentType = "text/plain", Base64 = "dGVzdA==" },
            LineItems = quote.Lines.Select((line, index) => new ProvisioningLineItem
            {
                LineId = $"line-{index}", ProductoId = line.ProductId, ProductoNombre = line.ProductDescription, Tipo = line.BusinessType.ToString(),
                Cantidad = line.Quantity, Number = line.CostUnit, CostoUnd = line.CostUnit, MargenPorcentaje = line.MarginPercent, DuracionMeses = line.ContractMonths,
                SuggestedRetailPrice = line.SuggestedRetailPrice, Upgrade = line.Upgrade, Acelerador = line.Acelerador, TieneIva = line.HasVat,
                VentaUnd = decimal.Round(line.CostUnit * (1 + line.MarginPercent / 100), 2, MidpointRounding.AwayFromZero),
                VentaMensual = decimal.Round(line.CostUnit * (1 + line.MarginPercent / 100), 2, MidpointRounding.AwayFromZero) * line.Quantity,
                VentaTotal = decimal.Round(line.CostUnit * (1 + line.MarginPercent / 100), 2, MidpointRounding.AwayFromZero) * line.Quantity * line.ContractMonths
            }).ToList()
        };
        var build = typeof(CalculatorController).GetMethod("BuildProvisioningFlowPayload", BindingFlags.Static | BindingFlags.NonPublic)!;
        var payload = build.Invoke(null, [input, "precision-" + name])!;
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(payload, WebJson));
        var body = json.RootElement;
        Assert.Equal(expected.Points, body.GetProperty("resultado").GetProperty("puntaje").GetDecimal());
        Assert.Equal(expected.ProrationFactor, body.GetProperty("resultado").GetProperty("prorrateoFactor").GetDecimal());
        for (var index = 0; index < quote.Lines.Count; index++)
        {
            Assert.Equal(quote.Lines[index].CostUnit, body.GetProperty("lineItems")[index].GetProperty("costoUnd").GetDecimal());
            Assert.Equal(quote.Lines[index].CostUnit, body.GetProperty("lineItems")[index].GetProperty("number").GetDecimal());
        }

        var description = body.GetProperty("descriptionText").GetString()! + "\nBusinessId: " + input.BusinessId;
        var parse = typeof(DataverseService).GetMethod("ParseScoreDescription", BindingFlags.Static | BindingFlags.NonPublic)!;
        var parsed = parse.Invoke(null, [description])!;
        var products = (List<ScoreProductLineDto>)parsed.GetType().GetProperty("ProductLines")!.GetValue(parsed)!;
        var dealTypeText = (string)parsed.GetType().GetProperty("DealTypeText")!.GetValue(parsed)!;
        var resolveDealType = typeof(DataverseService).GetMethod("TryResolveDealTypeValue", BindingFlags.Static | BindingFlags.NonPublic)!;
        object?[] typeArguments = [dealTypeText, 0];
        Assert.True((bool)resolveDealType.Invoke(null, typeArguments)!);
        Assert.Equal((int)quote.DealType, typeArguments[1]);
        var request = new ScoreVerificationRequest
        {
            RecordId = "00000000-0000-4000-8000-000000000004", BusinessId = input.BusinessId,
            DealTypeValue = (int)typeArguments[1]!, RequiresProration = quote.RequiresProration,
            ScenarioStartDateValue = quote.StartDate?.ToString("yyyy-MM-dd") ?? "", ScenarioEndDateValue = quote.EndDate?.ToString("yyyy-MM-dd") ?? "",
            Lines = DataverseService.ResolveVerificationLinesFromSources([], products, [])
        };
        Assert.Equal(quote.Lines.Count, request.Lines.Count);
        for (var index = 0; index < quote.Lines.Count; index++)
        {
            Assert.Equal(quote.Lines[index].CostUnit, request.Lines[index].CostUnit);
            Assert.Equal(quote.Lines[index].Upgrade, request.Lines[index].Upgrade);
            Assert.Equal(quote.Lines[index].HasVat, request.Lines[index].HasVat);
        }
        var service = (DataverseService)RuntimeHelpers.GetUninitializedObject(typeof(DataverseService));
        typeof(DataverseService).GetField("_calculator", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, new QuoteCalculator());
        var result = await service.RecalculateScoreRecordAsync(request);
        Assert.Equal(expected.Points, result.Points);
        Assert.Equal(expected.Commission, result.Commission);
        Assert.Equal(expected.TotalMonthlySale, result.TotalMonthlySale);
        Assert.Equal(expected.TotalSale, result.TotalSale);
        Assert.Equal(expected.ProrationFactor, result.ProrationFactor);
        var export = Environment.GetEnvironmentVariable("SCORE_PRECISION_FIXTURES");
        if (!string.IsNullOrWhiteSpace(export))
        {
            Directory.CreateDirectory(export);
            await File.WriteAllTextAsync(Path.Combine(export, name + ".json"), JsonSerializer.Serialize(new { Payload = payload, Request = request, Expected = result }, WebJson));
        }
        return result;
    }
}
