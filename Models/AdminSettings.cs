namespace PrintShop.Models;

public class AdminSettings
{
    public decimal BlackAndWhitePrice { get; set; } = 0.20m;
    public decimal ColorPrice { get; set; } = 0.20m;
    public decimal A4_90gExtra { get; set; } = 0.20m;
    public decimal A3_75gExtra { get; set; } = 0.50m;
    public decimal GlossyExtra { get; set; } = 1.00m;
    public decimal LaminatePrice { get; set; } = 3.50m;
    public decimal DeliveryFee { get; set; } = 8.00m;
    public string DefaultPrinter { get; set; } = "";
    public string PdfPrinter { get; set; } = "";
    public string WordPrinter { get; set; } = "";
    public string PowerPointPrinter { get; set; } = "";
    public string ImagePrinter { get; set; } = "";
    public bool AutomaticPrintingEnabled { get; set; } = true;

    // Horario em que o agente pode imprimir ("HH:mm"); vazio = qualquer hora.
    public string PrintStartTime { get; set; } = "";
    public string PrintEndTime { get; set; } = "";

    // Intervalo (almoco, por exemplo) em que a fila espera; vazio = sem intervalo.
    public string PrintBreakStart { get; set; } = "";
    public string PrintBreakEnd { get; set; } = "";

    // Pedidos com mais paginas que isso esperam o atendente liberar; 0 = sem limite.
    public int MaxAutoPrintPages { get; set; }

    public bool IsWithinPrintHours(DateTime now)
    {
        var time = TimeOnly.FromDateTime(now);
        return (IsInside(time, PrintStartTime, PrintEndTime) ?? true) &&
               !(IsInside(time, PrintBreakStart, PrintBreakEnd) ?? false);
    }

    // Null quando o periodo nao esta configurado. Inicio depois do fim atravessa a meia-noite.
    private static bool? IsInside(TimeOnly time, string startText, string endText)
    {
        if (!TimeOnly.TryParseExact(startText, "HH:mm", out var start) ||
            !TimeOnly.TryParseExact(endText, "HH:mm", out var end) ||
            start == end)
        {
            return null;
        }

        return start < end ? time >= start && time < end : time >= start || time < end;
    }
}
