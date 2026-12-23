// See https://aka.ms/new-console-template for more information

using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

void PrintVersion()
{
    var versionString = Assembly.GetEntryAssembly()?
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
        .InformationalVersion ?? "unknown";
    Console.WriteLine($"chdb-tool v{versionString}");
}

void PrintHelp()
{
    PrintVersion();
    Console.WriteLine("-------------");
    Console.WriteLine("\nUsage:");
    Console.WriteLine("  chdb-tool <query> <output-format>");
}

if (OperatingSystem.IsWindows())
{
    // the results are UTF-8, but the console's code page is not; it outlives the process, so put it back on exit
    var encoding = Console.OutputEncoding;
    Console.OutputEncoding = new UTF8Encoding(false);
    AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.OutputEncoding = encoding;
    // Ctrl+C and Ctrl+Break end the process without ProcessExit. Setting Console.OutputEncoding here would wait
    // until the result is printed, because WriteLine holds the lock of the console writer.
    Console.CancelKeyPress += (_, _) => SetConsoleOutputCP((uint)encoding.CodePage);

    [DllImport("kernel32.dll")]
    static extern bool SetConsoleOutputCP(uint codePage);
}

if (args.Length == 0 || args[0] == "--help" || args[0] == "-h")
{
    PrintHelp();
}
else if (args[0] == "--version" || args[0] == "-v")
{
    PrintVersion();
}
else
    try
    {
        var result = ChDb.ChDb.Query(args[0], args.Length > 1 && !args[1].StartsWith('-') ? args[1] : "PrettyCompact");
        if (result == null)
            return; // TODO behavior changed in 1.2.1
        Console.WriteLine(result.Text);
        if (!args.Contains("--quiet") && !args.Contains("-q"))
        {
            Console.WriteLine($"Elapsed: {result.Elapsed} s, read {result.RowsRead} rows, {result.BytesRead} bytes" +
                              $", {result.RowsRead / result.Elapsed.TotalSeconds:F0} rows/s, {result.BytesRead / result.Elapsed.TotalSeconds:F0} bytes/s");
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                Console.Error.WriteLine("Error message: " + result.ErrorMessage);
        }
    }
    catch (ArgumentException e)
    {
        Console.Error.WriteLine(e.Message);
        Environment.Exit(1);
    }
