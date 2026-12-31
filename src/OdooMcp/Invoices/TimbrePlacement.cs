namespace OdooMcp.Invoices;

/// <summary>A line about to be created, with its VAT tax already resolved.</summary>
public sealed record PlannedLine(string Description, decimal Quantity, decimal UnitPrice, int VatTaxId);

/// <summary>
/// The one rule for the timbre fiscal on drafts. Odoo charges a fixed tax per unit, so it goes on
/// exactly one line of quantity 1: the first such line, or else a separate zero-priced
/// "Timbre fiscal" line. Production does the same by hand (confirmed 28/11/2026).
/// </summary>
public static class TimbrePlacement
{
    public const string TimbreLineName = "Timbre fiscal";

    /// <param name="timbreTaxId">Null when no timbre applies (export, or a bill without one).</param>
    /// <returns>Odoo <c>[0, 0, values]</c> create commands.</returns>
    public static List<object[]> CreateCommands(IReadOnlyList<PlannedLine> lines, int? timbreTaxId)
    {
        var carrier = timbreTaxId is null ? -1 : lines.ToList().FindIndex(l => l.Quantity == 1m);
        var commands = lines.Select((line, index) => Create(
            line.Description.Trim(),
            line.Quantity,
            line.UnitPrice,
            index == carrier ? [line.VatTaxId, timbreTaxId!.Value] : [line.VatTaxId])).ToList();
        if (timbreTaxId is { } timbre && carrier < 0)
        {
            commands.Add(Create(TimbreLineName, 1m, 0m, [timbre]));
        }

        return commands;
    }

    public static object[] Create(string name, decimal quantity, decimal unitPrice, List<int> taxIds) =>
        [0, 0, new { name, quantity, price_unit = unitPrice, tax_ids = Taxes(taxIds) }];

    public static object[] Taxes(List<int> taxIds) => [new object[] { 6, 0, taxIds }];
}
