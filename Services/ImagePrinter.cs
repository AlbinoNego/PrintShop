using System.Drawing;
using System.Drawing.Printing;
using System.Runtime.Versioning;
using PrintShop.Models;

namespace PrintShop.Services;

/// <summary>
/// Envia a imagem direto para a impressora. O Paint do Windows 11 ignora o comando de impressao
/// e encerra sem erro, fazendo o pedido constar como impresso sem sair no papel.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ImagePrinter
{
    private const int ExifOrientationId = 0x0112;

    /// <param name="outputFile">Usado apenas em testes com impressoras virtuais.</param>
    public static void Print(string filePath, string printerName, PrintOrder order, string documentName, string? outputFile = null)
    {
        using var image = Image.FromFile(filePath);
        ApplyExifOrientation(image);

        using var document = new PrintDocument();
        document.DocumentName = documentName;
        document.PrintController = new StandardPrintController(); // sem janela de progresso
        if (!string.IsNullOrWhiteSpace(printerName))
        {
            document.PrinterSettings.PrinterName = printerName;
        }

        if (!document.PrinterSettings.IsValid)
        {
            throw new InvalidOperationException($"Impressora indisponivel: {document.PrinterSettings.PrinterName}");
        }

        if (outputFile != null)
        {
            document.PrinterSettings.PrintToFile = true;
            document.PrinterSettings.PrintFileName = outputFile;
        }

        document.DefaultPageSettings.Landscape = order.Orientation == PrintOrientation.Landscape;
        document.DefaultPageSettings.Color = order.Color == PrintColor.Color;

        var wanted = order.PaperType.ToString().StartsWith("A3", StringComparison.Ordinal) ? PaperKind.A3 : PaperKind.A4;
        var paper = document.PrinterSettings.PaperSizes.Cast<PaperSize>().FirstOrDefault(size => size.Kind == wanted);
        if (paper != null)
        {
            document.DefaultPageSettings.PaperSize = paper;
        }

        document.PrintPage += (_, page) =>
        {
            // Ajusta a imagem inteira dentro da area imprimivel, centralizada e sem distorcer.
            var graphics = page.Graphics!;
            var area = graphics.VisibleClipBounds;
            var scale = Math.Min(area.Width / image.Width, area.Height / image.Height);
            var width = image.Width * scale;
            var height = image.Height * scale;
            graphics.DrawImage(image, area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);
            page.HasMorePages = false;
        };

        document.Print();
    }

    // Fotos de celular guardam a rotacao em um metadado, e nao nos pixels.
    private static void ApplyExifOrientation(Image image)
    {
        if (!image.PropertyIdList.Contains(ExifOrientationId)) return;

        var flip = image.GetPropertyItem(ExifOrientationId)?.Value?[0] switch
        {
            2 => RotateFlipType.RotateNoneFlipX,
            3 => RotateFlipType.Rotate180FlipNone,
            4 => RotateFlipType.Rotate180FlipX,
            5 => RotateFlipType.Rotate90FlipX,
            6 => RotateFlipType.Rotate90FlipNone,
            7 => RotateFlipType.Rotate270FlipX,
            8 => RotateFlipType.Rotate270FlipNone,
            _ => RotateFlipType.RotateNoneFlipNone
        };
        image.RotateFlip(flip);
    }
}
