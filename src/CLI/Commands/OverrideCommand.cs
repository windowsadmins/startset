using System.CommandLine;
using StartSet.Core.Enums;
using StartSet.Engine.Native;
using StartSet.Infrastructure.Configuration;
using StartSet.Infrastructure.Logging;
using StartSet.Infrastructure.Tracking;

namespace StartSet.CLI.Commands;

/// <summary>
/// Commands to manage script overrides.
/// Matches outset's --add-override and --remove-override functionality.
/// Overrides force re-execution of run-once scripts.
/// </summary>
public static class OverrideCommand
{
    public static Command CreateAdd(PreferencesService preferencesService)
    {
        var command = new Command("add-override", "Add scripts to the override list: each runs once more");

        var scriptArgument = new Argument<string[]>(
            name: "scripts",
            description: @"Script names (login-once) or paths such as login-privileged-once\setup.ps1")
        { Arity = ArgumentArity.OneOrMore };

        command.AddArgument(scriptArgument);

        command.SetHandler((scripts) =>
        {
            var prefs = preferencesService.Preferences;
            var added = new List<string>();

            foreach (var script in scripts)
            {
                var scriptKey = OverrideEntry.KeyOf(script);
                if (string.IsNullOrWhiteSpace(scriptKey))
                    continue;

                // Adding again moves the time on, so the script runs once more.
                prefs.Overrides.RemoveAll(o => string.Equals(OverrideEntry.KeyOf(o), scriptKey, StringComparison.OrdinalIgnoreCase));
                prefs.Overrides.Add(OverrideEntry.Stamp(scriptKey, DateTimeOffset.UtcNow));
                added.Add(scriptKey);
            }

            if (added.Count > 0)
            {
                try
                {
                    preferencesService.SaveMachineSetting(nameof(prefs.Overrides), prefs.Overrides);
                    foreach (var script in added)
                    {
                        Console.WriteLine($"Added override: {script}");
                        StartSetLogger.Information("Added script override: {Script}", script);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Error saving preferences: {ex.Message}");
                    StartSetLogger.Error(ex, "Failed to save preferences after adding overrides");
                    Environment.ExitCode = 1;
                    return;
                }
            }

            if (added.Count == 0)
            {
                Console.WriteLine("No valid scripts provided.");
                Environment.ExitCode = 1;
            }
        }, scriptArgument);

        return command;
    }

    public static Command CreateRemove(PreferencesService preferencesService)
    {
        var command = new Command("remove-override", "Remove one or more scripts from the override list");

        var scriptArgument = new Argument<string[]>(
            name: "scripts",
            description: "One or more script paths or filenames to remove from override list")
        { Arity = ArgumentArity.OneOrMore };

        var clearRunOnceOption = new Option<bool>(
            aliases: ["--clear-runonce", "-c"],
            description: "Also clear the script from run-once tracking (will run again next time)");

        var usernameOption = new Option<string?>(
            aliases: ["--user", "-u"],
            description: "Username for clearing user-specific run-once tracking");

        command.AddArgument(scriptArgument);
        command.AddOption(clearRunOnceOption);
        command.AddOption(usernameOption);

        command.SetHandler((scripts, clearRunOnce, username) =>
        {
            var prefs = preferencesService.Preferences;
            var removed = new List<string>();
            var notFound = new List<string>();

            foreach (var script in scripts)
            {
                var scriptKey = OverrideEntry.KeyOf(script);
                if (string.IsNullOrWhiteSpace(scriptKey))
                    continue;

                if (prefs.Overrides.RemoveAll(o =>
                        string.Equals(OverrideEntry.KeyOf(o), scriptKey, StringComparison.OrdinalIgnoreCase)) > 0)
                {
                    removed.Add(scriptKey);
                }
                else
                {
                    notFound.Add(scriptKey);
                }

                // Optionally clear from run-once tracking
                if (clearRunOnce)
                {
                    try
                    {
                        var accounts = string.IsNullOrWhiteSpace(username)
                            ? [null]
                            : SessionIdentity.ForAccount(username).Cast<UserIdentity?>().ToList();
                        if (accounts.Count == 0)
                        {
                            Console.Error.WriteLine($"Warning: no account on this machine matches {username}; only records kept under that name are cleared");
                            accounts = [new UserIdentity(null, [username!])];
                        }

                        var cleared = false;
                        foreach (var account in accounts)
                            cleared |= ClearRunOnce(scriptKey, account);

                        if (cleared)
                        {
                            Console.WriteLine($"Cleared run-once tracking for: {scriptKey}");
                            StartSetLogger.Information("Cleared run-once tracking for: {Script}", scriptKey);
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Warning: Could not clear run-once tracking: {ex.Message}");
                    }
                }
            }

            if (removed.Count > 0)
            {
                try
                {
                    preferencesService.SaveMachineSetting(nameof(prefs.Overrides), prefs.Overrides);
                    foreach (var script in removed)
                    {
                        Console.WriteLine($"Removed override: {script}");
                        StartSetLogger.Information("Removed script override: {Script}", script);
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Error saving preferences: {ex.Message}");
                    StartSetLogger.Error(ex, "Failed to save preferences after removing overrides");
                    Environment.ExitCode = 1;
                    return;
                }
            }

            foreach (var script in notFound)
            {
                Console.WriteLine($"Script not in overrides: {script}");
            }

            if (removed.Count == 0 && notFound.Count == 0)
            {
                Console.WriteLine("No valid scripts provided.");
                Environment.ExitCode = 1;
            }
        }, scriptArgument, clearRunOnceOption, usernameOption);

        return command;
    }

    public static Command CreateList(PreferencesService preferencesService)
    {
        var command = new Command("list-overrides", "List all script overrides");

        command.SetHandler(() =>
        {
            var prefs = preferencesService.Preferences;

            if (prefs.Overrides.Count == 0)
            {
                Console.WriteLine("No overrides configured.");
                return;
            }

            Console.WriteLine("Script overrides (will re-run even if previously executed):");
            foreach (var script in prefs.Overrides.OrderBy(s => s))
            {
                Console.WriteLine($"  {script}");
            }
        });

        return command;
    }

    /// <summary>
    /// Clears one script's run-once record: an account's login-once and
    /// login-privileged-once records, or with no account the machine's.
    /// </summary>
    internal static bool ClearRunOnce(string scriptKey, UserIdentity? user, string? directory = null)
    {
        if (user is null)
        {
            var path = Core.Constants.Paths.GetRunOnceFilePath();
            if (directory is not null)
                path = Path.Combine(directory, Path.GetFileName(path));
            return new RunOnceTracker(path, isCustomPath: true).ClearExecution(scriptKey);
        }

        PayloadType[] types = scriptKey.Contains('\\')
            ? [PayloadType.LoginPrivilegedOnce]
            : [PayloadType.LoginOnce, PayloadType.LoginPrivilegedOnce];

        var cleared = false;
        foreach (var type in types)
            cleared |= RunOnceTracker.For(type, user, directory).ClearExecution(scriptKey);
        return cleared;
    }
}
