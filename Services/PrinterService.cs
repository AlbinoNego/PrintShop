using PrintShop.Models;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PrintShop.Services;

public class PrinterService
{
    private readonly ILogger<PrinterService> _logger;
    private readonly FileStorageService _fileStorage;
    private readonly IConfiguration _configuration;
    private readonly AdminSettingsService _settings;

    public PrinterService(
        ILogger<PrinterService> logger,
        FileStorageService fileStorage,
        IConfiguration configuration,
        AdminSettingsService settings)
    {
        _logger = logger;
        _fileStorage = fileStorage;
        _configuration = configuration;
        _settings = settings;
    }

    public async Task<bool> PrintOrderAsync(PrintOrder order)
    {
        try
        {
            var printedFiles = 0;

            foreach (var file in order.Files)
            {
                if (await PrintFileAsync(file, order)) printedFiles++;
            }

            return printedFiles > 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao imprimir pedido {OrderId}", order.Id);
            return false;
        }
    }

    public async Task<bool> PrintFileAsync(UploadedFile file, PrintOrder order, string? printerOverride = null)
    {
        try
        {
            var settings = _settings.Get();
            if (!settings.AutomaticPrintingEnabled)
            {
                _logger.LogWarning("Impressao automatica pausada. Arquivo {File} nao foi enviado.", file.OriginalName);
                return false;
            }

            var filePath = _fileStorage.GetPath(file.StoredName);
            if (!File.Exists(filePath))
            {
                _logger.LogWarning("Arquivo nao encontrado: {File}", filePath);
                return false;
            }

            var fileCopies = Math.Max(1, file.Copies);
            for (var copy = 0; copy < fileCopies; copy++)
            {
                await PrintDocumentAsync(filePath, file, order, printerOverride);
            }

            // A fila do Windows esvazia quando a impressora recebe os dados, antes de o papel sair.
            // A margem por pagina evita avisar "pronto" com a impressao ainda em andamento.
            if (OperatingSystem.IsWindows())
            {
                await Task.Delay(GetPaperOutDelay(Math.Max(1, file.PageCount) * fileCopies));
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Erro ao imprimir arquivo {File} do pedido {OrderId}", file.OriginalName, order.Id);
            return false;
        }
    }

    private async Task PrintDocumentAsync(string filePath, UploadedFile file, PrintOrder order, string? printerOverride)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            await PrintOnWindowsAsync(filePath, file, order, printerOverride);
        }
        else
        {
            // Fallback para Linux/Mac (desenvolvimento)
            _logger.LogInformation("[SIMULAÇÃO] Imprimindo: {File} | Cor: {Color} | Papel: {Paper} | Plastificar: {Lam}",
                file.OriginalName, order.Color, order.PaperType, order.Laminate);
            await Task.Delay(500);
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task PrintOnWindowsAsync(string filePath, UploadedFile file, PrintOrder order, string? printerOverride)
    {
        var ext = Path.GetExtension(file.OriginalName).ToLower();
        var selectedPrinter = string.IsNullOrWhiteSpace(printerOverride)
            ? ResolvePrinterName(ext)
            : printerOverride;
        var originalPrinter = string.IsNullOrWhiteSpace(selectedPrinter) ? "" : GetDefaultPrinterName();

        try
        {
            if (!string.IsNullOrWhiteSpace(selectedPrinter))
            {
                SetDefaultPrinter(selectedPrinter);
            }

            // Arquivos do Office so sao abertos com macros bloqueadas e impressos como PDF.
            // Nao ha fallback pelo shell: ele abriria o arquivo fora dessa protecao.
            if (ext is ".doc" or ".docx" or ".ppt" or ".pptx")
            {
                var printed = ext is ".doc" or ".docx"
                    ? await PrintWordWithOfficeAsync(filePath, file, order, selectedPrinter)
                    : await PrintPowerPointWithOfficeAsync(filePath, file, order, selectedPrinter);

                if (!printed)
                {
                    throw new InvalidOperationException(
                        $"Nao foi possivel imprimir {file.OriginalName} pelo Office. Confira o arquivo no balcao.");
                }

                return;
            }

            if (ext is ".jpg" or ".jpeg" or ".png")
            {
                var documentName = Path.GetFileNameWithoutExtension(file.StoredName);
                await Task.Run(() =>
                {
                    ImagePrinter.Print(filePath, selectedPrinter, order, documentName);
                    WaitUntilLeavesQueue(selectedPrinter, documentName, file.OriginalName);
                });
                return;
            }

            var executable = ResolvePrintExecutable(ext);

            if (string.IsNullOrWhiteSpace(executable))
            {
                await PrintWithWindowsShellAsync(filePath, file, order);
                return;
            }

            string arguments = BuildPrintArguments(filePath, ext, executable, selectedPrinter);

            _logger.LogInformation("Enviando para impressora: {File} | Impressora: {Printer} | Args: {Args}",
                file.OriginalName,
                string.IsNullOrWhiteSpace(selectedPrinter) ? "Padrao do Windows" : selectedPrinter,
                arguments);

            await Task.Run(() => RunPrintProgram(executable, arguments, filePath, selectedPrinter, file.OriginalName));
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(originalPrinter))
            {
                SetDefaultPrinter(originalPrinter);
            }
        }
    }

    private async Task PrintWithWindowsShellAsync(string filePath, UploadedFile file, PrintOrder order)
    {
        _logger.LogInformation(
            "Tentando impressao pelo Windows: {File}. Orientacao solicitada: {Orientation}.",
            file.OriginalName,
            order.Orientation);

        var startInfo = new ProcessStartInfo
        {
            FileName = filePath,
            Verb = "print",
            UseShellExecute = true,
            CreateNoWindow = false,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        using var process = Process.Start(startInfo);
        await WaitForExitOrKillAsync(process, file.OriginalName);

        await Task.Delay(1000);
    }

    // Leitores como o Acrobat podem ficar abertos depois de imprimir; sem limite o agente
    // travaria para sempre no mesmo trabalho. Tempo esgotado conta como falha para revisao.
    private TimeSpan GetPrintProcessTimeout() =>
        TimeSpan.FromSeconds(Math.Clamp(
            _configuration.GetValue<int?>("PrintShop:PrintProcessTimeoutSeconds") ?? 180, 30, 1800));

    private async Task WaitForExitOrKillAsync(Process? process, string fileName)
    {
        if (process == null) return;

        using var timeout = new CancellationTokenSource(GetPrintProcessTimeout());
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            KillPrintProcess(process, fileName);
        }
    }

    private void WaitForExitOrKill(Process? process, string fileName)
    {
        if (process == null) return;

        if (!process.WaitForExit(GetPrintProcessTimeout()))
        {
            KillPrintProcess(process, fileName);
        }
    }

    private void KillPrintProcess(Process process, string fileName)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // O processo pode ter terminado entre o tempo esgotado e o Kill.
        }

        _logger.LogWarning("Processo de impressao de {File} excedeu o tempo limite e foi encerrado.", fileName);
        throw new TimeoutException(
            $"Tempo esgotado ao imprimir {fileName}. Confira se saiu na impressora antes de reenviar.");
    }

    [SupportedOSPlatform("windows")]
    private Task<bool> PrintWordWithOfficeAsync(
        string filePath,
        UploadedFile file,
        PrintOrder order,
        string printerName)
    {
        return Task.Run(() =>
        {
            dynamic? word = null;
            dynamic? document = null;
            string? tempFilePath = null;
            string? tempPdfPath = null;

            try
            {
                var wordType = Type.GetTypeFromProgID("Word.Application");
                if (wordType == null)
                {
                    return false;
                }

                var wordInstance = Activator.CreateInstance(wordType);
                if (wordInstance == null)
                {
                    return false;
                }

                word = wordInstance;
                word.AutomationSecurity = 3; // sem macros
                word.DisplayAlerts = 0;
                word.Visible = false;
                if (!string.IsNullOrWhiteSpace(printerName))
                {
                    word.ActivePrinter = printerName;
                }

                tempFilePath = CreateTemporaryOfficeFile(filePath);
                File.Copy(filePath, tempFilePath, overwrite: true);

                document = word.Documents.Open(tempFilePath, ReadOnly: false, Visible: false);
                if (ShouldChangeWordOrientation(document, order.Orientation))
                {
                    ApplyWordOrientation(document, order.Orientation);
                    document.Repaginate();
                }

                tempPdfPath = CreateTemporaryFile(".pdf");
                document.ExportAsFixedFormat(tempPdfPath, 17);
                document.Close(SaveChanges: 0);
                word.Quit(SaveChanges: 0);

                _logger.LogInformation(
                    "Imprimindo Word convertido para PDF temporario com orientacao {Orientation}: {File}",
                    order.Orientation,
                    file.OriginalName);

                PrintPdfFile(tempPdfPath, printerName);
                return true;
            }
            catch (Exception ex) when (ex is not TimeoutException)
            {
                _logger.LogWarning(
                    ex,
                    "Nao foi possivel imprimir {File} pelo Word.",
                    file.OriginalName);
                TryCloseOfficeDocument(document);
                TryQuitOfficeApp(word);
                return false;
            }
            finally
            {
                ReleaseComObject(document);
                ReleaseComObject(word);
                DeleteTemporaryFile(tempFilePath);
                DeleteTemporaryFile(tempPdfPath);
            }
        });
    }

    [SupportedOSPlatform("windows")]
    private Task<bool> PrintPowerPointWithOfficeAsync(
        string filePath,
        UploadedFile file,
        PrintOrder order,
        string printerName)
    {
        return Task.Run(() =>
        {
            dynamic? powerPoint = null;
            dynamic? presentation = null;
            string? tempFilePath = null;
            string? tempPdfPath = null;

            try
            {
                var powerPointType = Type.GetTypeFromProgID("PowerPoint.Application");
                if (powerPointType == null)
                {
                    return false;
                }

                var powerPointInstance = Activator.CreateInstance(powerPointType);
                if (powerPointInstance == null)
                {
                    return false;
                }

                tempFilePath = CreateTemporaryOfficeFile(filePath);
                File.Copy(filePath, tempFilePath, overwrite: true);

                powerPoint = powerPointInstance;
                powerPoint.AutomationSecurity = 3; // sem macros
                presentation = powerPoint.Presentations.Open(tempFilePath, -1, 0, 0);
                if (ShouldChangePowerPointOrientation(presentation, order.Orientation))
                {
                    ApplyPowerPointOrientation(presentation, order.Orientation);
                }

                tempPdfPath = CreateTemporaryFile(".pdf");
                presentation.SaveAs(tempPdfPath, 32);

                _logger.LogInformation(
                    "Imprimindo PowerPoint convertido para PDF temporario com orientacao {Orientation}: {File}",
                    order.Orientation,
                    file.OriginalName);

                presentation.Close();
                powerPoint.Quit();
                PrintPdfFile(tempPdfPath, printerName);
                return true;
            }
            catch (Exception ex) when (ex is not TimeoutException)
            {
                _logger.LogWarning(
                    ex,
                    "Nao foi possivel imprimir {File} pelo PowerPoint.",
                    file.OriginalName);
                TryCloseOfficeDocument(presentation);
                TryQuitOfficeApp(powerPoint);
                return false;
            }
            finally
            {
                ReleaseComObject(presentation);
                ReleaseComObject(powerPoint);
                DeleteTemporaryFile(tempFilePath);
                DeleteTemporaryFile(tempPdfPath);
            }
        });
    }

    private string? ResolvePrintExecutable(string ext)
    {
        var configuredPath = ext switch
        {
            ".pdf" => _configuration["PrintShop:PrintExecutables:Pdf"],
            ".docx" or ".doc" => _configuration["PrintShop:PrintExecutables:Word"],
            ".pptx" or ".ppt" => _configuration["PrintShop:PrintExecutables:PowerPoint"],
            ".jpg" or ".jpeg" or ".png" => _configuration["PrintShop:PrintExecutables:Image"],
            _ => null
        };

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return File.Exists(configuredPath) ? configuredPath : configuredPath;
        }

        return ext switch
        {
            ".pdf" => FindFirstExistingPath(GetPdfExecutableCandidates()),
            ".docx" or ".doc" => null,
            ".pptx" or ".ppt" => "POWERPNT.EXE",
            _ => null
        };
    }

    private static IEnumerable<string> GetPdfExecutableCandidates()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        yield return Path.Combine(programFiles, "Adobe", "Acrobat DC", "Acrobat", "Acrobat.exe");
        yield return Path.Combine(programFiles, "Adobe", "Acrobat Reader DC", "Reader", "AcroRd32.exe");
        yield return Path.Combine(programFiles, "Adobe", "Acrobat Reader", "Reader", "AcroRd32.exe");
        yield return Path.Combine(programFilesX86, "Adobe", "Acrobat Reader DC", "Reader", "AcroRd32.exe");
        yield return Path.Combine(programFilesX86, "Adobe", "Acrobat Reader", "Reader", "AcroRd32.exe");
        yield return Path.Combine(programFiles, "SumatraPDF", "SumatraPDF.exe");
        yield return Path.Combine(programFilesX86, "SumatraPDF", "SumatraPDF.exe");
        yield return Path.Combine(localAppData, "SumatraPDF", "SumatraPDF.exe");
    }

    private static string? FindFirstExistingPath(IEnumerable<string> candidates) =>
        candidates.FirstOrDefault(File.Exists);

    private string ResolvePrinterName(string ext)
    {
        var settings = _settings.Get();
        var specific = ext switch
        {
            ".pdf" => settings.PdfPrinter,
            ".docx" or ".doc" => settings.WordPrinter,
            ".pptx" or ".ppt" => settings.PowerPointPrinter,
            ".jpg" or ".jpeg" or ".png" => settings.ImagePrinter,
            _ => ""
        };

        return string.IsNullOrWhiteSpace(specific) ? settings.DefaultPrinter : specific;
    }

    private static string BuildPrintArguments(
        string filePath,
        string ext,
        string executable,
        string printerName)
    {
        if (ext == ".pdf")
        {
            var executableName = Path.GetFileName(executable);
            if (string.Equals(executableName, "SumatraPDF.exe", StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(printerName)
                    ? $"-print-to-default -silent \"{filePath}\""
                    : $"-print-to \"{printerName}\" -silent \"{filePath}\"";
            }

            return string.IsNullOrWhiteSpace(printerName)
                ? $"/t \"{filePath}\""
                : $"/t \"{filePath}\" \"{printerName}\"";
        }

        // Word, PowerPoint e imagens via shell print
        return $"/p \"{filePath}\"";
    }

    private void PrintPdfFile(string filePath, string printerName)
    {
        var executable = ResolvePrintExecutable(".pdf");
        if (string.IsNullOrWhiteSpace(executable))
        {
            var shellStartInfo = new ProcessStartInfo
            {
                FileName = filePath,
                Verb = "print",
                UseShellExecute = true,
                CreateNoWindow = false,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var shellProcess = Process.Start(shellStartInfo);
            WaitForExitOrKill(shellProcess, Path.GetFileName(filePath));
            Thread.Sleep(5000);
            return;
        }

        var arguments = BuildPrintArguments(filePath, ".pdf", executable, printerName);
        RunPrintProgram(executable, arguments, filePath, printerName, Path.GetFileName(filePath));
        Thread.Sleep(5000);
    }

    private TimeSpan GetPaperOutDelay(int pages)
    {
        var warmup = Math.Clamp(_configuration.GetValue<int?>("PrintShop:PrinterWarmupSeconds") ?? 10, 0, 120);
        var perPage = Math.Clamp(_configuration.GetValue<int?>("PrintShop:SecondsPerPage") ?? 3, 0, 60);
        return TimeSpan.FromSeconds(Math.Min(warmup + (long)perPage * pages, 900));
    }

    // Se o documento continua na fila (impressora desligada, sem papel), o pedido nao fica pronto.
    private void WaitUntilLeavesQueue(string printerName, string documentName, string fileName)
    {
        if (!OperatingSystem.IsWindows()) return;

        var queueName = string.IsNullOrWhiteSpace(printerName) ? GetDefaultPrinterName() : printerName;
        var timer = Stopwatch.StartNew();
        while (SpoolerQueue.IsWaitingForPrinter(queueName, documentName))
        {
            if (timer.Elapsed > GetPrintProcessTimeout() + TimeSpan.FromMinutes(5))
            {
                throw new TimeoutException(
                    $"{fileName} continua na fila do Windows. Confira a impressora antes de reenviar.");
            }

            Thread.Sleep(1000);
        }
    }

    // A confirmacao continua sendo o programa fechar. Como o Acrobat fica aberto depois de imprimir,
    // ele e fechado aqui assim que o documento inteiro chega na fila do Windows.
    private void RunPrintProgram(string executable, string arguments, string filePath, string printerName, string fileName)
    {
        StartPrintProgram(executable, arguments, filePath, printerName, fileName);
        WaitUntilLeavesQueue(printerName, Path.GetFileNameWithoutExtension(filePath), fileName);
    }

    private void StartPrintProgram(string executable, string arguments, string filePath, string printerName, string fileName)
    {
        var programName = Path.GetFileNameWithoutExtension(executable);
        var isAcrobat = programName.StartsWith("Acro", StringComparison.OrdinalIgnoreCase);
        // /n abre uma janela propria e /h minimizada; um Acrobat ja aberto pela pessoa nao e fechado.
        if (isAcrobat) arguments = $"/n /s /h {arguments}";

        var alreadyOpen = Process.GetProcessesByName(programName).Select(item => item.Id).ToHashSet();
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            Arguments = arguments,
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
        if (process == null) return;

        if (!isAcrobat || !OperatingSystem.IsWindows())
        {
            WaitForExitOrKill(process, fileName);
            Thread.Sleep(5000);
            return;
        }

        var queueName = string.IsNullOrWhiteSpace(printerName) ? GetDefaultPrinterName() : printerName;
        var documentName = Path.GetFileNameWithoutExtension(filePath);
        var timer = Stopwatch.StartNew();
        var seenInQueue = false;

        while (timer.Elapsed < GetPrintProcessTimeout())
        {
            var spooled = SpoolerQueue.IsSpooled(queueName, documentName);
            // Sumiu da fila depois de aparecer: a impressora ja recebeu tudo.
            if (spooled == true || (spooled == null && seenInQueue))
            {
                Thread.Sleep(3000);
                CloseOpenedProcesses(programName, alreadyOpen);
                return;
            }

            seenInQueue |= spooled != null;

            // Fechado por conta propria ou pela pessoa.
            if (process.HasExited && !Process.GetProcessesByName(programName).Any(item => !alreadyOpen.Contains(item.Id)))
            {
                return;
            }

            Thread.Sleep(250);
        }

        CloseOpenedProcesses(programName, alreadyOpen);
        throw new TimeoutException(
            $"Tempo esgotado ao imprimir {fileName}. Confira se saiu na impressora antes de reenviar.");
    }

    private void CloseOpenedProcesses(string programName, HashSet<int> alreadyOpen)
    {
        foreach (var opened in Process.GetProcessesByName(programName).Where(item => !alreadyOpen.Contains(item.Id)))
        {
            try
            {
                opened.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _logger.LogDebug(ex, "Processo {Program} ja encerrado.", programName);
            }
        }
    }

    /// <summary>
    /// Retorna a lista de impressoras disponíveis no sistema Windows.
    /// </summary>
    public List<string> GetAvailablePrinters()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return new List<string> { "[Simulação - não Windows]" };

        try
        {
            // Usa WMI via PowerShell para listar impressoras
            var psi = new ProcessStartInfo("powershell",
                "-Command \"Get-Printer | Select-Object -ExpandProperty Name\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            var output = proc?.StandardOutput.ReadToEnd() ?? "";
            return output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                         .Select(s => s.Trim())
                         .Where(s => !string.IsNullOrEmpty(s))
                         .ToList();
        }
        catch
        {
            return new List<string> { "Impressora Padrão" };
        }
    }

    private static string GetDefaultPrinterName()
    {
        try
        {
            var psi = new ProcessStartInfo("powershell",
                "-NoProfile -Command \"(Get-CimInstance Win32_Printer | Where-Object Default -eq $true | Select-Object -First 1 -ExpandProperty Name)\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            var output = process?.StandardOutput.ReadToEnd() ?? "";
            process?.WaitForExit();
            return output.Trim();
        }
        catch
        {
            return "";
        }
    }

    private static void SetDefaultPrinter(string printerName)
    {
        if (string.IsNullOrWhiteSpace(printerName)) return;

        var escaped = printerName.Replace("'", "''");
        var psi = new ProcessStartInfo("powershell",
            $"-NoProfile -Command \"(New-Object -ComObject WScript.Network).SetDefaultPrinter('{escaped}')\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = Process.Start(psi);
        process?.WaitForExit();
    }

    private static void ApplyWordOrientation(dynamic document, PrintOrientation orientation)
    {
        var officeOrientation = orientation == PrintOrientation.Landscape ? 1 : 0;

        foreach (dynamic section in document.Sections)
        {
            section.PageSetup.Orientation = officeOrientation;
        }

        document.PageSetup.Orientation = officeOrientation;
    }

    private static bool ShouldChangeWordOrientation(dynamic document, PrintOrientation requestedOrientation)
    {
        var targetOrientation = requestedOrientation == PrintOrientation.Landscape ? 1 : 0;

        foreach (dynamic section in document.Sections)
        {
            if ((int)section.PageSetup.Orientation != targetOrientation)
            {
                return true;
            }
        }

        return false;
    }

    private static void ApplyPowerPointOrientation(dynamic presentation, PrintOrientation orientation)
    {
        var targetOrientation = orientation == PrintOrientation.Landscape ? 2 : 1;
        presentation.PageSetup.SlideOrientation = targetOrientation;

        if (orientation == PrintOrientation.Landscape &&
            presentation.PageSetup.SlideHeight > presentation.PageSetup.SlideWidth)
        {
            SwapPowerPointSlideSize(presentation);
        }
        else if (orientation == PrintOrientation.Portrait &&
            presentation.PageSetup.SlideWidth > presentation.PageSetup.SlideHeight)
        {
            SwapPowerPointSlideSize(presentation);
        }
    }

    private static bool ShouldChangePowerPointOrientation(dynamic presentation, PrintOrientation requestedOrientation)
    {
        var slideOrientation = (int)presentation.PageSetup.SlideOrientation;
        var isLandscapeByFlag = slideOrientation == 2;
        var isLandscapeBySize = presentation.PageSetup.SlideWidth >= presentation.PageSetup.SlideHeight;
        var requestedLandscape = requestedOrientation == PrintOrientation.Landscape;

        return isLandscapeByFlag != requestedLandscape || isLandscapeBySize != requestedLandscape;
    }

    private static void SwapPowerPointSlideSize(dynamic presentation)
    {
        var width = presentation.PageSetup.SlideWidth;
        presentation.PageSetup.SlideWidth = presentation.PageSetup.SlideHeight;
        presentation.PageSetup.SlideHeight = width;
    }

    private static string CreateTemporaryOfficeFile(string sourcePath)
    {
        return CreateTemporaryFile(Path.GetExtension(sourcePath), Path.GetFileNameWithoutExtension(sourcePath));
    }

    private static string CreateTemporaryFile(string extension, string? baseName = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "PrintShop");
        Directory.CreateDirectory(directory);

        if (!extension.StartsWith('.'))
        {
            extension = $".{extension}";
        }

        var safeBaseName = string.IsNullOrWhiteSpace(baseName) ? "printshop" : baseName;
        var fileName = $"{safeBaseName}-{Guid.NewGuid():N}{extension}";
        return Path.Combine(directory, fileName);
    }

    private static void DeleteTemporaryFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Temporary files are best-effort cleanup.
        }
    }

    private static void TryCloseOfficeDocument(dynamic? document)
    {
        if (document == null) return;

        try
        {
            document.Close(SaveChanges: 0);
        }
        catch
        {
            try
            {
                document.Close();
            }
            catch
            {
                // Best effort cleanup for Office COM automation.
            }
        }
    }

    private static void TryQuitOfficeApp(dynamic? app)
    {
        if (app == null) return;

        try
        {
            app.Quit(SaveChanges: 0);
        }
        catch
        {
            try
            {
                app.Quit();
            }
            catch
            {
                // Best effort cleanup for Office COM automation.
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ReleaseComObject(object? value)
    {
        if (value == null) return;

        try
        {
            if (Marshal.IsComObject(value))
            {
                Marshal.FinalReleaseComObject(value);
            }
        }
        catch
        {
            // Avoid failing the print flow while releasing unmanaged COM objects.
        }
    }
}
