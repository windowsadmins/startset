using System.CommandLine;
using System.Reflection;
using StartSet.CLI.Commands;
using StartSet.Infrastructure.Configuration;
using StartSet.Infrastructure.Logging;

namespace StartSet.CLI;

/// <summary>
/// StartSet CLI entry point.
/// Windows port of macadmins/outset.
/// </summary>
public class Program
{
    public static async Task<int> Main(string[] args)
    {
        // Handle --version flag before anything else
        if (args.Length == 1 && (args[0] == "--version" || args[0] == "-V"))
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            if (version != null)
            {
                // Format as YYYY.MM.DD.HHMM with leading zeros
                Console.WriteLine($"{version.Major}.{version.Minor:D2}.{version.Build:D2}.{version.Revision:D4}");
            }
            else
            {
                Console.WriteLine("0.0.0.0");
            }
            return 0;
        }

        // Initialize logging. --verbose and --debug are one-off flags for this run and so
        // outrank policy; everything else comes from policy, machine settings, Config.yaml
        // or the default, in that order.
        var preferencesService = new PreferencesService();
        preferencesService.SetCommandLineOverrides(CommandLineOverrides(args));
        preferencesService.Load();
        StartSetLogger.Initialize(preferencesService.Preferences, isService: false);

        // Signing tools touch only the files they are given. They run on build agents and
        // admin workstations, so they open no session under ProgramData and write no report.
        if (args.Length > 0 && SigningCommand.Names.Contains(args[0]))
        {
            try
            {
                return await BuildRootCommand(preferencesService).InvokeAsync(args);
            }
            finally
            {
                StartSetLogger.CloseAndFlush();
            }
        }

        // Start a logging session (day-nested timestamped directory)
        using var sessionLogger = new SessionLogger();
        var runType = args.Length > 0 ? args[0] : "cli";
        sessionLogger.StartSession(runType);
        StartSetLogger.SetSessionLogger(sessionLogger);

        try
        {
            // Build root command
            var rootCommand = BuildRootCommand(preferencesService);

            // Execute command
            var exitCode = await InvokeAsync(rootCommand, args);

            // End session with summary
            sessionLogger.EndSession(
                exitCode == 0 ? "completed" : "failed",
                new SessionSummary());

            return exitCode;
        }
        catch (Exception ex)
        {
            StartSetLogger.Fatal(ex, "Unhandled exception in StartSet CLI");
            Console.Error.WriteLine($"Fatal error: {ex.Message}");

            sessionLogger.EndSession("failed", new SessionSummary());
            return 1;
        }
        finally
        {
            StartSetLogger.CloseAndFlush();
        }
    }

    /// <summary>Runs the command line and returns the exit code of the process.</summary>
    /// <remarks>
    /// Command handlers report failure through Environment.ExitCode, which the value
    /// returned from Main would otherwise replace with the parser's zero.
    /// </remarks>
    internal static async Task<int> InvokeAsync(RootCommand rootCommand, string[] args)
    {
        var exitCode = await rootCommand.InvokeAsync(args);
        return exitCode != 0 ? exitCode : Environment.ExitCode;
    }

    /// <summary>The settings this run's global flags set, by setting name.</summary>
    internal static Dictionary<string, object?> CommandLineOverrides(string[] args)
    {
        var overrides = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (args.Any(a => a is "--verbose" or "-v"))
            overrides["Verbose"] = true;
        if (args.Any(a => a is "--debug" or "-d"))
            overrides["Debug"] = true;
        return overrides;
    }

    internal static RootCommand BuildRootCommand(PreferencesService preferencesService)
    {
        var rootCommand = new RootCommand("StartSet - Windows script automation at boot, login, and on-demand")
        {
            Name = "startset"
        };

        // Global options
        var verboseOption = new Option<bool>(
            aliases: ["--verbose", "-v"],
            description: "Enable verbose logging");

        var debugOption = new Option<bool>(
            aliases: ["--debug", "-d"],
            description: "Enable debug logging");

        rootCommand.AddGlobalOption(verboseOption);
        rootCommand.AddGlobalOption(debugOption);

        // Add commands
        rootCommand.AddCommand(BootCommand.Create(preferencesService));
        rootCommand.AddCommand(LoginCommand.Create(preferencesService));
        rootCommand.AddCommand(LoginWindowCommand.Create(preferencesService));
        rootCommand.AddCommand(LoginPrivilegedCommand.Create(preferencesService));
        rootCommand.AddCommand(OnDemandCommand.Create(preferencesService));
        rootCommand.AddCommand(CleanupCommand.Create(preferencesService));
        rootCommand.AddCommand(ProcessingCommand.Create(preferencesService));
        rootCommand.AddCommand(AddCommand.Create(preferencesService));
        rootCommand.AddCommand(RemoveCommand.Create(preferencesService));
        rootCommand.AddCommand(ListCommand.Create(preferencesService));

        // Ignored user commands (matching outset)
        rootCommand.AddCommand(IgnoredUserCommand.CreateAdd(preferencesService));
        rootCommand.AddCommand(IgnoredUserCommand.CreateRemove(preferencesService));
        rootCommand.AddCommand(IgnoredUserCommand.CreateList(preferencesService));

        // Override commands (matching outset)
        rootCommand.AddCommand(OverrideCommand.CreateAdd(preferencesService));
        rootCommand.AddCommand(OverrideCommand.CreateRemove(preferencesService));
        rootCommand.AddCommand(OverrideCommand.CreateList(preferencesService));

        // Checksum command (matching outset)
        rootCommand.AddCommand(ChecksumCommand.Create(preferencesService));

        // Script signing
        rootCommand.AddCommand(SigningCommand.CreateSign());
        rootCommand.AddCommand(SigningCommand.CreateVerify(preferencesService));
        rootCommand.AddCommand(SigningCommand.CreateGenerateKeypair());

        return rootCommand;
    }
}
