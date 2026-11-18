using System.Reflection;

namespace Specter.Cli;

public static class Program
{
    private const string CliVersion = "1.0.0";

    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        if (args[0] is "-v" or "--version" or "version")
        {
            var version = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? CliVersion;
            Console.WriteLine($"specter {version}");
            return 0;
        }

        Console.Error.WriteLine($"Unknown command '{args[0]}'. Run 'specter --help' for usage.");
        return 1;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($"Specter CLI v{CliVersion} — Cross-Stack Static Analysis & Differential Wiretap");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  specter <command> [options]");
        Console.WriteLine();
        Console.WriteLine("Commands:");
        Console.WriteLine("  scan <repo-path>                     Run cross-stack SQL/C#/TS static analysis");
        Console.WriteLine("  pr-check <repo-path> --base <ref>    Calculate Git diff PR blast-radius and risk score");
        Console.WriteLine("  proxy --target <url> --port <port>   Start live reverse proxy and daemon");
        Console.WriteLine("  replay <cassette-id> --target <url>  Run differential shadow replay against target");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  -h, --help                           Show this help message");
        Console.WriteLine("  -v, --version                        Show CLI version");
    }
}
