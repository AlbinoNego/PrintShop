using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PrintShop.Services;

/// <summary>Consulta a fila de impressao do Windows.</summary>
[SupportedOSPlatform("windows")]
public static class SpoolerQueue
{
    private const uint StatusError = 0x2;
    private const uint StatusSpooling = 0x8;
    private const uint StatusPrinted = 0x80;

    /// <summary>
    /// Null: nenhum trabalho com esse documento na fila. False: ainda sendo enviado (ou com erro).
    /// True: o programa ja entregou o documento inteiro para a fila.
    /// </summary>
    public static bool? IsSpooled(string printerName, string documentName) =>
        FindStatus(printerName, documentName) is { } status
            ? (status & (StatusSpooling | StatusError)) == 0
            : null;

    /// <summary>O documento ainda esta na fila, sem ter sido todo entregue a impressora.</summary>
    public static bool IsWaitingForPrinter(string printerName, string documentName) =>
        FindStatus(printerName, documentName) is { } status && (status & StatusPrinted) == 0;

    private static uint? FindStatus(string printerName, string documentName)
    {
        if (!OpenPrinter(printerName, out var printer, IntPtr.Zero)) return null;
        try
        {
            EnumJobs(printer, 0, 100, 1, IntPtr.Zero, 0, out var needed, out _);
            if (needed == 0) return null;

            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!EnumJobs(printer, 0, 100, 1, buffer, needed, out _, out var count)) return null;

                var size = Marshal.SizeOf<JobInfo1>();
                for (var index = 0; index < count; index++)
                {
                    var job = Marshal.PtrToStructure<JobInfo1>(buffer + index * size);
                    if (job.Document?.Contains(documentName, StringComparison.OrdinalIgnoreCase) == true)
                    {
                        return job.Status;
                    }
                }

                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            ClosePrinter(printer);
        }
    }

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string printerName, out IntPtr printer, IntPtr defaults);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr printer);

    [DllImport("winspool.drv", EntryPoint = "EnumJobsW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumJobs(IntPtr printer, uint firstJob, uint jobCount, uint level,
        IntPtr buffer, uint bufferSize, out uint needed, out uint returned);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct JobInfo1
    {
        public uint JobId;
        public string? PrinterName;
        public string? MachineName;
        public string? UserName;
        public string? Document;
        public string? Datatype;
        public string? StatusText;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint TotalPages;
        public uint PagesPrinted;
        // SYSTEMTIME Submitted: oito campos de 16 bits.
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }
}
