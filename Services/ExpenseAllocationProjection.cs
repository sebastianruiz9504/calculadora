using CotizadorInterno.Web.Models.ExpenseAllocation;

namespace CotizadorInterno.Web.Services;

/// <summary>Numeric read model for Dataverse expense grids; percentages are grouped by business unit.</summary>
public static class ExpenseAllocationProjection
{
    public const string ReviewField = "cr07a_distribucionrevisionestado";
    public const int Pending = 645250000;
    public const int Draft = 645250001;
    public const int Confirmed = 645250002;

    public static readonly IReadOnlyDictionary<string, string> PercentageFields = new Dictionary<string, string>
    {
        ["101"] = "cr07a_porcentajecloud",
        ["102"] = "cr07a_porcentajecopiers",
        ["103"] = "cr07a_porcentajeboris",
        ["104"] = "cr07a_porcentajeserviciosprofesionales",
        ["105"] = "cr07a_porcentajehardware"
    };

    public static Dictionary<string, object?> Build(ExpenseAllocationSnapshot? snapshot)
    {
        var fields = PercentageFields.Values.ToDictionary(field => field, _ => (object?)null);
        fields[ReviewField] = Pending;
        if (snapshot is null) return fields;

        if (snapshot.Status is not ("draft" or "confirmed"))
            throw new InvalidOperationException("El estado de la distribución no es válido.");

        var shares = snapshot.Shares ?? [];
        if (shares.Any(share => share is null || share.Code is null ||
                !(System.Text.RegularExpressions.Regex.IsMatch(share.Code, "^10[1-5]-0[0-6]$") ||
                  (snapshot.Status == "draft" && ExpenseAllocationRules.IsUnitOnly(share.Code))) ||
                share.Percent < 0 || share.Percent > 100 || decimal.Round(share.Percent, 2) != share.Percent) ||
            shares.Select(share => share.Code).Distinct().Count() != shares.Count)
            throw new InvalidOperationException("La distribución contiene destinos o porcentajes inválidos.");

        var total = shares.Sum(share => share.Percent);
        if (total > 100 || (snapshot.Status == "confirmed" && total != 100))
            throw new InvalidOperationException("La distribución confirmada debe sumar 100 %.");

        foreach (var (unit, field) in PercentageFields)
            fields[field] = shares.Where(share => share.Code == unit || share.Code.StartsWith(unit + "-", StringComparison.Ordinal)).Sum(share => share.Percent);
        fields[ReviewField] = snapshot.Status == "confirmed" ? Confirmed : Draft;
        return fields;
    }
}
