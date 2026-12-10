using System.ServiceProcess;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;
using PrintShop.Models;
using PrintShop.Services;

var siteRoot = GetOption(args, "--site-root");
if (string.IsNullOrWhiteSpace(siteRoot) || !Directory.Exists(siteRoot))
{
    Console.Error.WriteLine("Uso: PrintShop.Agent --site-root \"C:\\Sites\\PrintShop\" [--poll-seconds 3]");
    return 1;
}

siteRoot = Path.GetFullPath(siteRoot);
var pollSeconds = int.TryParse(GetOption(args, "--poll-seconds"), out var value)
    ? Math.Clamp(value, 1, 60)
    : 3;

var configuration = new ConfigurationBuilder()
    .SetBasePath(siteRoot)
    .AddJsonFile("appsettings.json", optional: false)
    .AddJsonFile("appsettings.Production.json", optional: true)
    // Mesma ordem do site: configuracao local da maquina sobrepoe os arquivos versionados.
    .AddJsonFile("appsettings.Local.json", optional: true)
    .AddEnvironmentVariables()
    .Build();

using var loggerFactory = LoggerFactory.Create(logging =>
{
    logging.AddSimpleConsole(options =>
    {
        options.SingleLine = true;
        options.TimestampFormat = "HH:mm:ss ";
    });
    logging.SetMinimumLevel(LogLevel.Information);

    // Como servico nao ha console: os registros vao para o Visualizador de Eventos.
    if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService())
    {
        logging.AddEventLog(new EventLogSettings { SourceName = "PrintShop.Agent" });
    }
});

var paths = new AppStoragePathService(siteRoot);
var settings = new AdminSettingsService(paths);
var queue = new OrderQueueService(paths);
var jobs = new PrinterRegistryService(paths);
var files = new FileStorageService(paths);
var printer = new PrinterService(
    loggerFactory.CreateLogger<PrinterService>(),
    files,
    configuration,
    settings);
var logger = loggerFactory.CreateLogger("PrintShop.Agent");
var agentId = Guid.NewGuid().ToString("N");
// Concessao curta renovada em segundo plano: se o agente cair, outro assume em ~2 minutos
// em vez de esperar meia hora.
var leaseDuration = TimeSpan.FromMinutes(2);
var leaseRenewInterval = TimeSpan.FromSeconds(30);

using var stopping = new CancellationTokenSource();
if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService())
{
    ServiceBase.Run(new AgentWindowsService(stopping, RunAgentAsync));
    return 0;
}

Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stopping.Cancel();
};

return await RunAgentAsync();

async Task<int> RunAgentAsync()
{
    logger.LogInformation("Agente de impressao iniciado. Pasta do site: {SiteRoot}", siteRoot);

    if (!await jobs.TryAcquireAgentLeaseAsync(agentId, leaseDuration))
    {
        logger.LogCritical("Outro agente de impressao ja esta ativo para esta pasta do site.");
        return 1;
    }

    // Renova a concessao enquanto um trabalho longo imprime; o laco principal so renova entre trabalhos.
    var leaseLost = false;
    var renewal = Task.Run(async () =>
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(leaseRenewInterval, stopping.Token);
                if (!await jobs.TryAcquireAgentLeaseAsync(agentId, leaseDuration))
                {
                    leaseLost = true;
                    stopping.Cancel();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Falha passageira (banco ocupado): tenta de novo no proximo ciclo.
                logger.LogWarning(ex, "Nao foi possivel renovar a concessao do agente.");
            }
        }
    });

    try
    {
        // Com a concessao exclusiva, qualquer trabalho ainda "imprimindo" pertence a um agente que caiu.
        var staleOrderIds = await jobs.FailStaleProcessingJobsAsync(TimeSpan.Zero);
        foreach (var orderId in staleOrderIds.Distinct())
        {
            var staleOrder = await queue.GetAsync(orderId);
            if (staleOrder == null || staleOrder.Status == OrderStatus.Cancelled) continue;

            await jobs.CancelOpenJobsAsync(orderId, "Cancelado após interrupção anterior do agente de impressão.");
            staleOrder.Status = OrderStatus.PrintFailed;
            await queue.UpdateAsync(staleOrder);
        }

        if (staleOrderIds.Count > 0)
        {
            logger.LogWarning("{Count} trabalho(s) interrompido(s) foram marcados como falha para revisão.", staleOrderIds.Count);
        }

        while (!stopping.IsCancellationRequested)
        {
            if (!await jobs.TryAcquireAgentLeaseAsync(agentId, leaseDuration))
            {
                logger.LogCritical("O agente perdeu a concessão exclusiva de impressão e será encerrado.");
                return 1;
            }

            var current = settings.Get();
            if (!current.AutomaticPrintingEnabled || !current.IsWithinPrintHours(DateTime.Now))
            {
                await Task.Delay(TimeSpan.FromSeconds(pollSeconds), stopping.Token);
                continue;
            }

            var job = await jobs.TryClaimNextJobAsync(current.MaxAutoPrintPages);
            if (job == null)
            {
                await Task.Delay(TimeSpan.FromSeconds(pollSeconds), stopping.Token);
                continue;
            }

            await ProcessJobAsync(job, queue, jobs, printer, logger);
        }
    }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested)
    {
        logger.LogInformation("Agente de impressao finalizado.");
    }
    catch (Exception ex)
    {
        logger.LogCritical(ex, "O agente de impressao foi interrompido por um erro nao tratado.");
        return 1;
    }
    finally
    {
        stopping.Cancel();
        await renewal;
        await jobs.ReleaseAgentLeaseAsync(agentId);
    }

    if (leaseLost)
    {
        logger.LogCritical("O agente perdeu a concessão exclusiva de impressão e será encerrado.");
        return 1;
    }

    return 0;
}

static async Task ProcessJobAsync(
    PrintJob job,
    OrderQueueService queue,
    PrinterRegistryService jobs,
    PrinterService printer,
    ILogger logger)
{
    var order = await queue.GetAsync(job.PrintOrderId);
    var file = order?.Files.FirstOrDefault(item => item.Id == job.UploadedFileId);

    if (order == null || file == null)
    {
        const string reason = "Pedido ou arquivo não encontrado para impressão.";
        await jobs.CompleteJobAsync(job.Id, success: false, reason);
        if (order != null)
        {
            order.Status = OrderStatus.PrintFailed;
            await queue.UpdateAsync(order);
        }
        logger.LogWarning("Trabalho {JobId} ignorado: {Reason}", job.Id, reason);
        return;
    }

    order.Status = OrderStatus.Printing;
    await queue.UpdateAsync(order);

    logger.LogInformation("Imprimindo trabalho {JobId}: pedido {OrderId}, arquivo {FileName}, impressora {Printer}",
        job.Id, order.Id, file.OriginalName, job.PrinterName ?? "nao definida");
    var success = await printer.PrintFileAsync(file, order, job.PrinterSystemName);

    if (!success)
    {
        const string reason = "A impressão não foi concluída pelo Windows (falha ou tempo esgotado).";
        await jobs.CompleteJobAsync(job.Id, success: false, reason);
        await jobs.CancelOpenJobsAsync(order.Id, "Cancelado após falha de outro arquivo.", job.Id);
        order.Status = OrderStatus.PrintFailed;
        await queue.UpdateAsync(order);
        logger.LogError("Falha ao imprimir trabalho {JobId} do pedido {OrderId}", job.Id, order.Id);
        return;
    }

    await jobs.CompleteJobAsync(job.Id, success: true);
    var currentOrder = await queue.GetAsync(order.Id);
    if (currentOrder?.Status == OrderStatus.Cancelled)
    {
        logger.LogInformation("Trabalho {JobId} terminou apos o cancelamento do pedido {OrderId}", job.Id, order.Id);
        return;
    }

    order.Status = await jobs.HasOpenJobsAsync(order.Id)
        ? OrderStatus.Printing
        : OrderStatus.Ready;
    await queue.UpdateAsync(order);
    logger.LogInformation("Trabalho {JobId} concluido. Pedido {OrderId}: {Status}", job.Id, order.Id, order.Status);
}

static string? GetOption(string[] arguments, string name)
{
    var index = Array.FindIndex(arguments, argument =>
        string.Equals(argument, name, StringComparison.OrdinalIgnoreCase));

    return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class AgentWindowsService : ServiceBase
{
    private readonly CancellationTokenSource _stopping;
    private readonly Func<Task<int>> _run;
    private Task? _running;

    public AgentWindowsService(CancellationTokenSource stopping, Func<Task<int>> run)
    {
        _stopping = stopping;
        _run = run;
        ServiceName = "PrintShopAgent";
    }

    protected override void OnStart(string[] args)
    {
        _running = Task.Run(async () =>
        {
            var exitCode = await _run();
            if (exitCode != 0 || !_stopping.IsCancellationRequested)
            {
                // Parada inesperada: sair como falha para o Windows aplicar a recuperacao do servico.
                Environment.Exit(exitCode == 0 ? 1 : exitCode);
            }
        });
    }

    protected override void OnStop()
    {
        _stopping.Cancel();
        _running?.Wait(TimeSpan.FromSeconds(20));
    }
}
